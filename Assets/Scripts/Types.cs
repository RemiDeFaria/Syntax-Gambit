using System;

namespace AutoDuel
{
    public enum Team { A = 0, B = 1, C = 2, D = 3 }

    public static class TeamExt
    {
        public const int Count = 4;   // nombre d'équipes (chacun pour soi)
    }

    /// <summary>Position entière sur la grille. Pas de float : le moteur reste déterministe.</summary>
    public struct Vec2 : IEquatable<Vec2>
    {
        public int X;
        public int Y;

        public Vec2(int x, int y) { X = x; Y = y; }

        public static int Manhattan(Vec2 a, Vec2 b)
        {
            return Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
        }

        public static Vec2 operator +(Vec2 a, Vec2 b) { return new Vec2(a.X + b.X, a.Y + b.Y); }

        public bool Equals(Vec2 other) { return X == other.X && Y == other.Y; }
        public override bool Equals(object obj) { return obj is Vec2 v && Equals(v); }
        public override int GetHashCode() { return X * 397 ^ Y; }
        public static bool operator ==(Vec2 a, Vec2 b) { return a.Equals(b); }
        public static bool operator !=(Vec2 a, Vec2 b) { return !a.Equals(b); }
        public override string ToString() { return "(" + X + "," + Y + ")"; }
    }

    public enum BattleResult { InProgress, Finished }

    public enum BattleEventType { Move, Attack, Death, RuleActive }

    /// <summary>Événement enregistré pour le replay (la couche visuelle les rejoue).</summary>
    public struct BattleEvent
    {
        public int Tick;
        public BattleEventType Type;
        public int PieceId;
        public int TargetId;   // Attack : cible ; sinon -1
        public Vec2 From;      // Move : départ
        public Vec2 To;        // Move : arrivée
        public int Amount;     // Attack : dégâts ; RuleActive : index de la règle
    }
}
