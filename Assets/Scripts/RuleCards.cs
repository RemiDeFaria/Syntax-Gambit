using System.Collections.Generic;

namespace AutoDuel
{
    public enum CardKind { Condition, Action, Logic, Pact }

    /// <summary>Un comportement achetable en boutique : une condition, une action, ou la logique « SI PAS ».</summary>
    public class RuleCard
    {
        public string Name;
        public string Description;
        public int Cost;
        public CardKind Kind;
        public ConditionType Condition;   // utilisé si Kind == Condition
        public ActionType Action;         // utilisé si Kind == Action
    }

    /// <summary>
    /// Catalogue des comportements. Les comportements de base (gratuits, déjà acquis) suffisent à faire
    /// fonctionner une armée ; les autres s'achètent et donnent des scripts bien plus malins.
    /// </summary>
    public static class RuleCatalog
    {
        public static readonly RuleCard[] Cards =
        {
            // --- Actions ---
            ActionCard("Fuir", "S'éloigner de l'ennemi proche", 2, ActionType.Flee),
            ActionCard("Cibler le plus faible", "Achever les pièces blessées", 3, ActionType.AttackWeakest),
            ActionCard("Cibler le plus dangereux", "Frapper en priorité les gros dégâts", 4, ActionType.AttackStrongest),
            ActionCard("Foncer sur le roi", "Viser le roi adverse (il décide de la manche)", 3, ActionType.MoveToEnemyKing),
            ActionCard("Protéger le roi", "Revenir se placer près de son roi", 3, ActionType.GuardKing),
            ActionCard("Se regrouper", "Suivre l'allié le plus proche", 2, ActionType.MoveToNearestAlly),
            ActionCard("Cibler le leader", "Frapper l'équipe en tête du match", 4, ActionType.AttackLeader),
            ActionCard("Foncer sur le leader", "Viser le roi de l'équipe en tête", 3, ActionType.MoveToLeaderKing),
            ActionCard("Riposter", "Frapper ceux qui ont touché ton roi", 3, ActionType.AttackAggressor),
            ActionCard("Poursuivre l'agresseur", "Courir après ceux qui ont touché ton roi", 3, ActionType.MoveToAggressor),

            // --- Conditions ---
            ConditionCard("Mes PV sous X%", "Réagir quand la pièce est blessée", 2, ConditionType.HpBelowPercent),
            ConditionCard("Allié proche", "Savoir si un allié est à côté", 2, ConditionType.AllyWithin),
            ConditionCard("Roi ennemi proche", "Détecter le roi adverse à distance", 2, ConditionType.EnemyKingWithin),
            ConditionCard("Ennemis nombreux", "Au moins N ennemis à 3 cases", 3, ConditionType.EnemiesNearAtLeast),
            ConditionCard("Roi menacé", "Un ennemi approche de ton roi", 3, ConditionType.KingThreatened),
            ConditionCard("Chronomètre", "Agir après N secondes de combat", 2, ConditionType.TimeAfter),

            // --- Logique ---
            new RuleCard { Name = "Inversion (SI PAS)", Description = "Inverser n'importe quelle condition",
                           Cost = 2, Kind = CardKind.Logic },

            // --- Diplomatie ---
            new RuleCard { Name = "Pacte de non-agression", Description = "Épargner des équipes (onglet Diplomatie)",
                           Cost = 3, Kind = CardKind.Pact },
        };

        static RuleCard ActionCard(string name, string description, int cost, ActionType action)
        {
            return new RuleCard { Name = name, Description = description, Cost = cost,
                                  Kind = CardKind.Action, Action = action };
        }

        static RuleCard ConditionCard(string name, string description, int cost, ConditionType condition)
        {
            return new RuleCard { Name = name, Description = description, Cost = cost,
                                  Kind = CardKind.Condition, Condition = condition };
        }
    }

    /// <summary>
    /// Comportements débloqués par une équipe. Au départ : le strict minimum (attaquer, avancer, attendre). L'éditeur de règles ne propose que ce qui est débloqué.
    /// </summary>
    public class RuleLibrary
    {
        readonly HashSet<ConditionType> _conditions = new HashSet<ConditionType>
        {
            ConditionType.Always, ConditionType.EnemyInRange
        };

        readonly HashSet<ActionType> _actions = new HashSet<ActionType>
        {
            ActionType.AttackNearest, ActionType.MoveToNearestEnemy, ActionType.Hold
        };

        public bool HasNot { get; private set; }
        public bool HasPact { get; private set; }

        public bool Has(ConditionType type) { return _conditions.Contains(type); }
        public bool Has(ActionType type) { return _actions.Contains(type); }

        public bool Owns(RuleCard card)
        {
            switch (card.Kind)
            {
                case CardKind.Condition: return _conditions.Contains(card.Condition);
                case CardKind.Action:    return _actions.Contains(card.Action);
                case CardKind.Pact:      return HasPact;
                default:                 return HasNot;
            }
        }

        public void Unlock(RuleCard card)
        {
            switch (card.Kind)
            {
                case CardKind.Condition: _conditions.Add(card.Condition); break;
                case CardKind.Action:    _actions.Add(card.Action); break;
                case CardKind.Pact:      HasPact = true; break;
                default:                 HasNot = true; break;
            }
        }
    }
}
