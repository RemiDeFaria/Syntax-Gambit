using System;
using System.Collections.Generic;
using System.IO;

namespace AutoDuel
{
    /// <summary>Types de messages échangés entre l'hôte et les clients.</summary>
    public static class Msg
    {
        public const byte Hello = 1;        // client -> hôte : nom du joueur
        public const byte Command = 2;      // client -> hôte : une commande (achat, script...)
        public const byte Welcome = 3;      // hôte -> client : équipe attribuée
        public const byte Lobby = 4;        // hôte -> client : état des 4 places
        public const byte Snapshot = 5;     // hôte -> client : état de la préparation (filtré)
        public const byte StartCombat = 6;  // hôte -> client : état complet, le combat commence
        public const byte Reject = 7;       // hôte -> client : refus de connexion
        public const byte ReadyInfo = 8;    // hôte -> client : qui est prêt / qui est un bot
        public const byte Error = 9;        // hôte -> client : commande refusée
    }

    /// <summary>Sérialisation binaire compacte des commandes et de l'état de la partie.</summary>
    public static class Wire
    {
        const int MaxRules = 64;
        const int MaxPieces = 200;

        // ------------------------------------------------------------------ commandes

        public static byte[] Encode(Command c)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)c.Type);
                w.Write(c.A);
                w.Write(c.B);
                w.Write(c.C);
                WriteRules(w, c.Rules);
                w.Flush();
                return ms.ToArray();
            }
        }

        public static Command DecodeCommand(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                var c = new Command();
                c.Type = (CommandType)r.ReadByte();
                c.A = r.ReadInt32();
                c.B = r.ReadInt32();
                c.C = r.ReadInt32();
                c.Rules = ReadRules(r);
                return c;
            }
        }

        static void WriteRules(BinaryWriter w, List<Rule> rules)
        {
            w.Write(rules.Count);
            foreach (var rule in rules)
            {
                w.Write((byte)rule.Condition.Type);
                w.Write(rule.Condition.Param);
                w.Write(rule.Condition.Not);
                w.Write((byte)rule.Action);
            }
        }

        static List<Rule> ReadRules(BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxRules) throw new InvalidDataException("Trop de règles : " + count);
            var list = new List<Rule>(count);
            for (int i = 0; i < count; i++)
            {
                var type = (ConditionType)r.ReadByte();
                int param = r.ReadInt32();
                bool not = r.ReadBoolean();
                var action = (ActionType)r.ReadByte();
                if (!Enum.IsDefined(typeof(ConditionType), type) || !Enum.IsDefined(typeof(ActionType), action))
                    throw new InvalidDataException("Règle inconnue.");
                list.Add(new Rule(type, param, action, not));
            }
            return list;
        }

        // ------------------------------------------------------------------ état de la partie

        /// <summary>
        /// État complet de la partie. « viewer » = équipe qui reçoit l'état : les scripts et les pactes des
        /// autres équipes sont alors masqués. -1 = tout est visible (début du combat, jeu local).
        /// </summary>
        public static byte[] EncodeSnapshot(GameModel m, int viewer)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)m.Phase);

                var match = m.Match;
                w.Write(match.TargetScore);
                w.Write(match.BaseRuleBudget);
                w.Write(match.Round);
                for (int t = 0; t < TeamExt.Count; t++)
                {
                    w.Write(match.Score[t]);
                    w.Write(match.Gold[t]);
                    w.Write(match.LastGain[t]);
                    w.Write(m.IsBot[t]);
                    w.Write(m.Ready[t]);
                    w.Write(m.Names[t] ?? "");

                    // Cartes possédées (indices dans le catalogue).
                    var owned = new List<int>();
                    for (int i = 0; i < RuleCatalog.Cards.Length; i++)
                        if (match.Libraries[t].Owns(RuleCatalog.Cards[i])) owned.Add(i);
                    w.Write(owned.Count);
                    foreach (int i in owned) w.Write(i);
                }

                for (int from = 0; from < TeamExt.Count; from++)
                    for (int to = 0; to < TeamExt.Count; to++)
                    {
                        bool visible = viewer < 0 || from == viewer;
                        w.Write(visible && match.Spare[from * TeamExt.Count + to]);
                    }

                w.Write(m.NextUid);
                w.Write(m.Setups.Count);
                foreach (var s in m.Setups)
                {
                    w.Write(s.Uid);
                    w.Write((byte)s.Team);
                    int statsIndex = Array.IndexOf(PieceLibrary.All, s.Stats);
                    if (statsIndex < 0) throw new InvalidOperationException("Type de pièce inconnu : " + s.Stats.Name);
                    w.Write((byte)statsIndex);
                    w.Write(s.Pos.X);
                    w.Write(s.Pos.Y);
                    w.Write(s.IsKing);
                    w.Write(s.ExtraSlots);

                    bool scriptVisible = viewer < 0 || (int)s.Team == viewer;
                    var rules = scriptVisible && s.Script != null ? s.Script.Rules : new List<Rule>();
                    WriteRules(w, rules);
                }

                w.Flush();
                return ms.ToArray();
            }
        }

        /// <summary>Remplace l'état du modèle par celui reçu.</summary>
        public static void DecodeSnapshot(byte[] data, GameModel m)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                var phase = (GamePhase)r.ReadByte();

                int target = r.ReadInt32();
                int baseBudget = r.ReadInt32();
                int round = r.ReadInt32();
                var match = new MatchState(target, 0, baseBudget);
                match.SetRound(round);

                for (int t = 0; t < TeamExt.Count; t++)
                {
                    match.Score[t] = r.ReadInt32();
                    match.Gold[t] = r.ReadInt32();
                    match.LastGain[t] = r.ReadInt32();
                    m.IsBot[t] = r.ReadBoolean();
                    m.Ready[t] = r.ReadBoolean();
                    m.Names[t] = r.ReadString();

                    int ownedCount = r.ReadInt32();
                    if (ownedCount < 0 || ownedCount > RuleCatalog.Cards.Length) throw new InvalidDataException("Cartes invalides.");
                    var lib = new RuleLibrary();
                    for (int i = 0; i < ownedCount; i++)
                    {
                        int index = r.ReadInt32();
                        if (index < 0 || index >= RuleCatalog.Cards.Length) throw new InvalidDataException("Carte inconnue.");
                        lib.Unlock(RuleCatalog.Cards[index]);
                    }
                    match.Libraries[t] = lib;
                }

                for (int i = 0; i < match.Spare.Length; i++) match.Spare[i] = r.ReadBoolean();

                m.NextUid = r.ReadInt32();
                int pieceCount = r.ReadInt32();
                if (pieceCount < 0 || pieceCount > MaxPieces) throw new InvalidDataException("Trop de pièces.");

                var setups = new List<PieceSetup>(pieceCount);
                for (int i = 0; i < pieceCount; i++)
                {
                    var s = new PieceSetup();
                    s.Uid = r.ReadInt32();
                    int team = r.ReadByte();
                    int statsIndex = r.ReadByte();
                    if (team >= TeamExt.Count || statsIndex >= PieceLibrary.All.Length) throw new InvalidDataException("Pièce invalide.");
                    s.Team = (Team)team;
                    s.Stats = PieceLibrary.All[statsIndex];
                    s.Pos = new Vec2(r.ReadInt32(), r.ReadInt32());
                    s.IsKing = r.ReadBoolean();
                    s.ExtraSlots = r.ReadInt32();
                    s.Script = new PieceScript();
                    s.Script.Rules.AddRange(ReadRules(r));
                    setups.Add(s);
                }

                m.Match = match;
                m.Setups = setups;
                m.Phase = phase;
            }
        }

        // ------------------------------------------------------------------ lobby et divers

        public static byte[] EncodeLobby(string[] names, byte[] kinds)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                for (int i = 0; i < TeamExt.Count; i++)
                {
                    w.Write(kinds[i]);          // 0 = place ouverte, 1 = joueur connecté, 2 = bot
                    w.Write(names[i] ?? "");
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static void DecodeLobby(byte[] data, string[] names, byte[] kinds)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                for (int i = 0; i < TeamExt.Count; i++)
                {
                    kinds[i] = r.ReadByte();
                    names[i] = r.ReadString();
                }
            }
        }

        public static byte[] EncodeString(string text)
        {
            return System.Text.Encoding.UTF8.GetBytes(text ?? "");
        }

        public static string DecodeString(byte[] data)
        {
            return System.Text.Encoding.UTF8.GetString(data);
        }

        public static byte[] EncodeReady(GameModel m)
        {
            var data = new byte[TeamExt.Count * 2];
            for (int t = 0; t < TeamExt.Count; t++)
            {
                data[t * 2] = (byte)(m.IsBot[t] ? 1 : 0);
                data[t * 2 + 1] = (byte)(m.Ready[t] ? 1 : 0);
            }
            return data;
        }

        public static void DecodeReady(byte[] data, GameModel m)
        {
            if (data.Length < TeamExt.Count * 2) return;
            for (int t = 0; t < TeamExt.Count; t++)
            {
                m.IsBot[t] = data[t * 2] != 0;
                m.Ready[t] = data[t * 2 + 1] != 0;
            }
        }
    }
}
