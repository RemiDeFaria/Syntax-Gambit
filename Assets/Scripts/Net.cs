using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace AutoDuel
{
    public enum NetEventType { Connected, Message, Disconnected }

    public struct NetEvent
    {
        public NetEventType Type;
        public int Peer;        // identifiant de la connexion (côté client : toujours 0 = l'hôte)
        public byte MsgType;    // Message : voir la classe Msg
        public byte[] Data;     // Message : contenu ; Disconnected : texte d'erreur éventuel (UTF-8)
    }

    /// <summary>Ce que le jeu attend d'une connexion réseau : TCP direct (NetNode) ou Unity Relay (RelayNode).</summary>
    public interface INetwork
    {
        bool IsHost { get; }
        string Status { get; }      // texte d'état à afficher (ex : « Création de la partie... »)
        string JoinCode { get; }    // code de partie à donner aux amis (Relay), sinon null
        void Pump();                // à appeler à chaque Update
        bool TryDequeue(out NetEvent e);
        void Send(int peerId, byte msgType, byte[] data);
        void Broadcast(byte msgType, byte[] data);
        void Kick(int peerId);
        void Shutdown();
    }

    /// <summary>
    /// Réseau minimal en TCP, sans paquet ni compte : un hôte écoute sur un port, les clients s'y connectent par IP.
    /// Chaque message = [taille (4 octets)] [type (1 octet)] [contenu]. Les threads de lecture déposent les
    /// événements dans une file que le jeu vide à chaque Update (donc tout le code du jeu reste sur le thread principal).
    /// </summary>
    public class NetNode : INetwork
    {
        const int MaxMessageSize = 1 << 20;   // 1 Mo : largement assez pour un état de partie

        class Peer
        {
            public int Id;
            public TcpClient Client;
            public NetworkStream Stream;
            public readonly object SendLock = new object();
            public volatile bool Closed;
        }

        readonly ConcurrentQueue<NetEvent> _events = new ConcurrentQueue<NetEvent>();
        readonly Dictionary<int, Peer> _peers = new Dictionary<int, Peer>();
        readonly object _peersLock = new object();

        TcpListener _listener;
        int _nextPeerId = 1;
        volatile bool _running;

        public bool IsHost { get; private set; }
        public string Status { get { return ""; } }
        public string JoinCode { get { return null; } }

        /// <summary>Rien à faire : les threads de lecture alimentent déjà la file d'événements.</summary>
        public void Pump() { }

        // ------------------------------------------------------------------ hôte

        public bool StartHost(int port, out string error)
        {
            error = null;
            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
            }
            catch (Exception e)
            {
                error = "Impossible d'ouvrir le port " + port + " : " + e.Message;
                return false;
            }

            IsHost = true;
            _running = true;
            var accept = new Thread(AcceptLoop) { IsBackground = true };
            accept.Start();
            return true;
        }

        void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    var peer = new Peer { Client = client, Stream = client.GetStream() };
                    lock (_peersLock)
                    {
                        peer.Id = _nextPeerId++;
                        _peers[peer.Id] = peer;
                    }
                    _events.Enqueue(new NetEvent { Type = NetEventType.Connected, Peer = peer.Id });
                    StartReader(peer);
                }
                catch (Exception)
                {
                    if (!_running) return;
                }
            }
        }

        // ------------------------------------------------------------------ client

        /// <summary>Connexion en arrière-plan : le résultat arrive sous forme d'événement Connected ou Disconnected.</summary>
        public void Connect(string host, int port)
        {
            IsHost = false;
            _running = true;
            var thread = new Thread(() =>
            {
                TcpClient client = null;
                try
                {
                    client = new TcpClient();
                    var attempt = client.BeginConnect(host, port, null, null);
                    if (!attempt.AsyncWaitHandle.WaitOne(6000))
                        throw new TimeoutException("Aucune réponse de l'hôte (adresse, port ou pare-feu ?).");
                    client.EndConnect(attempt);
                    client.NoDelay = true;
                }
                catch (Exception e)
                {
                    if (client != null) client.Close();
                    _events.Enqueue(new NetEvent
                    {
                        Type = NetEventType.Disconnected, Peer = 0, Data = Wire.EncodeString(e.Message)
                    });
                    return;
                }

                var peer = new Peer { Id = 0, Client = client, Stream = client.GetStream() };
                lock (_peersLock) _peers[0] = peer;
                _events.Enqueue(new NetEvent { Type = NetEventType.Connected, Peer = 0 });
                StartReader(peer);
            }) { IsBackground = true };
            thread.Start();
        }

        // ------------------------------------------------------------------ lecture / écriture

        void StartReader(Peer peer)
        {
            var thread = new Thread(() => ReadLoop(peer)) { IsBackground = true };
            thread.Start();
        }

        void ReadLoop(Peer peer)
        {
            string reason = null;
            try
            {
                var header = new byte[5];
                while (_running && !peer.Closed)
                {
                    ReadExactly(peer.Stream, header, 5);
                    int size = BitConverter.ToInt32(header, 0);   // taille du contenu
                    byte type = header[4];
                    if (size < 0 || size > MaxMessageSize) throw new InvalidDataException("Message trop grand.");

                    var data = new byte[size];
                    if (size > 0) ReadExactly(peer.Stream, data, size);
                    _events.Enqueue(new NetEvent { Type = NetEventType.Message, Peer = peer.Id, MsgType = type, Data = data });
                }
            }
            catch (Exception e)
            {
                reason = e.Message;
            }

            bool wasOpen = !peer.Closed;
            CloseInternal(peer);
            if (wasOpen)
                _events.Enqueue(new NetEvent { Type = NetEventType.Disconnected, Peer = peer.Id, Data = Wire.EncodeString(reason) });
        }

        static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n <= 0) throw new IOException("Connexion fermée.");
                read += n;
            }
        }

        public void Send(int peerId, byte msgType, byte[] data)
        {
            Peer peer;
            lock (_peersLock)
            {
                if (!_peers.TryGetValue(peerId, out peer)) return;
            }
            if (peer.Closed) return;

            data = data ?? new byte[0];
            var frame = new byte[5 + data.Length];
            Array.Copy(BitConverter.GetBytes(data.Length), 0, frame, 0, 4);
            frame[4] = msgType;
            Array.Copy(data, 0, frame, 5, data.Length);

            try
            {
                lock (peer.SendLock)
                {
                    peer.Stream.Write(frame, 0, frame.Length);
                    peer.Stream.Flush();
                }
            }
            catch (Exception)
            {
                // La déconnexion sera signalée par le thread de lecture.
                CloseInternal(peer);
            }
        }

        public void Broadcast(byte msgType, byte[] data)
        {
            foreach (int id in PeerIds()) Send(id, msgType, data);
        }

        public List<int> PeerIds()
        {
            lock (_peersLock) return new List<int>(_peers.Keys);
        }

        public bool TryDequeue(out NetEvent e)
        {
            return _events.TryDequeue(out e);
        }

        /// <summary>Ferme une connexion (l'événement Disconnected sera quand même émis par le thread de lecture).</summary>
        public void Kick(int peerId)
        {
            Peer peer;
            lock (_peersLock)
            {
                if (!_peers.TryGetValue(peerId, out peer)) return;
            }
            CloseInternal(peer);
        }

        void CloseInternal(Peer peer)
        {
            peer.Closed = true;
            try { peer.Client.Close(); } catch (Exception) { }
            lock (_peersLock) _peers.Remove(peer.Id);
        }

        public void Shutdown()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }
            List<Peer> all;
            lock (_peersLock) all = new List<Peer>(_peers.Values);
            foreach (var p in all)
            {
                p.Closed = true;
                try { p.Client.Close(); } catch (Exception) { }
            }
            lock (_peersLock) _peers.Clear();
        }

        // ------------------------------------------------------------------ utilitaires

        /// <summary>Adresses IPv4 de cette machine (à donner aux amis du même réseau, ou via un VPN).</summary>
        public static List<string> LocalAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var address in Dns.GetHostEntry(Dns.GetHostName()).AddressList)
                    if (address.AddressFamily == AddressFamily.InterNetwork) list.Add(address.ToString());
            }
            catch (Exception) { }
            return list;
        }
    }
}
