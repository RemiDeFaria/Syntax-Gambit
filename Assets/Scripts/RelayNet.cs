using System;
using System.Collections.Generic;

#if AUTODUEL_RELAY
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Relay;
using Unity.Networking.Transport.Utilities;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
#endif

namespace AutoDuel
{
#if AUTODUEL_RELAY

    /// <summary>
    /// Connexion par Unity Relay : l'hôte obtient un code de partie, les amis le saisissent, personne ne voit l'IP des autres.
    /// Utilise Unity Transport (messages fiables et ordonnés) ; les gros messages sont découpés en morceaux de 900 octets.
    /// Tout se passe sur le thread principal : Pump() doit être appelé à chaque Update.
    ///
    /// Pour l'activer : installer les packages Relay, Authentication et Unity Transport, puis ajouter le symbole
    /// AUTODUEL_RELAY dans Player Settings > Scripting Define Symbols.
    /// </summary>
    public class RelayNode : INetwork
    {
        const int ChunkSize = 900;                 // octets utiles par paquet (le MTU est d'environ 1400)
        const int MaxMessageSize = 1 << 20;
        const double ConnectTimeoutSeconds = 15.0;
        const string RelaySecurity = "dtls";

        readonly Queue<NetEvent> _events = new Queue<NetEvent>();
        readonly Dictionary<NetworkConnection, int> _ids = new Dictionary<NetworkConnection, int>();
        readonly Dictionary<int, NetworkConnection> _connections = new Dictionary<int, NetworkConnection>();
        readonly Dictionary<int, Queue<byte[]>> _outbox = new Dictionary<int, Queue<byte[]>>();
        readonly Dictionary<int, List<byte>> _assembly = new Dictionary<int, List<byte>>();

        NetworkSettings _settings;
        bool _settingsCreated;
        NetworkDriver _driver;
        NetworkPipeline _pipeline;
        NetworkConnection _serverConnection;
        int _nextId = 1;
        bool _shutdown;
        bool _clientConnected;
        DateTime _connectStart;

        public bool IsHost { get; private set; }
        public string Status { get; private set; }
        public string JoinCode { get; private set; }

        RelayNode(bool host)
        {
            IsHost = host;
            Status = "Initialisation...";
        }

        public static RelayNode CreateHost()
        {
            var node = new RelayNode(true);
            node.RunHost();
            return node;
        }

        public static RelayNode CreateClient(string joinCode)
        {
            var node = new RelayNode(false);
            node.RunClient(joinCode);
            return node;
        }

        // ------------------------------------------------------------------ démarrage

        static async Task EnsureSignedIn()
        {
            if (UnityServices.State == ServicesInitializationState.Uninitialized)
                await UnityServices.InitializeAsync();
            if (!AuthenticationService.Instance.IsSignedIn)
                await AuthenticationService.Instance.SignInAnonymouslyAsync();
        }

        static RelayServerData ToServerData(Allocation allocation)
        {
#if AUTODUEL_RELAY_ALLOCUTILS
            return AllocationUtils.ToRelayServerData(allocation, RelaySecurity);
#else
            return new RelayServerData(allocation, RelaySecurity);
#endif
        }

        static RelayServerData ToServerData(JoinAllocation allocation)
        {
#if AUTODUEL_RELAY_ALLOCUTILS
            return AllocationUtils.ToRelayServerData(allocation, RelaySecurity);
#else
            return new RelayServerData(allocation, RelaySecurity);
#endif
        }

        async void RunHost()
        {
            try
            {
                Status = "Connexion aux services Unity...";
                await EnsureSignedIn();
                if (_shutdown) return;

                Status = "Création de la partie...";
                Allocation allocation = await RelayService.Instance.CreateAllocationAsync(3);   // 3 autres joueurs au maximum
                string code = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);
                if (_shutdown) return;

                var data = ToServerData(allocation);
                CreateDriver(ref data);

                if (_driver.Bind(NetworkEndpoint.AnyIpv4) != 0) throw new Exception("Impossible d'ouvrir la connexion Relay (Bind).");
                if (_driver.Listen() != 0) throw new Exception("Impossible d'écouter la connexion Relay (Listen).");

                JoinCode = code;
                Status = "Partie prête";
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        async void RunClient(string joinCode)
        {
            try
            {
                Status = "Connexion aux services Unity...";
                await EnsureSignedIn();
                if (_shutdown) return;

                Status = "Recherche de la partie...";
                JoinAllocation allocation = await RelayService.Instance.JoinAllocationAsync(joinCode.Trim().ToUpperInvariant());
                if (_shutdown) return;

                var data = ToServerData(allocation);
                CreateDriver(ref data);

                if (_driver.Bind(NetworkEndpoint.AnyIpv4) != 0) throw new Exception("Impossible d'ouvrir la connexion Relay (Bind).");

                _serverConnection = _driver.Connect(data.Endpoint);
                _connectStart = DateTime.UtcNow;
                Status = "Connexion à l'hôte...";
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        void CreateDriver(ref RelayServerData data)
        {
            _settings = new NetworkSettings(Allocator.Persistent);
            _settingsCreated = true;
            _settings.WithRelayParameters(ref data);
            _driver = NetworkDriver.Create(_settings);
            _pipeline = _driver.CreatePipeline(typeof(ReliableSequencedPipelineStage));
        }

        void Fail(Exception e)
        {
            Status = "Erreur : " + e.Message;
            if (!_shutdown)
            {
                _events.Enqueue(new NetEvent
                {
                    Type = NetEventType.Disconnected, Peer = 0, Data = Wire.EncodeString(e.Message)
                });
            }
        }

        // ------------------------------------------------------------------ boucle réseau (thread principal)

        public void Pump()
        {
            if (_shutdown || !_driver.IsCreated) return;

            _driver.ScheduleUpdate().Complete();

            if (IsHost)
            {
                NetworkConnection accepted;
                while ((accepted = _driver.Accept()) != default(NetworkConnection))
                {
                    int id = _nextId++;
                    _ids[accepted] = id;
                    _connections[id] = accepted;
                    _outbox[id] = new Queue<byte[]>();
                    _events.Enqueue(new NetEvent { Type = NetEventType.Connected, Peer = id });
                }
            }
            else if (!_clientConnected && (DateTime.UtcNow - _connectStart).TotalSeconds > ConnectTimeoutSeconds
                     && _serverConnection != default(NetworkConnection))
            {
                _clientConnected = true;   // évite de répéter l'erreur
                Fail(new TimeoutException("L'hôte ne répond pas (code de partie incorrect ?)."));
                return;
            }

            NetworkConnection connection;
            DataStreamReader stream;
            NetworkPipeline pipeline;
            NetworkEvent.Type type;
            while (_driver.IsCreated && (type = _driver.PopEvent(out connection, out stream, out pipeline)) != NetworkEvent.Type.Empty)
            {
                int id = 0;
                if (IsHost && !_ids.TryGetValue(connection, out id)) continue;

                switch (type)
                {
                    case NetworkEvent.Type.Connect:
                        if (!IsHost)
                        {
                            _clientConnected = true;
                            _connections[0] = _serverConnection;
                            _outbox[0] = new Queue<byte[]>();
                            Status = "Connecté";
                            _events.Enqueue(new NetEvent { Type = NetEventType.Connected, Peer = 0 });
                        }
                        break;

                    case NetworkEvent.Type.Data:
                        Receive(id, ref stream);
                        break;

                    case NetworkEvent.Type.Disconnect:
                        DropPeer(id, connection, "Connexion fermée.");
                        break;
                }
            }

            FlushOutbox();
        }

        void Receive(int id, ref DataStreamReader stream)
        {
            int length = stream.Length;
            if (length < 1) return;

            bool last = stream.ReadByte() == 1;
            List<byte> buffer;
            if (!_assembly.TryGetValue(id, out buffer))
            {
                buffer = new List<byte>();
                _assembly[id] = buffer;
            }
            for (int i = 1; i < length; i++) buffer.Add(stream.ReadByte());

            if (buffer.Count > MaxMessageSize)
            {
                _assembly.Remove(id);
                Kick(id);
                return;
            }
            if (!last) return;

            _assembly.Remove(id);
            if (buffer.Count == 0) return;

            var data = new byte[buffer.Count - 1];
            buffer.CopyTo(1, data, 0, data.Length);
            _events.Enqueue(new NetEvent { Type = NetEventType.Message, Peer = id, MsgType = buffer[0], Data = data });
        }

        void DropPeer(int id, NetworkConnection connection, string reason)
        {
            if (IsHost)
            {
                if (!_connections.ContainsKey(id)) return;
                _ids.Remove(connection);
                _connections.Remove(id);
                _outbox.Remove(id);
                _assembly.Remove(id);
            }
            else
            {
                _connections.Clear();
                _outbox.Clear();
                _assembly.Clear();
            }
            _events.Enqueue(new NetEvent { Type = NetEventType.Disconnected, Peer = id, Data = Wire.EncodeString(reason) });
        }

        void FlushOutbox()
        {
            if (!_driver.IsCreated) return;

            foreach (int id in new List<int>(_outbox.Keys))
            {
                Queue<byte[]> queue = _outbox[id];
                NetworkConnection connection;
                if (!_connections.TryGetValue(id, out connection)) continue;

                // On envoie tant que le réseau accepte des paquets ; le reste attend la prochaine image.
                while (queue.Count > 0)
                {
                    DataStreamWriter writer;
                    if (_driver.BeginSend(_pipeline, connection, out writer) != 0) break;

                    byte[] chunk = queue.Peek();
                    for (int i = 0; i < chunk.Length; i++) writer.WriteByte(chunk[i]);
                    if (_driver.EndSend(writer) < 0) break;

                    queue.Dequeue();
                }
            }
        }

        // ------------------------------------------------------------------ envoi

        public void Send(int peerId, byte msgType, byte[] data)
        {
            Queue<byte[]> queue;
            if (!_outbox.TryGetValue(peerId, out queue)) return;

            data = data ?? new byte[0];
            int total = 1 + data.Length;   // [type][contenu]
            int offset = 0;
            while (offset < total)
            {
                int count = Math.Min(ChunkSize, total - offset);
                var chunk = new byte[1 + count];
                chunk[0] = (byte)(offset + count >= total ? 1 : 0);   // 1 = dernier morceau du message
                for (int i = 0; i < count; i++)
                {
                    int index = offset + i;
                    chunk[1 + i] = index == 0 ? msgType : data[index - 1];
                }
                queue.Enqueue(chunk);
                offset += count;
            }
        }

        public void Broadcast(byte msgType, byte[] data)
        {
            foreach (int id in new List<int>(_outbox.Keys)) Send(id, msgType, data);
        }

        public bool TryDequeue(out NetEvent e)
        {
            if (_events.Count > 0)
            {
                e = _events.Dequeue();
                return true;
            }
            e = default(NetEvent);
            return false;
        }

        public void Kick(int peerId)
        {
            NetworkConnection connection;
            if (!_connections.TryGetValue(peerId, out connection)) return;
            if (_driver.IsCreated) _driver.Disconnect(connection);
            _ids.Remove(connection);
            _connections.Remove(peerId);
            _outbox.Remove(peerId);
            _assembly.Remove(peerId);
        }

        public void Shutdown()
        {
            if (_shutdown) return;
            _shutdown = true;

            if (_driver.IsCreated)
            {
                foreach (var pair in _connections) _driver.Disconnect(pair.Value);
                _driver.ScheduleUpdate().Complete();   // laisse partir les messages de déconnexion
                _driver.Dispose();
            }
            if (_settingsCreated) _settings.Dispose();
            _connections.Clear();
            _ids.Clear();
            _outbox.Clear();
        }
    }

#else

    /// <summary>
    /// Version « vide » utilisée tant que le support Relay n'est pas activé : le projet compile sans les packages Unity Services.
    /// Pour l'activer, voir RelayNode dans la version AUTODUEL_RELAY de ce fichier (packages + symbole de compilation).
    /// </summary>
    public class RelayNode : INetwork
    {
        readonly Queue<NetEvent> _events = new Queue<NetEvent>();
        bool _reported;

        RelayNode(bool host)
        {
            IsHost = host;
        }

        public static RelayNode CreateHost() { return new RelayNode(true); }
        public static RelayNode CreateClient(string joinCode) { return new RelayNode(false); }

        public bool IsHost { get; private set; }
        public string JoinCode { get { return null; } }
        public string Status
        {
            get { return "Le mode Internet (Relay) n'est pas activé : installe les packages Relay puis ajoute le symbole AUTODUEL_RELAY."; }
        }

        public void Pump()
        {
            if (_reported) return;
            _reported = true;
            _events.Enqueue(new NetEvent { Type = NetEventType.Disconnected, Peer = 0, Data = Wire.EncodeString(Status) });
        }

        public bool TryDequeue(out NetEvent e)
        {
            if (_events.Count > 0) { e = _events.Dequeue(); return true; }
            e = default(NetEvent);
            return false;
        }

        public void Send(int peerId, byte msgType, byte[] data) { }
        public void Broadcast(byte msgType, byte[] data) { }
        public void Kick(int peerId) { }
        public void Shutdown() { }
    }

#endif
}
