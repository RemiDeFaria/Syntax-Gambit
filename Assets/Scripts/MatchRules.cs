using System;
using System.Collections.Generic;

namespace AutoDuel
{
    /// <summary>Une pièce achetable en boutique.</summary>
    public class ShopItem
    {
        public PieceStats Stats;
        public int Cost;
        public Func<PieceScript> NewScript; // script de départ (une nouvelle instance à chaque achat)
    }

    /// <summary>
    /// Règles « autour » du combat : boutique, zones de placement, armées de départ.
    /// Rien ici ne dépend d'Unity.
    /// </summary>
    public static class MatchRules
    {
        public const int SlotUpgradeCost = 3;   // prix d'un slot de règle supplémentaire
        public const int MaxExtraSlots = 2;     // nombre maximum de slots achetables par pièce

        public static readonly ShopItem[] Shop =
        {
            new ShopItem { Stats = PieceLibrary.Tank,   Cost = 4, NewScript = Capturer },
            new ShopItem { Stats = PieceLibrary.Knight, Cost = 3, NewScript = Raider },
            new ShopItem { Stats = PieceLibrary.Archer, Cost = 3, NewScript = Support },
        };

        public static int CostOf(PieceStats stats)
        {
            foreach (var item in Shop)
                if (item.Stats == stats) return item.Cost;
            return 0;
        }

        /// <summary>Nombre de règles qu'une pièce peut porter (slots du type + slots achetés).</summary>
        public static int MaxSlots(PieceSetup setup)
        {
            return setup.Stats.Slots + setup.ExtraSlots;
        }

        // ------------------------------------------------------------------ scripts de départ
        // Ils n'utilisent que les comportements de base (gratuits) : tout le reste s'achète.

        /// <summary>Tank : se bat quand un ennemi est à portée, sinon avance.</summary>
        public static PieceScript Capturer()
        {
            return new PieceScript()
                .Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackNearest))
                .Add(new Rule(ConditionType.Always, 0, ActionType.MoveToNearestEnemy));
        }

        /// <summary>Cavalier : frappe ce qui est à portée, sinon fonce sur l'ennemi le plus proche.</summary>
        public static PieceScript Raider()
        {
            return new PieceScript()
                .Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackNearest))
                .Add(new Rule(ConditionType.Always, 0, ActionType.MoveToNearestEnemy));
        }

        /// <summary>Archer : tire dès que possible, sinon ne bouge pas.</summary>
        public static PieceScript Support()
        {
            return new PieceScript()
                .Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackNearest))
                .Add(new Rule(ConditionType.Always, 0, ActionType.Hold));
        }

        public static PieceScript KingScript()
        {
            return new PieceScript()
                .Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackNearest))
                .Add(new Rule(ConditionType.Always, 0, ActionType.Hold));
        }

        // ------------------------------------------------------------------ armées et placement

        /// <summary>Chaque équipe commence avec son roi seul dans son coin : le reste s'achète avec l'or.</summary>
        public static List<PieceSetup> InitialSetups(BattleConfig cfg)
        {
            var list = new List<PieceSetup>();
            for (int t = 0; t < TeamExt.Count; t++)
            {
                var team = (Team)t;
                list.Add(new PieceSetup { Team = team, Stats = PieceLibrary.King, IsKing = true,
                                          Pos = cfg.KingCell(team), Script = KingScript() });
            }
            return list;
        }

        /// <summary>Chaque équipe place ses pièces dans le carré de son coin.</summary>
        public static bool InZone(Team team, Vec2 cell, BattleConfig cfg)
        {
            return cfg.InPlacementZone(team, cell);
        }

        public static bool IsOccupied(IList<PieceSetup> setups, Vec2 cell)
        {
            foreach (var s in setups)
                if (s.Pos == cell) return true;
            return false;
        }

        /// <summary>Première case libre du coin d'une équipe : la plus proche du centre du plateau d'abord.</summary>
        public static bool TryFindFreeCell(Team team, IList<PieceSetup> setups, BattleConfig cfg, out Vec2 cell)
        {
            var candidates = new List<Vec2>();
            for (int y = 0; y < cfg.Height; y++)
                for (int x = 0; x < cfg.Width; x++)
                    if (cfg.InPlacementZone(team, new Vec2(x, y))) candidates.Add(new Vec2(x, y));

            var center = new Vec2(cfg.Width / 2, cfg.Height / 2);
            candidates.Sort((a, b) =>
            {
                int byCenter = Vec2.Manhattan(a, center).CompareTo(Vec2.Manhattan(b, center));
                if (byCenter != 0) return byCenter;
                int byX = a.X.CompareTo(b.X);
                return byX != 0 ? byX : a.Y.CompareTo(b.Y);
            });

            foreach (var candidate in candidates)
            {
                if (!IsOccupied(setups, candidate))
                {
                    cell = candidate;
                    return true;
                }
            }
            cell = default(Vec2);
            return false;
        }
    }

    /// <summary>
    /// État d'un match à 4 équipes : manches, points cumulés, or, budget de règles, comportements débloqués
    /// et pactes de non-agression. Pas de PV de joueur : le premier à atteindre le score cible en étant
    /// strictement devant les autres gagne. Les points d'une manche viennent du classement des rois
    /// (dernier roi en vie = meilleur classement) et d'une prime par roi adverse achevé.
    /// </summary>
    public class MatchState
    {
        const int GoldPerRound = 5;        // revenu de base de chaque équipe à chaque manche
        const int RuleBudgetPerRound = 3;  // le budget de règles grandit au fil du match

        // Ajustement de revenu selon le classement du match avant la manche : le leader gagne moins, le dernier plus.
        static readonly int[] CatchUp = { -1, 0, 1, 2 };

        public readonly int TargetScore;
        public int Round { get; private set; }
        public readonly int[] Score = new int[TeamExt.Count];
        public readonly int[] Gold = new int[TeamExt.Count];
        public readonly int[] LastGain = new int[TeamExt.Count];
        public readonly RuleLibrary[] Libraries = new RuleLibrary[TeamExt.Count];

        /// <summary>Spare[de * 4 + vers] : l'équipe « de » n'attaque pas l'équipe « vers » (il faut la carte Pacte).</summary>
        public readonly bool[] Spare = new bool[TeamExt.Count * TeamExt.Count];

        readonly int _baseRuleBudget;

        public MatchState(int targetScore, int startingGold, int baseRuleBudget)
        {
            TargetScore = Math.Max(1, targetScore);
            Round = 1;
            for (int t = 0; t < TeamExt.Count; t++)
            {
                Gold[t] = startingGold;
                Libraries[t] = new RuleLibrary();
            }
            _baseRuleBudget = baseRuleBudget;
        }

        public int BaseRuleBudget { get { return _baseRuleBudget; } }

        /// <summary>Utilisé pour recharger un état reçu du réseau.</summary>
        public void SetRound(int round) { Round = round; }

        public bool IsSpared(Team from, Team to)
        {
            return Spare[(int)from * TeamExt.Count + (int)to];
        }

        public void SetSpared(Team from, Team to, bool value)
        {
            if (from == to) return;
            Spare[(int)from * TeamExt.Count + (int)to] = value;
        }

        /// <summary>Rang d'une équipe au classement du match (1 = en tête, les égalités partagent le rang).</summary>
        public int MatchRank(int team)
        {
            int better = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if (Score[t] > Score[team]) better++;
            return better + 1;
        }

        /// <summary>Terminé quand une équipe atteint le score cible en étant strictement devant toutes les autres.</summary>
        public bool IsOver { get { return Winner != null; } }

        public Team? Winner
        {
            get
            {
                int best = 0;
                for (int t = 1; t < TeamExt.Count; t++)
                    if (Score[t] > Score[best]) best = t;
                if (Score[best] < TargetScore) return null;
                for (int t = 0; t < TeamExt.Count; t++)
                    if (t != best && Score[t] == Score[best]) return null;
                return (Team)best;
            }
        }

        /// <summary>Nombre total de règles autorisées par équipe pour la manche en cours.</summary>
        public int RuleBudget
        {
            get { return _baseRuleBudget + RuleBudgetPerRound * (Round - 1); }
        }

        /// <summary>À appeler une seule fois quand le combat d'une manche se termine.</summary>
        public void ApplyRound(int[] gains)
        {
            for (int t = 0; t < TeamExt.Count; t++)
            {
                LastGain[t] = gains[t];
                Score[t] += gains[t];
            }
        }

        /// <summary>Manche suivante : revenu pour tout le monde, plus généreux pour les équipes mal classées.</summary>
        public void StartNextRound()
        {
            for (int t = 0; t < TeamExt.Count; t++)
            {
                int rank = Math.Min(MatchRank(t), CatchUp.Length);
                Gold[t] += Math.Max(1, GoldPerRound + CatchUp[rank - 1]);
                LastGain[t] = 0;
            }
            Round++;
        }
    }
}
