namespace AutoDuel
{
    /// <summary>Zone rectangulaire de contrôle posée sur le plateau.</summary>
    public class ZoneDef
    {
        public int X, Y, Width, Height;
        public int Value;   // points de victoire rapportés à la fin du combat si la zone est à toi

        public ZoneDef(int x, int y, int width, int height, int value)
        {
            X = x; Y = y; Width = width; Height = height; Value = value;
        }

        public bool Contains(Vec2 c)
        {
            return c.X >= X && c.Y >= Y && c.X < X + Width && c.Y < Y + Height;
        }
    }

    /// <summary>
    /// État d'une zone pendant un combat. Le compteur va de -100 (équipe B) à +100 (équipe A) :
    /// à chaque tick il bouge selon l'écart de pièces présentes sur la zone.
    /// </summary>
    public class ZoneState
    {
        public const int OwnThreshold = 50;   // à partir de cette valeur (en absolu), la zone appartient à une équipe

        public ZoneDef Def;
        public int Meter;

        /// <summary>Équipe qui possède la zone, ou null si elle est neutre / disputée.</summary>
        public Team? Owner
        {
            get
            {
                if (Meter >= OwnThreshold) return Team.A;
                if (Meter <= -OwnThreshold) return Team.B;
                return null;
            }
        }
    }
}
