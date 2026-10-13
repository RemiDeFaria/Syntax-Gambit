using System;
using System.Collections.Generic;

namespace AutoDuel
{
    public enum CommandType : byte
    {
        BuyPiece = 1,      // A = indice dans MatchRules.Shop
        SellPiece = 2,     // A = Uid de la pièce
        UpgradeSlot = 3,   // A = Uid de la pièce
        BuyCard = 4,       // A = indice dans RuleCatalog.Cards
        SetScript = 5,     // A = Uid de la pièce, Rules = nouveau script
        MovePiece = 6,     // A = Uid de la pièce, B/C = case visée
        SetSpare = 7,      // A = équipe visée, B = 1 pour épargner / 0 pour ne plus épargner
        SetReady = 8       // A = 1 prêt / 0 pas prêt (en préparation : lancer le combat ; après le combat : manche suivante)
    }

    /// <summary>Une action d'un joueur sur sa propre équipe. Le serveur (l'hôte) la valide avant de l'appliquer.</summary>
    public class Command
    {
        public CommandType Type;
        public int A, B, C;
        public List<Rule> Rules = new List<Rule>();

        public Command() { }

        public Command(CommandType type, int a = 0, int b = 0, int c = 0)
        {
            Type = type; A = a; B = b; C = c;
        }
    }

    public enum GamePhase : byte { Lobby = 0, Prepare = 1, Combat = 2 }

    /// <summary>
    /// État de partie « autoritaire » : le match, les armées, les bots et les règles de préparation.
    /// Pur C# (aucune dépendance à Unity). L'hôte (ou le jeu local) possède le vrai modèle ;
    /// les clients en reçoivent des copies filtrées (les scripts et pactes des autres restent secrets).
    /// </summary>
    public class GameModel
    {
        public const int MaxRulesPerScript = 24;

        public MatchState Match;
        public List<PieceSetup> Setups = new List<PieceSetup>();
        public GamePhase Phase = GamePhase.Lobby;
        public readonly bool[] IsBot = new bool[TeamExt.Count];
        public readonly bool[] Ready = new bool[TeamExt.Count];
        public readonly string[] Names = { "Joueur A", "Joueur B", "Joueur C", "Joueur D" };
        public readonly BattleConfig Dimensions = new BattleConfig();   // taille du plateau et zones de placement
        public int NextUid = 1;

        readonly int _winScore, _startingGold, _startingBudget;
        readonly Random _random = new Random();

        public GameModel(int winScore, int startingGold, int startingRuleBudget)
        {
            _winScore = winScore;
            _startingGold = startingGold;
            _startingBudget = startingRuleBudget;
            Match = new MatchState(winScore, startingGold, startingRuleBudget);
        }

        // ------------------------------------------------------------------ déroulement

        /// <summary>Nouveau match : rois seuls dans leur coin, puis les bots se préparent.</summary>
        public void NewMatch()
        {
            Match = new MatchState(_winScore, _startingGold, _startingBudget);
            Setups = MatchRules.InitialSetups(Dimensions);
            NextUid = 1;
            AssignUids();
            ClearReady();
            Phase = GamePhase.Prepare;
            RunBots();
        }

        /// <summary>Après un combat : manche suivante, ou nouveau match si quelqu'un a gagné.</summary>
        public void NextRound()
        {
            if (Match.IsOver)
            {
                NewMatch();
                return;
            }
            Match.StartNextRound();
            ClearReady();
            Phase = GamePhase.Prepare;
            RunBots();
        }

        public void ClearReady()
        {
            for (int i = 0; i < Ready.Length; i++) Ready[i] = false;
        }

        public bool AllHumansReady()
        {
            for (int t = 0; t < TeamExt.Count; t++)
                if (!IsBot[t] && !Ready[t]) return false;
            return true;
        }

        public int HumanCount()
        {
            int n = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if (!IsBot[t]) n++;
            return n;
        }

        public int ReadyCount()
        {
            int n = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if (!IsBot[t] && Ready[t]) n++;
            return n;
        }

        // ------------------------------------------------------------------ bots

        public void RunBots()
        {
            for (int t = 0; t < TeamExt.Count; t++)
                if (IsBot[t]) Bot.Prepare(Match, Setups, Dimensions, (Team)t, _random);
            AssignUids();
        }

        /// <summary>Un joueur part (ou on active un bot) : l'équipe est reprise par l'ordinateur.</summary>
        public void MakeBot(Team team)
        {
            int t = (int)team;
            IsBot[t] = true;
            Ready[t] = false;
            if (Phase == GamePhase.Prepare)
            {
                Bot.Prepare(Match, Setups, Dimensions, team, _random);
                AssignUids();
            }
        }

        public void AssignUids()
        {
            foreach (var s in Setups)
                if (s.Uid == 0) s.Uid = NextUid++;
        }

        // ------------------------------------------------------------------ requêtes

        public PieceSetup FindSetup(int uid)
        {
            foreach (var s in Setups)
                if (s.Uid == uid) return s;
            return null;
        }

        public int TeamRuleCount(Team team)
        {
            int total = 0;
            foreach (var s in Setups)
                if (s.Team == team && s.Script != null) total += s.Script.Rules.Count;
            return total;
        }

        // ------------------------------------------------------------------ commandes

        /// <summary>
        /// Applique la commande d'un joueur à SON équipe, après validation (or, budget, cartes possédées...).
        /// Retourne false avec un message si elle est refusée.
        /// </summary>
        public bool Apply(Team team, Command c, out string error)
        {
            error = null;
            int t = (int)team;

            if (Phase == GamePhase.Lobby) { error = "La partie n'a pas commencé."; return false; }

            if (c.Type == CommandType.SetReady)
            {
                if (c.A != 0 && Phase == GamePhase.Prepare && TeamRuleCount(team) > Match.RuleBudget)
                {
                    error = "Budget de règles dépassé.";
                    return false;
                }
                Ready[t] = c.A != 0;
                return true;
            }

            if (Phase != GamePhase.Prepare) { error = "Pas en phase de préparation."; return false; }

            bool ok;
            switch (c.Type)
            {
                case CommandType.BuyPiece:    ok = BuyPiece(team, c.A, out error); break;
                case CommandType.SellPiece:   ok = SellPiece(team, c.A, out error); break;
                case CommandType.UpgradeSlot: ok = UpgradeSlot(team, c.A, out error); break;
                case CommandType.BuyCard:     ok = BuyCard(team, c.A, out error); break;
                case CommandType.SetScript:   ok = SetScript(team, c, out error); break;
                case CommandType.MovePiece:   ok = MovePiece(team, c, out error); break;
                case CommandType.SetSpare:    ok = SetSpare(team, c, out error); break;
                default: error = "Commande inconnue."; return false;
            }

            // Modifier son équipe annule le « prêt » : on ne peut pas tout changer après avoir validé.
            if (ok) Ready[t] = false;
            return ok;
        }

        bool BuyPiece(Team team, int shopIndex, out string error)
        {
            error = null;
            int t = (int)team;
            if (shopIndex < 0 || shopIndex >= MatchRules.Shop.Length) { error = "Pièce inconnue."; return false; }
            var item = MatchRules.Shop[shopIndex];
            if (Match.Gold[t] < item.Cost) { error = "Pas assez d'or."; return false; }

            Vec2 cell;
            if (!MatchRules.TryFindFreeCell(team, Setups, Dimensions, out cell)) { error = "Plus de place dans ton coin."; return false; }

            Match.Gold[t] -= item.Cost;
            Setups.Add(new PieceSetup { Uid = NextUid++, Team = team, Stats = item.Stats, Pos = cell, Script = item.NewScript() });
            return true;
        }

        bool SellPiece(Team team, int uid, out string error)
        {
            error = null;
            var s = FindSetup(uid);
            if (s == null || s.Team != team || s.IsKing) { error = "Pièce invalide."; return false; }
            Match.Gold[(int)team] += MatchRules.CostOf(s.Stats) + s.ExtraSlots * MatchRules.SlotUpgradeCost;
            Setups.Remove(s);
            return true;
        }

        bool UpgradeSlot(Team team, int uid, out string error)
        {
            error = null;
            int t = (int)team;
            var s = FindSetup(uid);
            if (s == null || s.Team != team) { error = "Pièce invalide."; return false; }
            if (s.ExtraSlots >= MatchRules.MaxExtraSlots) { error = "Slots au maximum."; return false; }
            if (Match.Gold[t] < MatchRules.SlotUpgradeCost) { error = "Pas assez d'or."; return false; }
            Match.Gold[t] -= MatchRules.SlotUpgradeCost;
            s.ExtraSlots++;
            return true;
        }

        bool BuyCard(Team team, int cardIndex, out string error)
        {
            error = null;
            int t = (int)team;
            var cards = RuleCatalog.Cards;
            if (cardIndex < 0 || cardIndex >= cards.Length) { error = "Carte inconnue."; return false; }
            var card = cards[cardIndex];
            if (Match.Libraries[t].Owns(card)) { error = "Carte déjà possédée."; return false; }
            if (Match.Gold[t] < card.Cost) { error = "Pas assez d'or."; return false; }
            Match.Gold[t] -= card.Cost;
            Match.Libraries[t].Unlock(card);
            return true;
        }

        bool SetScript(Team team, Command c, out string error)
        {
            error = null;
            var s = FindSetup(c.A);
            if (s == null || s.Team != team) { error = "Pièce invalide."; return false; }
            if (c.Rules.Count > MatchRules.MaxSlots(s) || c.Rules.Count > MaxRulesPerScript)
            {
                error = "Trop de règles pour cette pièce.";
                return false;
            }

            // Seuls les comportements débloqués par l'équipe sont autorisés.
            var lib = Match.Libraries[(int)team];
            var clean = new List<Rule>();
            foreach (var r in c.Rules)
            {
                if (!lib.Has(r.Condition.Type) || !lib.Has(r.Action) || (r.Condition.Not && !lib.HasNot))
                {
                    error = "Comportement non débloqué.";
                    return false;
                }
                var fixedRule = r;
                fixedRule.Condition.Param = Math.Max(0, Math.Min(100, r.Condition.Param));
                clean.Add(fixedRule);
            }

            if (s.Script == null) s.Script = new PieceScript();
            s.Script.Rules.Clear();
            s.Script.Rules.AddRange(clean);
            return true;
        }

        bool MovePiece(Team team, Command c, out string error)
        {
            error = null;
            var s = FindSetup(c.A);
            if (s == null || s.Team != team) { error = "Pièce invalide."; return false; }
            var cell = new Vec2(c.B, c.C);
            if (!MatchRules.InZone(team, cell, Dimensions)) { error = "Hors de ton coin."; return false; }
            if (MatchRules.IsOccupied(Setups, cell)) { error = "Case occupée."; return false; }
            s.Pos = cell;
            return true;
        }

        bool SetSpare(Team team, Command c, out string error)
        {
            error = null;
            if (c.A < 0 || c.A >= TeamExt.Count || c.A == (int)team) { error = "Équipe invalide."; return false; }
            if (c.B != 0 && !Match.Libraries[(int)team].HasPact) { error = "Il faut la carte Pacte."; return false; }
            Match.SetSpared(team, (Team)c.A, c.B != 0);
            return true;
        }
    }
}
