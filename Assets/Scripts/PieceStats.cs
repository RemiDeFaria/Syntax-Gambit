namespace AutoDuel
{
    /// <summary>
    /// Statistiques d'un type de pièce. Les temps sont en ticks (10 ticks = 1 seconde par défaut).
    /// Plus tard, tu pourras remplir cette classe depuis un ScriptableObject.
    /// </summary>
    public class PieceStats
    {
        public string Name;
        public int MaxHp;
        public int Damage;
        public int Range;          // portée en cases (distance de Manhattan)
        public int MoveCooldown;   // ticks entre deux déplacements
        public int AttackCooldown; // ticks entre deux attaques
        public int Weight;         // départage deux pièces qui visent la même case
        public int Slots = 3;      // nombre de règles que la pièce peut porter (extensible en boutique)

        public PieceStats(string name, int maxHp, int damage, int range,
                          int moveCooldown, int attackCooldown, int weight)
        {
            Name = name; MaxHp = maxHp; Damage = damage; Range = range;
            MoveCooldown = moveCooldown; AttackCooldown = attackCooldown; Weight = weight;
        }
    }

    /// <summary>Quelques pièces de départ pour tester l'équilibrage.</summary>
    public static class PieceLibrary
    {
        public static readonly PieceStats King    = new PieceStats("Roi",      60,  4, 1, 10, 10, 5) { Slots = 3 };
        public static readonly PieceStats Tank    = new PieceStats("Tank",     80,  6, 1, 10, 10, 4) { Slots = 3 };
        public static readonly PieceStats Knight  = new PieceStats("Cavalier", 40, 10, 1,  4, 12, 2) { Slots = 4 };
        public static readonly PieceStats Archer  = new PieceStats("Archer",   30,  8, 3,  8, 10, 1) { Slots = 4 };

        /// <summary>Toutes les pièces, dans un ordre fixe : sert à identifier un type de pièce sur le réseau.</summary>
        public static readonly PieceStats[] All = { King, Tank, Knight, Archer };
    }
}
