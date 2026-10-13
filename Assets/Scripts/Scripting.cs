using System.Collections.Generic;

namespace AutoDuel
{
    public enum ConditionType
    {
        Always,           // toujours vrai
        EnemyInRange,     // un ennemi (non épargné) est à portée d'attaque
        HpBelowPercent,   // Param = pourcentage de PV max (ex : 30)
        AllyWithin,       // Param = distance ; un allié (autre que soi) est à cette distance ou moins
        EnemyKingWithin,  // Param = distance ; le roi ennemi est à cette distance ou moins
        EnemiesNearAtLeast, // Param = nombre ; au moins N ennemis à 3 cases ou moins
        KingThreatened,   // un ennemi se trouve à 3 cases ou moins de mon roi
        TimeAfter         // Param = secondes ; le combat dure depuis au moins N secondes
    }

    public enum ActionType
    {
        AttackNearest,       // attaque l'ennemi à portée le plus proche
        AttackWeakest,       // attaque l'ennemi à portée qui a le moins de PV
        MoveToNearestEnemy,  // avance vers l'ennemi le plus proche
        MoveToEnemyKing,     // avance vers le roi ennemi
        Flee,                // s'éloigne de l'ennemi le plus proche
        Hold,                // ne fait rien
        AttackStrongest,     // attaque l'ennemi à portée qui inflige le plus de dégâts
        GuardKing,           // revient vers mon roi
        MoveToNearestAlly,   // se rapproche de l'allié le plus proche (regroupement)
        AttackLeader,        // attaque à portée une pièce de l'équipe en tête du match
        MoveToLeaderKing,    // avance vers le roi de l'équipe en tête du match
        AttackAggressor,     // riposte : attaque à portée une pièce d'une équipe qui a frappé mon roi
        MoveToAggressor      // poursuit la pièce la plus proche d'une équipe qui a frappé mon roi
    }

    public struct Condition
    {
        public ConditionType Type;
        public int Param;
        public bool Not; // inverse la condition (« si PAS ennemi à portée »)

        public Condition(ConditionType type, int param = 0, bool not = false)
        {
            Type = type; Param = param; Not = not;
        }
    }

    /// <summary>Une règle : SI condition ALORS action.</summary>
    public struct Rule
    {
        public Condition Condition;
        public ActionType Action;

        public Rule(Condition condition, ActionType action)
        {
            Condition = condition; Action = action;
        }

        public Rule(ConditionType type, int param, ActionType action, bool not = false)
        {
            Condition = new Condition(type, param, not);
            Action = action;
        }
    }

    /// <summary>
    /// Script d'une pièce : liste de règles lues de haut en bas à chaque tick.
    /// La première règle dont la condition est vraie ET dont l'action est faisable est exécutée.
    /// </summary>
    public class PieceScript
    {
        public List<Rule> Rules = new List<Rule>();

        public PieceScript Add(Rule rule) { Rules.Add(rule); return this; }
        public int Cost { get { return Rules.Count; } } // base du futur « budget de lignes »
    }
}
