using System;
using System.Collections.Generic;
using UnityEngine;

namespace AutoDuel
{
    /// <summary>
    /// Match complet en 2D (hot-seat) : préparation (achats, placement, scripts) puis combat,
    /// manche après manche. Aucun asset requis : sprites et interface sont générés par code.
    /// Mets ce script sur un GameObject vide et lance Play.
    ///
    /// La vue ne décide de rien pour le combat : elle fait avancer le moteur d'un tick à intervalle
    /// régulier, puis rejoue les événements produits (déplacement, attaque, mort).
    /// </summary>
    public class BattleView : MonoBehaviour
    {
        [SerializeField] float tickSeconds = 0.1f;               // 10 ticks par seconde, comme dans le moteur
        [SerializeField, Range(0.25f, 8f)] float speed = 1f;     // vitesse de lecture
        [SerializeField] int winScore = 20;                      // points à atteindre (et à avoir devant les autres) pour gagner le match
        [SerializeField] int startingGold = 14;                  // or de chaque équipe à la manche 1
        [SerializeField] int startingRuleBudget = 14;            // règles autorisées par équipe à la manche 1
        [SerializeField] bool[] botTeams = { false, true, true, true };   // équipes jouées par l'ordinateur (A, B, C, D)

        const float FloaterLife = 0.9f;

        class PieceView
        {
            public Piece Piece;
            public Transform Root;
            public SpriteRenderer Body;
            public SpriteRenderer Select;
            public SpriteRenderer HpFill;
            public Color BaseColor;
            public Vector3 Base;       // position lissée (sans l'effet d'attaque)
            public Vector3 Target;     // case visée
            public Vector3 PunchDir;
            public float PunchStart = -10f;
            public float HitStart = -10f;
            public float DeathStart = -10f;
        }

        class Floater
        {
            public Vector3 Pos;
            public float Start;
            public string Text;
        }

        static readonly Team[] AllTeams = { Team.A, Team.B, Team.C, Team.D };
        static readonly Color[] TeamColors =
        {
            new Color(0.25f, 0.55f, 0.95f),   // A : bleu
            new Color(0.92f, 0.36f, 0.36f),   // B : rouge
            new Color(0.30f, 0.75f, 0.40f),   // C : vert
            new Color(0.72f, 0.45f, 0.92f),   // D : violet
        };
        static readonly string[] TeamHexes = { "#6cb0ff", "#ff7f7f", "#7be07f", "#c59bff" };

        static Color ColorOf(Team t) { return TeamColors[(int)t]; }
        static string HexOf(Team t) { return TeamHexes[(int)t]; }

        static Sprite _square;

        Battle _battle;
        Transform _worldRoot;
        Camera _cam;
        readonly List<PieceView> _views = new List<PieceView>();
        readonly List<Floater> _floaters = new List<Floater>();
        readonly List<Rect> _uiRects = new List<Rect>();   // zones couvertes par l'interface (pour ignorer les clics)
        int _eventCursor;
        float _accumulator;
        bool _paused;
        bool _restartRequested;
        bool _startAfterRestart;
        bool _inCombat;                 // false = phase de préparation
        bool _resultApplied;            // le résultat de ce combat a-t-il déjà été compté dans le match ?
        bool _isReplay;                 // true quand on revoit un combat déjà compté
        Vector2 _editorScroll;
        float _panelBottom;
        int _selected;
        bool _showStats = true;         // fiche de stats de la pièce sélectionnée
        int _shopTab;                   // 0 = pièces, 1 = comportements
        Vector2 _shopScroll;
        Vector2 _listScroll;

        // --- partie et réseau
        enum ScreenMode { Menu, Lobby, Game }
        ScreenMode _screen = ScreenMode.Menu;
        GameModel _model;                       // état de la partie (le vrai chez l'hôte / en local, une copie filtrée chez un client)
        INetwork _net;                           // null = partie locale
        int _localTeam;                         // en réseau : mon équipe (0 pour l'hôte)
        readonly Dictionary<int, int> _peerTeam = new Dictionary<int, int>();   // hôte : connexion -> équipe
        readonly string[] _lobbyNames = { "", "", "", "" };                     // client : places du salon
        readonly byte[] _lobbyKinds = new byte[TeamExt.Count];                  // 0 ouverte, 1 joueur, 2 bot
        string _ipText = "127.0.0.1", _portText = "7777", _nameText = "Joueur", _codeText = "";
        int _netMode;                           // 0 = Internet (code, Relay), 1 = direct (IP)
        bool _directHost;                       // la partie hébergée est en TCP direct
        string _menuMessage = "";
        string _toast;
        float _toastUntil;
        bool _connecting;
        bool _pendingLaunch;                    // lancer le combat juste après la reconstruction du plateau
        bool _waitingNext;                      // réseau : j'ai validé la manche suivante, j'attends les autres
        int[] _snapScores;              // score et pactes au lancement du combat (pour revoir le même combat)
        bool[] _snapSpare;

        GUIStyle _letterStyle, _idStyle, _floaterStyle, _labelStyle, _titleStyle,
                 _bannerStyle, _rowStyle, _hudStyle, _smallWrapStyle, _toggleStyle, _fieldStyle;

        MatchState _match { get { return _model.Match; } }
        List<PieceSetup> _setups { get { return _model.Setups; } }
        bool Networked { get { return _net != null; } }
        bool IsHostOrLocal { get { return _net == null || _net.IsHost; } }

        int RuleBudget { get { return _match.RuleBudget; } }

        /// <summary>Puis-je agir pour cette équipe ? En local (plusieurs sur le même écran) : toutes ; en réseau : la mienne.</summary>
        bool CanControl(Team team)
        {
            return !Networked || (int)team == _localTeam;
        }

        // ------------------------------------------------------------------ cycle de vie

        void Start()
        {
            Application.runInBackground = true;   // l'hôte doit continuer à répondre même si la fenêtre n'a plus le focus
            _model = new GameModel(winScore, startingGold, startingRuleBudget);
            for (int i = 0; i < TeamExt.Count; i++)
                _model.IsBot[i] = botTeams != null && i < botTeams.Length && botTeams[i];
            _screen = ScreenMode.Menu;
        }

        void OnDestroy()
        {
            if (_net != null) _net.Shutdown();
        }

        /// <summary>Hôte ou partie locale : démarre un nouveau match et passe en jeu.</summary>
        void BeginMatch()
        {
            _model.NewMatch();
            _snapScores = null;
            _snapSpare = null;
            _selected = 0;
            _isReplay = false;
            _startAfterRestart = false;
            _waitingNext = false;
            _restartRequested = true;
            _screen = ScreenMode.Game;
        }

        void LeaveToMenu(string message)
        {
            if (_net != null) _net.Shutdown();
            _net = null;
            _peerTeam.Clear();
            _connecting = false;
            _localTeam = 0;
            if (_worldRoot != null) Destroy(_worldRoot.gameObject);
            _worldRoot = null;
            _battle = null;
            _views.Clear();
            _inCombat = false;
            _pendingLaunch = false;
            _restartRequested = false;
            _menuMessage = message ?? "";
            _model = new GameModel(winScore, startingGold, startingRuleBudget);
            for (int i = 0; i < TeamExt.Count; i++)
                _model.IsBot[i] = botTeams != null && i < botTeams.Length && botTeams[i];
            _screen = ScreenMode.Menu;
        }

        void ShowToast(string text)
        {
            _toast = text;
            _toastUntil = Time.time + 4f;
        }

        void Restart()
        {
            if (_worldRoot != null) Destroy(_worldRoot.gameObject);
            _worldRoot = new GameObject("BattleWorld").transform;
            _views.Clear();
            _floaters.Clear();

            // Les pièces du moteur partagent les scripts de _setups : les modifier ici modifie le combat à venir.
            _battle = new Battle(NewConfig(), _setups);
            _eventCursor = 0;
            _accumulator = 0f;
            _paused = false;
            _restartRequested = false;
            _inCombat = _startAfterRestart;
            _startAfterRestart = false;
            _resultApplied = _isReplay;
            _selected = Mathf.Clamp(_selected, 0, _setups.Count - 1);

            BuildBoard();
            BuildPieces();
            SetupCamera();
        }

        void Update()
        {
            PollNetwork();
            if (_screen != ScreenMode.Game || _model == null) return;

            if (_restartRequested) Restart();
            if (_pendingLaunch && _battle != null)
            {
                _pendingLaunch = false;
                LaunchCombat();
            }
            if (_battle == null) return;

            if (_inCombat && !_paused && _battle.Result == BattleResult.InProgress)
            {
                _accumulator += Time.deltaTime * speed;
                int guard = 0;
                while (_accumulator >= tickSeconds && guard++ < 20 &&
                       _battle.Result == BattleResult.InProgress)
                {
                    _accumulator -= tickSeconds;
                    StepOnce();
                }
            }

            // Le résultat d'un combat n'est compté qu'une seule fois dans le score du match.
            if (_inCombat && !_resultApplied && _battle.Result != BattleResult.InProgress)
            {
                var gains = new int[TeamExt.Count];
                foreach (var team in AllTeams) gains[(int)team] = _battle.RoundPoints(team);
                _match.ApplyRound(gains);
                _resultApplied = true;
            }

            _floaters.RemoveAll(f => Time.time - f.Start > FloaterLife);
            UpdateViews(Time.deltaTime);
        }

        /// <summary>Configuration du combat : score et pactes figés au lancement (le replay refait le même combat).</summary>
        BattleConfig NewConfig()
        {
            var cfg = new BattleConfig();
            if (_isReplay && _snapScores != null)
            {
                cfg.Scores = (int[])_snapScores.Clone();
                cfg.Spare = (bool[])_snapSpare.Clone();
            }
            else
            {
                cfg.Scores = (int[])_match.Score.Clone();
                cfg.Spare = (bool[])_match.Spare.Clone();
            }
            return cfg;
        }

        // ------------------------------------------------------------------ déroulement de la partie

        /// <summary>Score et pactes sont figés pour ce combat (le replay refera exactement le même), puis le combat démarre.</summary>
        void LaunchCombat()
        {
            _snapScores = (int[])_match.Score.Clone();
            _snapSpare = (bool[])_match.Spare.Clone();
            _battle.Config.Scores = (int[])_snapScores.Clone();
            _battle.Config.Spare = (bool[])_snapSpare.Clone();
            _inCombat = true;
            _paused = false;
            _waitingNext = false;
        }

        /// <summary>Hôte ou local : tout le monde est prêt, le combat commence (les clients reçoivent l'état complet).</summary>
        void StartCombatNow()
        {
            _model.Phase = GamePhase.Combat;
            _model.ClearReady();
            if (_net != null) _net.Broadcast(Msg.StartCombat, Wire.EncodeSnapshot(_model, -1));
            _pendingLaunch = true;
            _restartRequested = true;   // plateau reconstruit avec les dernières modifications avant le lancement
        }

        /// <summary>Hôte ou local : manche suivante (ou nouveau match), puis état de préparation envoyé aux clients.</summary>
        void StartNextRoundNow()
        {
            bool newMatch = _match.IsOver;
            _model.NextRound();
            if (newMatch) _selected = 0;
            _snapScores = null;
            _snapSpare = null;
            _isReplay = false;
            _startAfterRestart = false;
            _waitingNext = false;
            _restartRequested = true;
            BroadcastState();
        }

        /// <summary>Hôte : si tous les joueurs humains sont prêts, on passe à l'étape suivante.</summary>
        void CheckAdvance()
        {
            if (_net == null || !_net.IsHost || _screen != ScreenMode.Game) return;
            if (!_model.AllHumansReady()) return;
            if (_model.Phase == GamePhase.Prepare) StartCombatNow();
            else if (_model.Phase == GamePhase.Combat) StartNextRoundNow();
        }

        // ------------------------------------------------------------------ commandes

        /// <summary>Une action de l'équipe donnée. Chez un client elle part à l'hôte ; ailleurs elle est validée et appliquée ici.</summary>
        void SendCommand(Team team, Command command)
        {
            if (_net != null && !_net.IsHost)
            {
                _net.Send(0, Msg.Command, Wire.Encode(command));
                return;
            }

            string error;
            if (_model.Apply(team, command, out error)) AfterApplied(command);
            else if (!string.IsNullOrEmpty(error)) ShowToast(error);
        }

        /// <summary>Après une commande acceptée (chez l'hôte ou en local).</summary>
        void AfterApplied(Command command)
        {
            if (command.Type == CommandType.BuyPiece || command.Type == CommandType.SellPiece ||
                command.Type == CommandType.MovePiece)
                _restartRequested = true;   // le plateau doit refléter la nouvelle armée

            BroadcastState();
            CheckAdvance();
        }

        /// <summary>Hôte : envoie à chaque client l'état de la préparation (filtré pour lui) ou, pendant le combat, qui est prêt.</summary>
        void BroadcastState()
        {
            if (_net == null || !_net.IsHost) return;
            if (_model.Phase == GamePhase.Prepare)
            {
                foreach (var pair in _peerTeam)
                    _net.Send(pair.Key, Msg.Snapshot, Wire.EncodeSnapshot(_model, pair.Value));
            }
            else
            {
                _net.Broadcast(Msg.ReadyInfo, Wire.EncodeReady(_model));
            }
        }

        // ------------------------------------------------------------------ réseau

        void PollNetwork()
        {
            if (_net == null) return;
            _net.Pump();
            NetEvent e;
            int guard = 0;
            while (guard++ < 200 && _net != null && _net.TryDequeue(out e))
            {
                try
                {
                    if (_net.IsHost) HandleHostEvent(e);
                    else HandleClientEvent(e);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("Message réseau ignoré : " + ex.Message);
                }
            }
        }

        // ---- côté hôte

        void HandleHostEvent(NetEvent e)
        {
            switch (e.Type)
            {
                case NetEventType.Connected:
                {
                    int slot = FreeSlot();
                    if (_model.Phase != GamePhase.Lobby || slot < 0)
                    {
                        _net.Send(e.Peer, Msg.Reject, Wire.EncodeString(
                            _model.Phase != GamePhase.Lobby ? "La partie a déjà commencé." : "La partie est complète."));
                        _net.Kick(e.Peer);
                        return;
                    }
                    _peerTeam[e.Peer] = slot;
                    _model.Names[slot] = "Joueur " + (char)('A' + slot);
                    _net.Send(e.Peer, Msg.Welcome, new[] { (byte)slot });
                    BroadcastLobby();
                    break;
                }

                case NetEventType.Disconnected:
                {
                    int team;
                    if (!_peerTeam.TryGetValue(e.Peer, out team))
                    {
                        // Échec du service Relay côté hôte (pas un ami qui part).
                        if (e.Peer == 0 && !_directHost)
                            LeaveToMenu("Impossible de créer la partie : " + (e.Data != null ? Wire.DecodeString(e.Data) : ""));
                        return;
                    }
                    _peerTeam.Remove(e.Peer);
                    if (_model.Phase == GamePhase.Lobby)
                    {
                        BroadcastLobby();
                        return;
                    }
                    // En pleine partie : un bot reprend l'équipe.
                    _model.MakeBot((Team)team);
                    ShowToast(_model.Names[team] + " a quitté la partie : un bot reprend l'équipe " + (Team)team + ".");
                    if (_model.Phase == GamePhase.Prepare && !_inCombat) _restartRequested = true;
                    BroadcastState();
                    CheckAdvance();
                    break;
                }

                case NetEventType.Message:
                {
                    int team;
                    if (!_peerTeam.TryGetValue(e.Peer, out team)) return;

                    if (e.MsgType == Msg.Hello)
                    {
                        string name = Wire.DecodeString(e.Data).Trim();
                        if (name.Length > 16) name = name.Substring(0, 16);
                        if (name.Length == 0) name = "Joueur " + (char)('A' + team);
                        _model.Names[team] = name;
                        BroadcastLobby();
                    }
                    else if (e.MsgType == Msg.Command)
                    {
                        var command = Wire.DecodeCommand(e.Data);
                        string error;
                        if (_model.Apply((Team)team, command, out error)) AfterApplied(command);
                        else
                        {
                            _net.Send(e.Peer, Msg.Error, Wire.EncodeString(error ?? "Commande refusée."));
                            BroadcastState();   // renvoie l'état de référence au client
                        }
                    }
                    break;
                }
            }
        }

        /// <summary>Première place (hors hôte) occupée par un humain et pas encore prise.</summary>
        int FreeSlot()
        {
            for (int t = 1; t < TeamExt.Count; t++)
            {
                if (_model.IsBot[t] || _peerTeam.ContainsValue(t)) continue;
                return t;
            }
            return -1;
        }

        string PeerNameOrEmpty(int team)
        {
            return _peerTeam.ContainsValue(team) ? _model.Names[team] : "";
        }

        void BroadcastLobby()
        {
            if (_net == null || !_net.IsHost) return;
            var kinds = new byte[TeamExt.Count];
            var names = new string[TeamExt.Count];
            for (int t = 0; t < TeamExt.Count; t++)
            {
                if (t == 0) { kinds[t] = 1; names[t] = _model.Names[0]; }
                else if (_model.IsBot[t]) { kinds[t] = 2; names[t] = "Bot"; }
                else if (_peerTeam.ContainsValue(t)) { kinds[t] = 1; names[t] = _model.Names[t]; }
                else { kinds[t] = 0; names[t] = ""; }
            }
            _net.Broadcast(Msg.Lobby, Wire.EncodeLobby(names, kinds));
        }

        bool LobbyReady()
        {
            for (int t = 1; t < TeamExt.Count; t++)
                if (!_model.IsBot[t] && !_peerTeam.ContainsValue(t)) return false;
            return true;
        }

        // ---- côté client

        void HandleClientEvent(NetEvent e)
        {
            switch (e.Type)
            {
                case NetEventType.Connected:
                    _net.Send(0, Msg.Hello, Wire.EncodeString(_nameText));
                    break;

                case NetEventType.Disconnected:
                {
                    string reason = e.Data != null ? Wire.DecodeString(e.Data) : "";
                    LeaveToMenu(_connecting ? "Connexion impossible : " + reason : "Connexion perdue. " + reason);
                    break;
                }

                case NetEventType.Message:
                    switch (e.MsgType)
                    {
                        case Msg.Welcome:
                            _localTeam = e.Data[0];
                            _connecting = false;
                            _screen = ScreenMode.Lobby;
                            break;
                        case Msg.Lobby:
                            Wire.DecodeLobby(e.Data, _lobbyNames, _lobbyKinds);
                            break;
                        case Msg.Snapshot:
                            Wire.DecodeSnapshot(e.Data, _model);
                            _isReplay = false;
                            _startAfterRestart = false;
                            _waitingNext = false;
                            _restartRequested = true;
                            _screen = ScreenMode.Game;
                            break;
                        case Msg.StartCombat:
                            Wire.DecodeSnapshot(e.Data, _model);
                            _isReplay = false;
                            _startAfterRestart = false;
                            _waitingNext = false;
                            _pendingLaunch = true;
                            _restartRequested = true;
                            _screen = ScreenMode.Game;
                            break;
                        case Msg.ReadyInfo:
                            Wire.DecodeReady(e.Data, _model);
                            break;
                        case Msg.Reject:
                            LeaveToMenu(Wire.DecodeString(e.Data));
                            break;
                        case Msg.Error:
                            ShowToast(Wire.DecodeString(e.Data));
                            break;
                    }
                    break;
            }
        }

        void StepOnce()
        {
            _battle.Step();
            ProcessEvents();
        }

        // ------------------------------------------------------------------ construction de la scène

        void BuildBoard()
        {
            int w = _battle.Config.Width;
            int h = _battle.Config.Height;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool light = (x + y) % 2 == 0;
                    var color = light ? new Color(0.22f, 0.25f, 0.31f) : new Color(0.16f, 0.18f, 0.23f);

                    // Le coin de chaque équipe (sa zone de placement) est légèrement teinté.
                    foreach (var team in AllTeams)
                        if (_battle.Config.InPlacementZone(team, new Vec2(x, y)))
                            color = Color.Lerp(color, ColorOf(team), 0.2f);

                    MakeSprite(_worldRoot, "Tile " + x + "," + y, color,
                               CellToWorld(new Vec2(x, y)), new Vector2(0.98f, 0.98f), -2);
                }
            }
        }

        void BuildPieces()
        {
            foreach (var p in _battle.Pieces)
            {
                var root = new GameObject("Piece " + p.Id + " " + p.Stats.Name).transform;
                root.SetParent(_worldRoot, false);
                Vector3 pos = CellToWorld(p.Pos);
                root.position = pos;

                var view = new PieceView
                {
                    Piece = p, Root = root, Base = pos, Target = pos,
                    BaseColor = ColorOf(p.Team)
                };

                view.Select = MakeSprite(root, "Selection", Color.white, Vector3.zero, new Vector2(1.04f, 1.04f), 1);
                var ring = p.IsKing ? new Color(1f, 0.84f, 0.2f) : new Color(0f, 0f, 0f, 0f);
                MakeSprite(root, "Outline", ring, Vector3.zero, new Vector2(0.9f, 0.9f), 2);
                view.Body = MakeSprite(root, "Body", view.BaseColor, Vector3.zero, new Vector2(0.78f, 0.78f), 3);
                MakeSprite(root, "HpBack", new Color(0.05f, 0.05f, 0.07f, 0.9f),
                           new Vector3(0f, -0.46f, 0f), new Vector2(0.82f, 0.11f), 4);
                view.HpFill = MakeSprite(root, "HpFill", Color.green,
                                         new Vector3(0f, -0.46f, 0f), new Vector2(0.8f, 0.09f), 5);
                _views.Add(view);
            }
        }

        void SetupCamera()
        {
            _cam = Camera.main;
            if (_cam == null)
            {
                var go = new GameObject("Main Camera");
                go.tag = "MainCamera";
                _cam = go.AddComponent<Camera>();
            }
            _cam.orthographic = true;
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.07f, 0.08f, 0.11f);
            _cam.transform.position = new Vector3(0f, 0f, -10f);

            float w = _battle.Config.Width;
            float h = _battle.Config.Height;
            _cam.orthographicSize = Mathf.Max(h / 2f + 0.8f, (w / 2f + 0.8f) / _cam.aspect);
        }

        Vector3 CellToWorld(Vec2 c)
        {
            return new Vector3(c.X - (_battle.Config.Width - 1) / 2f,
                               c.Y - (_battle.Config.Height - 1) / 2f, 0f);
        }

        static Sprite Square()
        {
            if (_square != null) return _square;
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, Color.white);
            tex.Apply();
            tex.filterMode = FilterMode.Point;
            _square = Sprite.Create(tex, new Rect(0, 0, 1, 1), new Vector2(0.5f, 0.5f), 1f);
            return _square;
        }

        static SpriteRenderer MakeSprite(Transform parent, string name, Color color,
                                         Vector3 position, Vector2 size, int order)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = parent.position + position;
            go.transform.localScale = new Vector3(size.x, size.y, 1f);
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = Square();
            sr.color = color;
            sr.sortingOrder = order;
            return sr;
        }

        // ------------------------------------------------------------------ rejeu des événements

        void ProcessEvents()
        {
            for (; _eventCursor < _battle.Events.Count; _eventCursor++)
            {
                var e = _battle.Events[_eventCursor];
                var v = _views[e.PieceId];
                switch (e.Type)
                {
                    case BattleEventType.Move:
                        v.Target = CellToWorld(e.To);
                        break;

                    case BattleEventType.Attack:
                    {
                        var t = _views[e.TargetId];
                        Vector3 dir = t.Target - v.Target;
                        dir.z = 0f;
                        v.PunchDir = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.up;
                        v.PunchStart = Time.time;
                        t.HitStart = Time.time;
                        _floaters.Add(new Floater
                        {
                            Pos = t.Root.position, Start = Time.time, Text = "-" + e.Amount
                        });
                        break;
                    }

                    case BattleEventType.Death:
                        v.DeathStart = Time.time;
                        break;
                }
            }
        }

        void UpdateViews(float dt)
        {
            float k = 1f - Mathf.Exp(-dt * 18f * Mathf.Max(1f, speed));
            for (int i = 0; i < _views.Count; i++)
            {
                var v = _views[i];
                if (!v.Root.gameObject.activeSelf) continue;
                var p = v.Piece;

                // Position lissée + petit coup en avant quand la pièce attaque.
                v.Base = Vector3.Lerp(v.Base, v.Target, k);
                float pt = Time.time - v.PunchStart;
                Vector3 offset = Vector3.zero;
                if (pt >= 0f && pt < 0.18f)
                    offset = v.PunchDir * 0.28f * Mathf.Sin(pt / 0.18f * Mathf.PI);
                v.Root.position = v.Base + offset;

                // Flash blanc quand elle encaisse un coup.
                float ht = Time.time - v.HitStart;
                v.Body.color = (ht >= 0f && ht < 0.15f) ? Color.white : v.BaseColor;

                // Barre de vie.
                float ratio = Mathf.Clamp01(p.Hp / (float)p.Stats.MaxHp);
                v.HpFill.transform.localScale = new Vector3(0.8f * ratio, 0.09f, 1f);
                v.HpFill.transform.position = v.Root.position + new Vector3(-0.4f * (1f - ratio), -0.46f, 0f);
                v.HpFill.color = Color.Lerp(new Color(0.9f, 0.2f, 0.2f), new Color(0.3f, 0.85f, 0.4f), ratio);

                v.Select.enabled = (i == _selected);

                // Disparition à la mort.
                if (!p.Alive)
                {
                    float s = Mathf.Clamp01(1f - (Time.time - v.DeathStart) / 0.35f);
                    v.Root.localScale = Vector3.one * s;
                    if (s <= 0f) v.Root.gameObject.SetActive(false);
                }
            }

        }

        // ------------------------------------------------------------------ interface (IMGUI)

        void OnGUI()
        {
            if (_model == null) return;
            EnsureStyles();
            if (_screen == ScreenMode.Menu) { DrawMenu(); return; }
            if (_screen == ScreenMode.Lobby) { DrawLobby(); return; }
            if (_battle == null || _cam == null || _views.Count == 0) return;
            _uiRects.Clear();

            float px = PixelsPerUnit();
            DrawPieceLabels(px);
            DrawFloaters(px);
            DrawMatchHud();
            DrawPanel();
            if (!_inCombat)
            {
                DrawShop();
                DrawEditor();
            }
            DrawControls();
            DrawResult();
            DrawStatsCard();
            DrawToast();
            DrawLeaveButton();

            // En dernier : un clic déjà consommé par un bouton n'arrive pas jusqu'ici.
            HandleBoardClick();
        }

        void EnsureStyles()
        {
            if (_letterStyle != null) return;

            _letterStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            _letterStyle.normal.textColor = Color.white;

            _idStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, fontStyle = FontStyle.Bold };
            _idStyle.normal.textColor = new Color(1f, 1f, 1f, 0.75f);

            _floaterStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            _floaterStyle.normal.textColor = new Color(1f, 0.9f, 0.35f);

            _labelStyle = new GUIStyle(GUI.skin.label) { richText = true, fontSize = 13 };
            _labelStyle.normal.textColor = Color.white;

            _titleStyle = new GUIStyle(_labelStyle) { fontSize = 15, fontStyle = FontStyle.Bold };

            _bannerStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, fontSize = 28, richText = true
            };
            _bannerStyle.normal.textColor = Color.white;

            _rowStyle = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, richText = true, fontSize = 12 };

            _hudStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, richText = true, fontSize = 13 };
            _hudStyle.normal.textColor = Color.white;

            _smallWrapStyle = new GUIStyle(_labelStyle) { fontSize = 11, wordWrap = true };
            _toggleStyle = new GUIStyle(GUI.skin.toggle) { richText = true, fontSize = 12 };
            _toggleStyle.normal.textColor = Color.white;
            _toggleStyle.onNormal.textColor = Color.white;
            _fieldStyle = new GUIStyle(GUI.skin.textField) { fontSize = 14, alignment = TextAnchor.MiddleLeft };
        }

        float PixelsPerUnit()
        {
            Vector3 a = _cam.WorldToScreenPoint(Vector3.zero);
            Vector3 b = _cam.WorldToScreenPoint(Vector3.right);
            return Mathf.Abs(b.x - a.x);
        }

        // ------------------------------------------------------------------ menu et salon

        void DrawMenu()
        {
            float w = 460f, h = 500f;
            var box = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);
            GUI.Box(box, GUIContent.none);
            float x = box.x + 20f, y = box.y + 14f, iw = w - 40f;

            GUI.Label(new Rect(x, y, iw, 34f), "<size=24><b>AutoDuel</b></size>", _labelStyle);
            GUI.Label(new Rect(x, y + 34f, iw, 20f), "<size=12><color=#a8a8b8>Quatre rois, des scripts, un seul survivant.</color></size>", _labelStyle);
            y += 66f;

            GUI.enabled = !_connecting;
            if (GUI.Button(new Rect(x, y, iw, 40f), "Jouer seul / en local  (bots modifiables)"))
            {
                _menuMessage = "";
                BeginMatch();
            }
            y += 56f;

            GUI.Label(new Rect(x, y, iw, 22f), "<b>Multijoueur</b> (jusqu'à 4 joueurs, bots possibles)", _labelStyle);
            y += 28f;
            GUI.Label(new Rect(x, y, 70f, 24f), "Pseudo", _labelStyle);
            _nameText = GUI.TextField(new Rect(x + 70f, y, iw - 70f, 26f), _nameText, 16, _fieldStyle);
            y += 36f;

            _netMode = GUI.Toolbar(new Rect(x, y, iw, 28f), _netMode, new[] { "Internet (code)", "Direct (IP)" });
            y += 38f;

            if (_netMode == 0)
            {
                if (GUI.Button(new Rect(x, y, iw, 32f), "Créer une partie (tu recevras un code)")) HostGame();
                y += 42f;
                GUI.Label(new Rect(x, y, 100f, 24f), "Code", _labelStyle);
                _codeText = GUI.TextField(new Rect(x + 100f, y, iw - 100f, 26f), _codeText, 12, _fieldStyle);
                y += 36f;
                if (GUI.Button(new Rect(x, y, iw, 32f), _connecting ? "Connexion en cours..." : "Rejoindre avec ce code")) JoinGame();
            }
            else
            {
                GUI.Label(new Rect(x, y, 70f, 24f), "Port", _labelStyle);
                _portText = GUI.TextField(new Rect(x + 70f, y, 90f, 26f), _portText, 5, _fieldStyle);
                if (GUI.Button(new Rect(x + 180f, y - 2f, iw - 180f, 30f), "Héberger une partie")) HostGame();
                y += 44f;
                GUI.Label(new Rect(x, y, 70f, 24f), "Adresse", _labelStyle);
                _ipText = GUI.TextField(new Rect(x + 70f, y, iw - 70f, 26f), _ipText, 64, _fieldStyle);
                y += 36f;
                if (GUI.Button(new Rect(x, y, iw, 32f), _connecting ? "Connexion en cours..." : "Rejoindre cette adresse")) JoinGame();
            }
            GUI.enabled = true;
            y += 46f;

            if (_connecting && GUI.Button(new Rect(x, y - 8f, iw, 26f), "Annuler")) LeaveToMenu("");

            if (!string.IsNullOrEmpty(_menuMessage))
                GUI.Label(new Rect(x, y + 20f, iw, 60f), "<color=#ffb347>" + _menuMessage + "</color>", _smallWrapStyle);
        }

        void HostGame()
        {
            _directHost = _netMode == 1;
            if (_directHost)
            {
                int port;
                if (!int.TryParse(_portText, out port) || port < 1024 || port > 65535)
                {
                    _menuMessage = "Port invalide (entre 1024 et 65535).";
                    return;
                }

                var tcp = new NetNode();
                string error;
                if (!tcp.StartHost(port, out error))
                {
                    _menuMessage = error;
                    return;
                }
                _net = tcp;
            }
            else
            {
                _net = RelayNode.CreateHost();
            }

            _menuMessage = "";
            _localTeam = 0;
            _peerTeam.Clear();
            for (int t = 0; t < TeamExt.Count; t++) _model.IsBot[t] = false;   // places ouvertes aux amis ; l'hôte choisit les bots
            _model.Names[0] = string.IsNullOrWhiteSpace(_nameText) ? "Hôte" : _nameText.Trim();
            _screen = ScreenMode.Lobby;
        }

        void JoinGame()
        {
            _directHost = false;
            if (_netMode == 0)
            {
                string code = (_codeText ?? "").Trim().ToUpperInvariant();
                if (code.Length < 4)
                {
                    _menuMessage = "Entre le code de la partie donné par l'hôte.";
                    return;
                }
                _net = RelayNode.CreateClient(code);
                _connecting = true;
                _menuMessage = "Connexion à la partie " + code + "...";
                return;
            }

            int port;
            if (!int.TryParse(_portText, out port) || port < 1 || port > 65535)
            {
                _menuMessage = "Port invalide.";
                return;
            }
            if (string.IsNullOrWhiteSpace(_ipText))
            {
                _menuMessage = "Entre l'adresse de l'hôte.";
                return;
            }

            var client = new NetNode();
            _net = client;
            _connecting = true;
            _menuMessage = "Connexion à " + _ipText.Trim() + ":" + port + "...";
            client.Connect(_ipText.Trim(), port);
        }

        void DrawLobby()
        {
            bool host = _net != null && _net.IsHost;
            float w = 500f, h = host ? 470f : 330f;
            var box = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);
            GUI.Box(box, GUIContent.none);
            float x = box.x + 20f, y = box.y + 14f, iw = w - 40f;

            GUI.Label(new Rect(x, y, iw, 30f), "<size=22><b>Salon</b></size>" + (host ? "  (tu es l'hôte)" : ""), _labelStyle);
            y += 40f;

            for (int t = 0; t < TeamExt.Count; t++)
            {
                var team = (Team)t;
                string status;
                bool isBot, filled;
                if (host)
                {
                    isBot = _model.IsBot[t];
                    filled = t == 0 || _peerTeam.ContainsValue(t);
                    status = t == 0 ? _model.Names[0] + "  (toi)"
                           : isBot ? "Bot"
                           : filled ? _model.Names[t] : "En attente d'un ami...";
                }
                else
                {
                    isBot = _lobbyKinds[t] == 2;
                    filled = _lobbyKinds[t] != 0;
                    status = _lobbyKinds[t] == 2 ? "Bot"
                           : _lobbyKinds[t] == 1 ? _lobbyNames[t] + (t == _localTeam ? "  (toi)" : "")
                           : "Place ouverte";
                }

                GUI.Label(new Rect(x, y, 90f, 28f), "<color=" + HexOf(team) + "><b>Équipe " + team + "</b></color>", _labelStyle);
                GUI.Label(new Rect(x + 90f, y, iw - 90f - (host && t > 0 ? 130f : 0f), 28f),
                          isBot ? "<color=#a8a8b8>" + status + "</color>" : (filled ? status : "<color=#ffb347>" + status + "</color>"),
                          _labelStyle);

                if (host && t > 0 && GUI.Button(new Rect(x + iw - 120f, y - 2f, 120f, 28f), isBot ? "Bot -> Humain" : "Humain -> Bot"))
                {
                    if (isBot)
                    {
                        _model.IsBot[t] = false;
                    }
                    else
                    {
                        _model.IsBot[t] = true;
                        foreach (var pair in new List<KeyValuePair<int, int>>(_peerTeam))
                        {
                            if (pair.Value != t) continue;
                            _net.Send(pair.Key, Msg.Reject, Wire.EncodeString("L'hôte a remplacé ta place par un bot."));
                            _net.Kick(pair.Key);
                            _peerTeam.Remove(pair.Key);
                        }
                    }
                    BroadcastLobby();
                }
                y += 36f;
            }
            y += 6f;

            if (host)
            {
                if (_directHost)
                {
                    var addresses = NetNode.LocalAddresses();
                    string ips = addresses.Count > 0 ? string.Join("   ", addresses.ToArray()) : "(introuvable)";
                    GUI.Label(new Rect(x, y, iw, 20f), "<b>Adresse à donner à tes amis</b>  (port " + _portText + ")", _labelStyle);
                    GUI.Label(new Rect(x, y + 22f, iw, 22f), "<color=#7be07f>" + ips + "</color>", _labelStyle);
                    GUI.Label(new Rect(x, y + 48f, iw, 64f),
                              "Même réseau (box/wifi) : utilise l'adresse ci-dessus. À distance : un VPN comme Tailscale ou Radmin, "
                              + "ou ouvre le port " + _portText + " (TCP) sur ta box et donne ton IP publique.", _smallWrapStyle);
                }
                else
                {
                    string code = _net.JoinCode;
                    GUI.Label(new Rect(x, y, iw, 20f), "<b>Code de la partie</b>  (à donner à tes amis, pas d'IP nécessaire)", _labelStyle);
                    if (string.IsNullOrEmpty(code))
                    {
                        GUI.Label(new Rect(x, y + 24f, iw, 40f), "<color=#ffb347>" + _net.Status + "</color>", _labelStyle);
                    }
                    else
                    {
                        GUI.Label(new Rect(x, y + 22f, iw - 110f, 40f), "<size=28><b><color=#7be07f>" + code + "</color></b></size>", _labelStyle);
                        if (GUI.Button(new Rect(x + iw - 100f, y + 26f, 100f, 28f), "Copier")) GUIUtility.systemCopyBuffer = code;
                    }
                }
                y += 116f;

                GUI.enabled = LobbyReady();
                if (GUI.Button(new Rect(x, y, iw, 38f), LobbyReady() ? "Lancer la partie" : "Attends tes amis (ou mets un bot)"))
                {
                    BeginMatch();
                    BroadcastState();
                }
                GUI.enabled = true;
                y += 46f;
                if (GUI.Button(new Rect(x, y, iw, 28f), "Annuler et revenir au menu")) LeaveToMenu("");
            }
            else
            {
                GUI.Label(new Rect(x, y, iw, 24f), "En attente du lancement par l'hôte...", _labelStyle);
                y += 40f;
                if (GUI.Button(new Rect(x, y, iw, 30f), "Quitter le salon")) LeaveToMenu("");
            }
        }

        void DrawToast()
        {
            if (string.IsNullOrEmpty(_toast) || Time.time > _toastUntil) return;
            var r = new Rect((Screen.width - 520f) / 2f, 40f, 520f, 26f);
            GUI.Box(r, GUIContent.none);
            GUI.Label(r, "<color=#ffb347>" + _toast + "</color>", _hudStyle);
        }

        void DrawLeaveButton()
        {
            var r = new Rect(Screen.width - 110f, Screen.height - 44f, 100f, 34f);
            if (_inCombat) { r.x = 10f; }
            _uiRects.Add(r);
            if (GUI.Button(r, Networked ? "Quitter" : "Menu")) LeaveToMenu("");
        }

        void DrawPieceLabels(float px)
        {
            _letterStyle.fontSize = Mathf.Max(10, Mathf.RoundToInt(px * 0.42f));
            _idStyle.fontSize = Mathf.Max(8, Mathf.RoundToInt(px * 0.2f));

            foreach (var v in _views)
            {
                if (!v.Root.gameObject.activeSelf) continue;
                Vector3 sp = _cam.WorldToScreenPoint(v.Root.position);
                float cx = sp.x;
                float cy = Screen.height - sp.y;
                var rect = new Rect(cx - px / 2f, cy - px / 2f, px, px);

                GUI.Label(rect, v.Piece.Stats.Name.Substring(0, 1).ToUpper(), _letterStyle);
                GUI.Label(new Rect(rect.x + px * 0.14f, rect.y + px * 0.10f, px * 0.5f, px * 0.3f),
                          "#" + v.Piece.Id, _idStyle);
            }
        }

        void DrawFloaters(float px)
        {
            _floaterStyle.fontSize = Mathf.Max(12, Mathf.RoundToInt(px * 0.3f));
            var previous = GUI.color;
            foreach (var f in _floaters)
            {
                float t = (Time.time - f.Start) / FloaterLife;
                if (t < 0f || t > 1f) continue;
                Vector3 sp = _cam.WorldToScreenPoint(f.Pos + Vector3.up * (0.2f + 0.6f * t));
                GUI.color = new Color(1f, 1f, 1f, 1f - t);
                GUI.Label(new Rect(sp.x - 40f, Screen.height - sp.y - 15f, 80f, 30f), f.Text, _floaterStyle);
            }
            GUI.color = previous;
        }

        /// <summary>Bandeau du haut : manche, points des 4 équipes et budget de règles.</summary>
        void DrawMatchHud()
        {
            float w = 780f, h = 28f;
            var r = new Rect((Screen.width - w) / 2f, 8f, w, h);
            GUI.Box(r, GUIContent.none);
            _uiRects.Add(r);

            string scores = "";
            foreach (var team in AllTeams)
                scores += "<color=" + HexOf(team) + "><b>" + team + " " + _match.Score[(int)team] + "</b></color>   ";

            GUI.Label(r,
                "Manche " + _match.Round + "   |   Points   " + scores +
                "(premier à " + _match.TargetScore + ")   |   Règles max : " + RuleBudget, _hudStyle);
        }

        void DrawPanel()
        {
            const float rowH = 24f;
            const int visibleRows = 6;
            float x = 10f, y = 10f, w = 340f;

            var sel = _views[Mathf.Clamp(_selected, 0, _views.Count - 1)].Piece;
            int ruleCount = (_inCombat && sel.Script != null) ? sel.Script.Rules.Count : 0;
            float listH = Mathf.Min(_views.Count, visibleRows) * (rowH + 2f);
            int budgetLines = Networked ? 1 : TeamExt.Count;
            float footer = _inCombat ? 36f + ruleCount * 20f : budgetLines * 20f + 8f;
            float h = 58f + listH + 6f + footer + 8f;

            _panelBottom = y + h;
            _uiRects.Add(new Rect(x, y, w, h));

            GUI.Box(new Rect(x, y, w, h), GUIContent.none);
            GUI.Label(new Rect(x + 10f, y + 6f, w - 20f, 24f),
                      _inCombat ? "Combat - tick " + _battle.Tick
                          : "Préparation - manche " + _match.Round + (Networked ? "  -  tu es l'équipe " + (Team)_localTeam : ""),
                _titleStyle);

            string hp = "PV";
            foreach (var team in AllTeams)
            {
                string c = _battle.IsEliminated(team) ? "#777777" : HexOf(team);
                hp += "  <color=" + c + ">" + team + " : " + _battle.TotalHp(team) + "</color>";
            }
            GUI.Label(new Rect(x + 10f, y + 30f, w - 20f, 22f), hp, _labelStyle);

            float cy = y + 58f;
            var viewRect = new Rect(x + 4f, cy, w - 8f, listH);
            var contentRect = new Rect(0f, 0f, w - 28f, _views.Count * (rowH + 2f));
            _listScroll = GUI.BeginScrollView(viewRect, _listScroll, contentRect);
            for (int i = 0; i < _views.Count; i++)
            {
                var p = _views[i].Piece;
                string status;
                if (!_inCombat)
                    status = CanControl(p.Team)
                        ? p.Pos + "   " + (p.Script != null ? p.Script.Rules.Count : 0) + "/" + SlotsOf(p.Id) + " règles"
                        : p.Pos.ToString();
                else if (p.Alive)
                    status = p.Hp + "/" + p.Stats.MaxHp + "   règle " + (p.ActiveRule < 0 ? "-" : (p.ActiveRule + 1).ToString());
                else
                    status = "éliminé";

                string text = "<color=" + HexOf(p.Team) + ">" + p.Team + "</color>  #" + p.Id + " " + p.Stats.Name
                              + (p.IsKing ? " (roi)" : "") + "   " + status;
                if (GUI.Button(new Rect(4f, i * (rowH + 2f), w - 36f, rowH), text, _rowStyle))
                {
                    _selected = i;
                    _showStats = true;
                }
            }
            GUI.EndScrollView();
            cy += listH + 6f;

            if (!_inCombat)
            {
                // En préparation, le script se modifie dans l'éditeur à droite ; ici on rappelle le budget.
                foreach (var team in AllTeams)
                {
                    if (!CanControl(team)) continue;
                    GUI.Label(new Rect(x + 10f, cy + 4f, w - 20f, 20f), BudgetText(team), _labelStyle);
                    cy += 20f;
                }
                return;
            }

            GUI.Label(new Rect(x + 10f, cy + 6f, w - 20f, 22f),
                      "Script de #" + sel.Id + " " + sel.Stats.Name, _titleStyle);
            cy += 34f;

            if (sel.Script == null) return;
            for (int i = 0; i < sel.Script.Rules.Count; i++)
            {
                var rule = sel.Script.Rules[i];
                string line = (i + 1) + ". SI " + Describe(rule.Condition) + " -> " + Describe(rule.Action);
                bool active = sel.Alive && sel.ActiveRule == i;
                string text = active ? "<color=#ffd54a><b>> " + line + "</b></color>" : "   " + line;
                GUI.Label(new Rect(x + 10f, cy, w - 20f, 20f), text, _labelStyle);
                cy += 20f;
            }
        }

        /// <summary>Boutique à trois onglets : pièces (achat, vente, slots), comportements (règles) et diplomatie.</summary>
        void DrawShop()
        {
            float x = 10f, w = 340f;
            float y = _panelBottom + 8f;
            float h = Mathf.Max(280f, Screen.height - y - 60f);

            var area = new Rect(x, y, w, h);
            GUI.Box(area, GUIContent.none);
            _uiRects.Add(area);

            // Bandeau d'or des 4 équipes, toujours visible quel que soit l'onglet.
            const float gap = 4f;
            float bw = (w - 16f - 3f * gap) / 4f;
            var previous = GUI.color;
            for (int i = 0; i < AllTeams.Length; i++)
            {
                var team = AllTeams[i];
                var box = new Rect(x + 8f + i * (bw + gap), y + 6f, bw, 34f);
                var c = ColorOf(team);
                GUI.color = new Color(c.r, c.g, c.b, 0.35f);
                GUI.DrawTexture(box, Texture2D.whiteTexture);
                GUI.color = previous;
                GUI.Label(new Rect(box.x + 6f, box.y + 5f, box.width - 6f, 26f),
                          "<size=16><b><color=" + HexOf(team) + ">" + team + "  " + _match.Gold[(int)team] + "</color></b></size>",
                          _labelStyle);
            }
            GUI.color = previous;
            GUI.Label(new Rect(x + 10f, y + 40f, w - 20f, 16f), "<size=10><color=#a8a8b8>or de chaque équipe</color></size>", _labelStyle);

            _shopTab = GUI.Toolbar(new Rect(x + 8f, y + 58f, w - 16f, 26f), _shopTab,
                                   new[] { "Pièces", "Comportements", "Diplomatie" });

            var content = new Rect(x, y + 90f, w, h - 90f);
            if (_shopTab == 0) DrawPieceShop(content);
            else if (_shopTab == 1) DrawBehaviorShop(content);
            else DrawDiplomacyShop(content);
        }

        /// <summary>Catalogue des comportements : chaque équipe achète les siens (acquis pour tout le match).</summary>
        void DrawBehaviorShop(Rect area)
        {
            var cards = RuleCatalog.Cards;
            const float rowH = 74f;
            var view = new Rect(area.x + 4f, area.y, area.width - 8f, area.height - 6f);
            var content = new Rect(0f, 0f, view.width - 20f, cards.Length * rowH + 6f);

            _shopScroll = GUI.BeginScrollView(view, _shopScroll, content);
            for (int i = 0; i < cards.Length; i++)
            {
                var card = cards[i];
                float y = i * rowH;
                GUI.Box(new Rect(2f, y, content.width - 4f, rowH - 4f), GUIContent.none);
                GUI.Label(new Rect(8f, y + 2f, content.width - 16f, 20f), "<b>" + card.Name + "</b>", _labelStyle);
                GUI.Label(new Rect(8f, y + 20f, content.width - 16f, 20f),
                          "<size=11><color=#a8a8b8>" + card.Description + "</color></size>", _labelStyle);

                const float gap = 4f;
                float bw = (content.width - 16f - 3f * gap) / 4f;
                float bx = 8f;
                foreach (var team in AllTeams)
                {
                    int t = (int)team;
                    bool owned = _match.Libraries[t].Owns(card);
                    GUI.enabled = CanControl(team) && !owned && _match.Gold[t] >= card.Cost;
                    string label = owned ? team + " ok" : team + " " + card.Cost;
                    if (GUI.Button(new Rect(bx, y + 44f, bw, 24f), label)) BuyCard(team, card);
                    bx += bw + gap;
                }
                GUI.enabled = true;
            }
            GUI.EndScrollView();
        }

        /// <summary>Diplomatie : une équipe qui a le Pacte peut choisir les équipes qu'elle n'attaquera jamais.</summary>
        void DrawDiplomacyShop(Rect area)
        {
            const float blockH = 80f;
            var view = new Rect(area.x + 4f, area.y, area.width - 8f, area.height - 6f);
            var content = new Rect(0f, 0f, view.width - 20f, 44f + AllTeams.Length * blockH);

            _shopScroll = GUI.BeginScrollView(view, _shopScroll, content);
            GUI.Label(new Rect(8f, 2f, content.width - 16f, 40f),
                      "Une équipe qui en épargne une autre n'attaque jamais ses pièces. "
                      + "Rien n'oblige l'autre à faire pareil : à toi de lui faire confiance.", _smallWrapStyle);

            for (int i = 0; i < AllTeams.Length; i++)
            {
                var team = AllTeams[i];
                float y = 44f + i * blockH;
                GUI.Box(new Rect(2f, y, content.width - 4f, blockH - 4f), GUIContent.none);
                GUI.Label(new Rect(8f, y + 2f, content.width - 16f, 20f),
                          "<color=" + HexOf(team) + "><b>Équipe " + team + "</b></color>", _labelStyle);

                if (!_match.Libraries[(int)team].HasPact)
                {
                    GUI.Label(new Rect(8f, y + 24f, content.width - 16f, 44f),
                              "Achète la carte « Pacte de non-agression » (onglet Comportements) pour épargner une équipe.",
                              _smallWrapStyle);
                    continue;
                }

                const float gap = 4f;
                float bw = (content.width - 16f - 2f * gap) / 3f;
                float bx = 8f;
                foreach (var other in AllTeams)
                {
                    if (other == team) continue;
                    bool spared = _match.IsSpared(team, other);
                    string label = (spared ? "Épargne " : "Attaque ") + other;
                    GUI.enabled = CanControl(team);
                    if (GUI.Button(new Rect(bx, y + 28f, bw, 30f), label))
                        SendCommand(team, new Command(CommandType.SetSpare, (int)other, spared ? 0 : 1));
                    GUI.enabled = true;
                    bx += bw + gap;
                }
            }
            GUI.EndScrollView();
        }

        /// <summary>Pièces : achat (placé automatiquement dans ton coin), vente et slots de la pièce sélectionnée.</summary>
        void DrawPieceShop(Rect area)
        {
            const float teamH = 62f;
            var view = new Rect(area.x + 4f, area.y, area.width - 8f, area.height - 6f);
            var content = new Rect(0f, 0f, view.width - 20f, AllTeams.Length * teamH + 34f + 34f + 12f);
            float w = content.width;

            _shopScroll = GUI.BeginScrollView(view, _shopScroll, content);
            float cy = 2f;
            foreach (var team in AllTeams)
            {
                int gold = _match.Gold[(int)team];
                GUI.Label(new Rect(10f, cy, w - 20f, 20f),
                          "<color=" + HexOf(team) + ">Équipe " + team + "</color>", _labelStyle);

                const float gap = 4f;
                float bw = (w - 16f - 2f * gap) / 3f;
                float bx = 8f;
                foreach (var item in MatchRules.Shop)
                {
                    Vec2 free;
                    bool hasRoom = MatchRules.TryFindFreeCell(team, _setups, _battle.Config, out free);
                    GUI.enabled = CanControl(team) && gold >= item.Cost && hasRoom;
                    if (GUI.Button(new Rect(bx, cy + 22f, bw, 28f), item.Stats.Name + " (" + item.Cost + ")"))
                        Buy(team, item);
                    GUI.enabled = true;
                    bx += bw + gap;
                }
                cy += teamH;
            }

            var sel = _setups[Mathf.Clamp(_selected, 0, _setups.Count - 1)];
            GUI.enabled = !sel.IsKing && CanControl(sel.Team);
            string sellLabel = sel.IsKing
                ? "Le roi ne peut pas être vendu"
                : "Vendre #" + Mathf.Clamp(_selected, 0, _setups.Count - 1) + " " + sel.Stats.Name
                  + " (+" + (MatchRules.CostOf(sel.Stats) + sel.ExtraSlots * MatchRules.SlotUpgradeCost) + ")";
            if (GUI.Button(new Rect(8f, cy + 2f, w - 16f, 28f), sellLabel)) SellSelected();
            GUI.enabled = true;
            cy += 34f;

            // Slot de règle supplémentaire pour la pièce sélectionnée.
            int slotIndex = Mathf.Clamp(_selected, 0, _setups.Count - 1);
            var slotSetup = _setups[slotIndex];
            bool canSlot = CanControl(slotSetup.Team) && slotSetup.ExtraSlots < MatchRules.MaxExtraSlots
                           && _match.Gold[(int)slotSetup.Team] >= MatchRules.SlotUpgradeCost;
            string slotLabel = slotSetup.ExtraSlots >= MatchRules.MaxExtraSlots
                ? "Slots au maximum (" + MatchRules.MaxSlots(slotSetup) + ")"
                : "+1 slot de règle pour #" + slotIndex + " (" + MatchRules.SlotUpgradeCost + ")  ->  "
                  + (MatchRules.MaxSlots(slotSetup) + 1);
            GUI.enabled = canSlot;
            if (GUI.Button(new Rect(8f, cy + 2f, w - 16f, 28f), slotLabel)) UpgradeSlot();
            GUI.enabled = true;
            GUI.EndScrollView();
        }

        void BuyCard(Team team, RuleCard card)
        {
            SendCommand(team, new Command(CommandType.BuyCard, Array.IndexOf(RuleCatalog.Cards, card)));
        }

        void UpgradeSlot()
        {
            if (_selected < 0 || _selected >= _setups.Count) return;
            var s = _setups[_selected];
            SendCommand(s.Team, new Command(CommandType.UpgradeSlot, s.Uid));
        }

        int SlotsOf(int id)
        {
            return id >= 0 && id < _setups.Count ? MatchRules.MaxSlots(_setups[id]) : 0;
        }

        void Buy(Team team, ShopItem item)
        {
            SendCommand(team, new Command(CommandType.BuyPiece, Array.IndexOf(MatchRules.Shop, item)));
            if (IsHostOrLocal)
            {
                _selected = _setups.Count - 1;   // la pièce achetée est la dernière de la liste
                _showStats = true;
            }
        }

        void SellSelected()
        {
            if (_selected < 0 || _selected >= _setups.Count) return;
            var s = _setups[_selected];
            if (s.IsKing) return;
            SendCommand(s.Team, new Command(CommandType.SellPiece, s.Uid));
            _selected = Mathf.Clamp(_selected - 1, 0, Mathf.Max(0, _setups.Count - 1));
        }

        /// <summary>Clic sur une pièce = la sélectionner ; clic sur une case libre de sa zone = la déplacer là.</summary>
        void HandleBoardClick()
        {
            var e = Event.current;
            if (e.type != EventType.MouseDown || e.button != 0) return;
            foreach (var r in _uiRects)
                if (r.Contains(e.mousePosition)) return;

            Vector3 world = _cam.ScreenToWorldPoint(new Vector3(e.mousePosition.x, Screen.height - e.mousePosition.y, 0f));
            var cfg = _battle.Config;
            int cx = Mathf.RoundToInt(world.x + (cfg.Width - 1) / 2f);
            int cy = Mathf.RoundToInt(world.y + (cfg.Height - 1) / 2f);
            if (cx < 0 || cy < 0 || cx >= cfg.Width || cy >= cfg.Height) return;
            var cell = new Vec2(cx, cy);

            // On compare avec les positions actuelles des pièces vivantes (elles bougent pendant le combat).
            foreach (var piece in _battle.Pieces)
            {
                if (piece.Alive && piece.Pos == cell)
                {
                    _selected = piece.Id;
                    _showStats = true;
                    e.Use();
                    return;
                }
            }

            // Clic dans le vide : en combat, on referme simplement la fiche.
            if (_inCombat)
            {
                _showStats = false;
                e.Use();
                return;
            }

            if (_selected < 0 || _selected >= _setups.Count) return;
            var s = _setups[_selected];
            if (!CanControl(s.Team) || !MatchRules.InZone(s.Team, cell, cfg))
            {
                _showStats = false;
                e.Use();
                return;
            }

            SendCommand(s.Team, new Command(CommandType.MovePiece, s.Uid, cell.X, cell.Y));
            e.Use();
        }

        /// <summary>Fiche de stats flottante à côté de la pièce sélectionnée.</summary>
        void DrawStatsCard()
        {
            if (!_showStats || _selected < 0 || _selected >= _views.Count) return;

            var v = _views[_selected];
            var p = v.Piece;
            var st = p.Stats;

            float w = 210f, h = 164f;
            float px = PixelsPerUnit();
            Vector3 sp = _cam.WorldToScreenPoint(v.Root.position);
            float cx = sp.x;
            float cy = Screen.height - sp.y;

            // À droite de la pièce ; à gauche si on déborde sur l'éditeur (préparation) ou l'écran.
            float rightLimit = _inCombat ? Screen.width - 10f : Screen.width - 420f;
            float x = cx + px * 0.58f;
            if (x + w > rightLimit) x = cx - px * 0.58f - w;
            x = Mathf.Max(10f, x);
            float y = Mathf.Clamp(cy - h / 2f, 44f, Mathf.Max(44f, Screen.height - h - 60f));

            var area = new Rect(x, y, w, h);
            GUI.Box(area, GUIContent.none);
            _uiRects.Add(area);

            string color = HexOf(p.Team);
            GUI.Label(new Rect(x + 10f, y + 6f, w - 44f, 22f),
                      "<color=" + color + ">" + st.Name + "</color>" + (p.IsKing ? " (roi)" : "") + "  #" + p.Id,
                      _titleStyle);
            if (GUI.Button(new Rect(x + w - 28f, y + 6f, 20f, 20f), "x")) _showStats = false;

            float ticksPerSecond = 1f / tickSeconds;
            float attackSeconds = Mathf.Max(1, st.AttackCooldown) / ticksPerSecond;
            float moveSeconds = Mathf.Max(1, st.MoveCooldown) / ticksPerSecond;
            float dps = st.Damage / attackSeconds;

            string[] lines =
            {
                "PV : <b>" + p.Hp + " / " + st.MaxHp + "</b>" + (p.Alive ? "" : "  (éliminé)"),
                "Dégâts : <b>" + st.Damage + "</b> par coup",
                "Portée : <b>" + st.Range + "</b> case" + (st.Range > 1 ? "s" : ""),
                "Cadence : <b>1 coup / " + attackSeconds.ToString("0.0") + " s</b>",
                "Vitesse : <b>1 case / " + moveSeconds.ToString("0.0") + " s</b>",
                "DPS : <b>" + dps.ToString("0.0") + "</b>    Poids : <b>" + st.Weight + "</b>"
            };

            float ly = y + 34f;
            foreach (var line in lines)
            {
                GUI.Label(new Rect(x + 10f, ly, w - 20f, 20f), line, _labelStyle);
                ly += 20f;
            }
        }

        void DrawControls()
        {
            float h = 34f;

            if (!_inCombat)
            {
                // Le combat ne démarre que si les deux équipes respectent leur budget de règles.
                float bw = 220f, bh = 40f;
                bool ok = true;
                foreach (var team in AllTeams)
                    if (TeamRuleCount(team) > RuleBudget) ok = false;
                var buttonRect = new Rect((Screen.width - bw) / 2f, Screen.height - bh - 10f, bw, bh);
                _uiRects.Add(buttonRect);

                if (!ok)
                {
                    GUI.Label(new Rect((Screen.width - 520f) / 2f, buttonRect.y - 26f, 520f, 22f),
                              "<color=#ff5555>Budget de règles dépassé : retire des règles ou vends une pièce.</color>",
                              _hudStyle);
                }

                if (!Networked)
                {
                    // Qui joue quoi : une case cochée = l'ordinateur joue cette équipe (il se prépare à l'activation).
                    var botBox = new Rect(buttonRect.xMax + 12f, buttonRect.y, 4f * 66f, bh);
                    _uiRects.Add(botBox);
                    GUI.Box(botBox, GUIContent.none);
                    for (int i = 0; i < AllTeams.Length; i++)
                    {
                        var team = AllTeams[i];
                        var tr = new Rect(botBox.x + 4f + i * 66f, botBox.y + 2f, 64f, bh - 4f);
                        bool now = GUI.Toggle(tr, _model.IsBot[i], "<color=" + HexOf(team) + ">" + team + " bot</color>", _toggleStyle);
                        if (now != _model.IsBot[i])
                        {
                            if (now) _model.MakeBot(team);
                            else _model.IsBot[i] = false;
                            _restartRequested = true;
                        }
                    }

                    GUI.enabled = ok;
                    if (GUI.Button(buttonRect, "Lancer le combat")) StartCombatNow();
                    GUI.enabled = true;
                }
                else
                {
                    // En réseau : chacun valide quand il est prêt ; le combat part quand tous les humains le sont.
                    var me = (Team)_localTeam;
                    bool iAmReady = _model.Ready[_localTeam];
                    GUI.Label(new Rect(buttonRect.xMax + 14f, buttonRect.y + 8f, 300f, 24f),
                              "Prêts : " + _model.ReadyCount() + " / " + _model.HumanCount() + " joueurs", _labelStyle);

                    GUI.enabled = ok || iAmReady;
                    if (GUI.Button(buttonRect, iAmReady ? "Prêt ! (annuler)" : "Je suis prêt"))
                        SendCommand(me, new Command(CommandType.SetReady, iAmReady ? 0 : 1));
                    GUI.enabled = true;
                }
                return;
            }

            // Combat terminé : revoir, puis manche suivante (ou nouveau match).
            if (_battle.Result != BattleResult.InProgress)
            {
                float bw = 200f, bh = 40f;
                float bx0 = (Screen.width - (2 * bw + 10f)) / 2f;
                float by0 = Screen.height - bh - 10f;
                _uiRects.Add(new Rect(bx0, by0, 2 * bw + 10f, bh));

                if (GUI.Button(new Rect(bx0, by0, bw, bh), "Revoir le combat"))
                {
                    _isReplay = true;            // déjà compté dans le score
                    _startAfterRestart = true;
                    _restartRequested = true;
                }

                string next = _match.IsOver ? "Nouveau match" : "Manche suivante";
                if (Networked)
                {
                    next = _waitingNext
                        ? "En attente (" + _model.ReadyCount() + " / " + _model.HumanCount() + ")"
                        : next;
                }

                GUI.enabled = !(Networked && _waitingNext);
                if (GUI.Button(new Rect(bx0 + bw + 10f, by0, bw, bh), next))
                {
                    if (!Networked) StartNextRoundNow();
                    else
                    {
                        _waitingNext = true;
                        SendCommand((Team)_localTeam, new Command(CommandType.SetReady, 1));
                    }
                }
                GUI.enabled = true;
                return;
            }

            float totalW = 100f + 80f + 4 * 50f + 5 * 6f;
            float bx = (Screen.width - totalW) / 2f;
            float by = Screen.height - h - 10f;
            _uiRects.Add(new Rect(bx, by, totalW, h));

            if (GUI.Button(new Rect(bx, by, 100f, h), _paused ? "Lecture" : "Pause")) _paused = !_paused;
            bx += 106f;

            GUI.enabled = _paused && _battle.Result == BattleResult.InProgress;
            if (GUI.Button(new Rect(bx, by, 80f, h), "+1 tick")) StepOnce();
            GUI.enabled = true;
            bx += 86f;

            float[] speeds = { 0.5f, 1f, 2f, 4f };
            string[] labels = { "x0.5", "x1", "x2", "x4" };
            for (int i = 0; i < speeds.Length; i++)
            {
                string label = Mathf.Approximately(speed, speeds[i]) ? "[" + labels[i] + "]" : labels[i];
                if (GUI.Button(new Rect(bx, by, 50f, h), label)) speed = speeds[i];
                bx += 56f;
            }
        }

        void DrawEditor()
        {
            var sel = _views[Mathf.Clamp(_selected, 0, _views.Count - 1)].Piece;
            float w = 400f;
            var area = new Rect(Screen.width - w - 10f, 10f, w, Mathf.Max(200f, Screen.height - 70f));
            _uiRects.Add(area);

            if (!CanControl(sel.Team))
            {
                GUI.Box(area, GUIContent.none);
                GUI.Label(new Rect(area.x + 12f, area.y + 10f, area.width - 24f, 60f),
                          "<b>Équipe " + sel.Team + "</b>\nSon script reste secret jusqu'au début du combat.", _smallWrapStyle);
                return;
            }

            int budgetLeft = RuleBudget - TeamRuleCount(sel.Team);
            int slotsLeft = SlotsOf(sel.Id) - sel.Script.Rules.Count;
            int before = ScriptHash(sel.Script);

            ScriptEditorGui.Draw(area, sel.Script, budgetLeft, slotsLeft, _match.Libraries[(int)sel.Team],
                                 ref _editorScroll,
                                 "Script de #" + sel.Id + " " + sel.Stats.Name + " (équipe " + sel.Team + ")");

            // Le script a été modifié dans l'éditeur : on le transmet à l'hôte pour validation.
            if (ScriptHash(sel.Script) != before && sel.Id < _setups.Count)
            {
                var command = new Command(CommandType.SetScript, _setups[sel.Id].Uid);
                command.Rules.AddRange(sel.Script.Rules);
                SendCommand(sel.Team, command);
            }
        }

        static int ScriptHash(PieceScript script)
        {
            unchecked
            {
                int h = 17;
                foreach (var r in script.Rules)
                {
                    h = h * 31 + (int)r.Condition.Type;
                    h = h * 31 + r.Condition.Param;
                    h = h * 31 + (r.Condition.Not ? 1 : 0);
                    h = h * 31 + (int)r.Action;
                }
                return h * 31 + script.Rules.Count;
            }
        }

        int TeamRuleCount(Team team)
        {
            return _model.TeamRuleCount(team);
        }

        string BudgetText(Team team)
        {
            int used = TeamRuleCount(team);
            string color = used > RuleBudget ? "#ff5555" : HexOf(team);
            return "Règles équipe " + team + " : <color=" + color + ">" + used + " / " + RuleBudget + "</color>";
        }

        void DrawResult()
        {
            if (!_inCombat || _battle.Result == BattleResult.InProgress) return;

            var ranked = new List<Team>();
            foreach (var team in AllTeams)
                if (_battle.Participates(team)) ranked.Add(team);
            ranked.Sort((a, b) =>
            {
                int byRank = _battle.RankOf(a).CompareTo(_battle.RankOf(b));
                return byRank != 0 ? byRank : ((int)a).CompareTo((int)b);
            });

            bool matchOver = _match.IsOver && _resultApplied;
            float lineH = 24f;
            float boxH = 44f + ranked.Count * lineH + (matchOver ? 52f : 6f);
            var r = new Rect(Screen.width - 340f, 10f, 330f, boxH);
            _uiRects.Add(r);
            GUI.Box(r, GUIContent.none);
            GUI.Label(new Rect(r.x, r.y + 4f, r.width, 34f), "<size=20>Manche terminée</size>", _bannerStyle);

            float y = r.y + 42f;
            foreach (var team in ranked)
            {
                int kills = _battle.KingsKilledBy(team);
                string detail = _battle.PlacementPointsOf(team) + " classement";
                if (kills > 0) detail += " + " + kills * _battle.Config.KingKillBonus + " prime";
                string status = _battle.IsEliminated(team) ? "" : "  (roi en vie)";
                GUI.Label(new Rect(r.x + 12f, y, r.width - 24f, lineH),
                          "<color=" + HexOf(team) + "><b>" + _battle.RankOf(team) + ".  Équipe " + team + "</b></color>   +"
                          + _battle.RoundPoints(team) + "   <size=11>(" + detail + ")" + status + "</size>", _labelStyle);
                y += lineH;
            }

            if (matchOver)
            {
                var winner = _match.Winner.Value;
                GUI.Label(new Rect(r.x, y + 8f, r.width, 40f),
                          "<size=16><color=" + HexOf(winner) + "><b>Match remporté par l'équipe " + winner + "</b></color></size>",
                          _hudStyle);
            }
        }

        // ------------------------------------------------------------------ texte des règles

        static string Describe(Condition c)
        {
            string s;
            switch (c.Type)
            {
                case ConditionType.Always:          s = "toujours"; break;
                case ConditionType.EnemyInRange:    s = "ennemi à portée"; break;
                case ConditionType.HpBelowPercent:  s = "PV sous " + c.Param + "%"; break;
                case ConditionType.AllyWithin:      s = "allié à " + c.Param + " cases ou moins"; break;
                case ConditionType.EnemyKingWithin: s = "roi ennemi à " + c.Param + " cases ou moins"; break;
                case ConditionType.EnemiesNearAtLeast: s = "au moins " + c.Param + " ennemis proches"; break;
                case ConditionType.KingThreatened:  s = "mon roi est menacé"; break;
                case ConditionType.TimeAfter:       s = "après " + c.Param + " s de combat"; break;
                default:                            s = c.Type.ToString(); break;
            }
            return c.Not ? "PAS " + s : s;
        }

        static string Describe(ActionType a)
        {
            switch (a)
            {
                case ActionType.AttackNearest:      return "attaquer le plus proche";
                case ActionType.AttackWeakest:      return "attaquer le plus faible";
                case ActionType.MoveToNearestEnemy: return "avancer vers l'ennemi le plus proche";
                case ActionType.MoveToEnemyKing:    return "avancer vers le roi ennemi";
                case ActionType.Flee:               return "fuir";
                case ActionType.Hold:               return "ne rien faire";
                case ActionType.AttackStrongest:    return "attaquer le plus dangereux";
                case ActionType.GuardKing:          return "protéger mon roi";
                case ActionType.MoveToNearestAlly:  return "se regrouper avec un allié";
                case ActionType.AttackLeader:       return "attaquer l'équipe en tête";
                case ActionType.MoveToLeaderKing:   return "avancer vers le roi du leader";
                case ActionType.AttackAggressor:    return "riposter à qui a frappé mon roi";
                case ActionType.MoveToAggressor:    return "poursuivre qui a frappé mon roi";
                default:                            return a.ToString();
            }
        }
    }
}
