using System;
using System.Collections.Generic;

namespace AutoDuel
{
    /// <summary>Description d'une pièce posée sur le plateau avant le combat.</summary>
    public class PieceSetup
    {
        public Team Team;
        public PieceStats Stats;
        public Vec2 Pos;
        public bool IsKing;
        public PieceScript Script;
        public int ExtraSlots;   // slots de règles achetés en plus de ceux du type de pièce
        public int Uid;          // identifiant stable (ne change pas quand une autre pièce est vendue) : sert aux commandes réseau
    }

    public class BattleConfig
    {
        public int Width = 14;
        public int Height = 14;
        public int PlacementSize = 4;         // côté du carré de placement de chaque équipe (dans son coin)
        public int MaxTicks = 1200;           // 120 s à 10 ticks/s
        public int SuddenDeathTick = 800;     // après ce tick, les dégâts augmentent
        public int SuddenDeathInterval = 20;  // +1 dégât tous les N ticks
        public int KingKillBonus = 2;         // points de prime pour chaque roi adverse achevé
        public int[] PlacementPoints = { 4, 3, 2, 1 };   // points de la manche selon le classement (1er, 2e, ...)

        // Contexte du match (rempli par la couche qui lance le combat).
        public int[] Scores = new int[TeamExt.Count];                    // points du match de chaque équipe
        public bool[] Spare = new bool[TeamExt.Count * TeamExt.Count];   // Spare[de * 4 + vers] : « je n'attaque pas cette équipe »

        /// <summary>Case du roi d'une équipe : les quatre coins, légèrement en retrait.</summary>
        public Vec2 KingCell(Team team)
        {
            switch (team)
            {
                case Team.A: return new Vec2(1, 1);
                case Team.B: return new Vec2(Width - 2, 1);
                case Team.C: return new Vec2(Width - 2, Height - 2);
                default:     return new Vec2(1, Height - 2);
            }
        }

        /// <summary>Carré de placement de l'équipe : son coin du plateau.</summary>
        public bool InPlacementZone(Team team, Vec2 c)
        {
            bool left = c.X < PlacementSize, right = c.X >= Width - PlacementSize;
            bool bottom = c.Y < PlacementSize, top = c.Y >= Height - PlacementSize;
            switch (team)
            {
                case Team.A: return left && bottom;
                case Team.B: return right && bottom;
                case Team.C: return right && top;
                default:     return left && top;
            }
        }
    }

    public class Piece
    {
        public int Id;
        public Team Team;
        public PieceStats Stats;
        public PieceScript Script;
        public bool IsKing;
        public int Hp;
        public Vec2 Pos;
        public bool Alive;
        public int MoveReadyTick;
        public int AttackReadyTick;
        public int ActiveRule = -1; // index de la règle exécutée au dernier tick (-1 = aucune)
    }

    /// <summary>
    /// Moteur de combat déterministe, sans aucune dépendance à Unity. Quatre équipes, chacun pour soi.
    ///
    /// Chaque Step() = 1 tick :
    ///   1. DÉCISION   : toutes les pièces lisent leur script sur le même instantané du plateau.
    ///   2. DÉPLACEMENTS : résolus ensemble (conflit sur une case : la pièce la plus lourde gagne,
    ///                     puis l'Id le plus bas).
    ///   3. ATTAQUES   : les dégâts sont cumulés puis appliqués ensemble.
    ///   4. ÉLIMINATIONS : une équipe dont le roi est mort est éliminée (ses pièces disparaissent).
    ///   5. FIN        : il ne reste qu'une équipe, ou le temps est écoulé.
    ///
    /// Classement de la manche : dernière équipe en vie en premier, puis les autres selon leurs PV
    /// restants (temps écoulé) ; les équipes éliminées sont classées de la dernière à la première morte.
    /// Les égalités partagent le même rang.
    ///
    /// Important pour le déterminisme : l'ordre des PieceSetup définit les Id, il doit être identique partout.
    /// </summary>
    public class Battle
    {
        public readonly BattleConfig Config;
        public readonly List<Piece> Pieces = new List<Piece>();
        public readonly List<BattleEvent> Events = new List<BattleEvent>();

        public int Tick { get; private set; }
        public BattleResult Result { get; private set; }

        const int NearRadius = 3;        // rayon (en cases) des conditions « ennemis proches » et « roi menacé »
        const int TicksPerSecond = 10;   // pour convertir les secondes des conditions en ticks
        const int AllTeams = (1 << TeamExt.Count) - 1;

        readonly Piece[,] _grid;
        readonly bool[] _teamHasKing = new bool[TeamExt.Count];
        readonly bool[] _participates = new bool[TeamExt.Count];
        readonly int[] _eliminatedAt = { -1, -1, -1, -1 };
        readonly int[] _killer = { -1, -1, -1, -1 };      // équipe qui a achevé le roi de l'équipe i
        readonly int[] _kingAttackers = new int[TeamExt.Count];   // équipes (masque) ayant frappé le roi de l'équipe i
        readonly int[] _rank = new int[TeamExt.Count];

        static readonly Vec2[] Directions =
        {
            new Vec2(0, 1), new Vec2(1, 0), new Vec2(0, -1), new Vec2(-1, 0)
        };

        class MoveIntent { public Piece Piece; public Vec2 To; }
        class AttackIntent { public Piece Attacker; public Piece Target; }

        public Battle(BattleConfig config, IList<PieceSetup> setups)
        {
            Config = config;
            Result = BattleResult.InProgress;
            _grid = new Piece[config.Width, config.Height];

            for (int i = 0; i < setups.Count; i++)
            {
                var s = setups[i];
                if (!InBounds(s.Pos))
                    throw new ArgumentException("Pièce " + i + " hors du plateau : " + s.Pos);
                if (_grid[s.Pos.X, s.Pos.Y] != null)
                    throw new ArgumentException("Deux pièces sur la case " + s.Pos);

                var p = new Piece
                {
                    Id = i, Team = s.Team, Stats = s.Stats, Script = s.Script,
                    IsKing = s.IsKing, Hp = s.Stats.MaxHp, Pos = s.Pos, Alive = true
                };
                Pieces.Add(p);
                _grid[s.Pos.X, s.Pos.Y] = p;
                _participates[(int)s.Team] = true;
                if (s.IsKing) _teamHasKing[(int)s.Team] = true;
            }
        }

        // ------------------------------------------------------------------ boucle

        public void RunToEnd()
        {
            while (Step()) { }
        }

        /// <summary>Avance d'un tick. Retourne false si le combat est déjà terminé.</summary>
        public bool Step()
        {
            if (Result != BattleResult.InProgress) return false;
            Tick++;

            // 1. Décision (aucune mutation de l'état pendant cette phase).
            var moves = new List<MoveIntent>();
            var attacks = new List<AttackIntent>();
            foreach (var p in Pieces)
            {
                if (p.Alive) Decide(p, moves, attacks);
            }

            // 2. Déplacements simultanés.
            ResolveMoves(moves);

            // 3. Attaques simultanées.
            ResolveAttacks(attacks);

            // 4. Éliminations d'équipes.
            EliminateTeams();

            // 5. Fin de combat.
            if (IsFinished())
            {
                ComputeRanks();
                Result = BattleResult.Finished;
            }
            return Result == BattleResult.InProgress;
        }

        // ------------------------------------------------------------------ décision

        void Decide(Piece p, List<MoveIntent> moves, List<AttackIntent> attacks)
        {
            int previous = p.ActiveRule;
            int chosen = -1;

            if (p.Script != null)
            {
                var rules = p.Script.Rules;
                for (int i = 0; i < rules.Count; i++)
                {
                    if (!Check(rules[i].Condition, p)) continue;
                    // Une action infaisable (pas de cible, case bloquée) laisse passer la règle suivante.
                    if (!TryPlan(p, rules[i].Action, moves, attacks)) continue;
                    chosen = i;
                    break;
                }
            }

            // Aucune règle ne s'applique : la pièce se défend quand même si un ennemi est à portée (elle ne bouge pas).
            if (chosen < 0) PlanAttack(p, FindInRange(p, AllTeams, false), attacks);

            p.ActiveRule = chosen;
            if (chosen != previous)
            {
                Events.Add(new BattleEvent
                {
                    Tick = Tick, Type = BattleEventType.RuleActive,
                    PieceId = p.Id, TargetId = -1, Amount = chosen
                });
            }
        }

        bool Check(Condition c, Piece p)
        {
            bool result;
            switch (c.Type)
            {
                case ConditionType.Always:
                    result = true;
                    break;
                case ConditionType.EnemyInRange:
                    result = FindInRange(p, AllTeams, false) != null;
                    break;
                case ConditionType.HpBelowPercent:
                    result = p.Hp * 100 < p.Stats.MaxHp * c.Param;
                    break;
                case ConditionType.AllyWithin:
                    result = false;
                    foreach (var o in Pieces)
                    {
                        if (o.Alive && o != p && o.Team == p.Team &&
                            Vec2.Manhattan(p.Pos, o.Pos) <= c.Param)
                        {
                            result = true;
                            break;
                        }
                    }
                    break;
                case ConditionType.EnemyKingWithin:
                    var king = EnemyKing(p);
                    result = king != null && Vec2.Manhattan(p.Pos, king.Pos) <= c.Param;
                    break;
                case ConditionType.EnemiesNearAtLeast:
                {
                    int count = 0;
                    foreach (var o in Pieces)
                    {
                        if (o.Alive && Hostile(p.Team, o.Team) && Vec2.Manhattan(p.Pos, o.Pos) <= NearRadius) count++;
                    }
                    result = count >= c.Param;
                    break;
                }
                case ConditionType.KingThreatened:
                {
                    var myKing = OwnKing(p);
                    result = false;
                    if (myKing != null)
                    {
                        foreach (var o in Pieces)
                        {
                            if (o.Alive && Hostile(p.Team, o.Team) && Vec2.Manhattan(myKing.Pos, o.Pos) <= NearRadius)
                            {
                                result = true;
                                break;
                            }
                        }
                    }
                    break;
                }
                case ConditionType.TimeAfter:
                    result = Tick >= c.Param * TicksPerSecond;
                    break;
                default:
                    result = false;
                    break;
            }
            return c.Not ? !result : result;
        }

        bool TryPlan(Piece p, ActionType action, List<MoveIntent> moves, List<AttackIntent> attacks)
        {
            switch (action)
            {
                case ActionType.AttackNearest:
                    return PlanAttack(p, FindInRange(p, AllTeams, false), attacks);
                case ActionType.AttackWeakest:
                    return PlanAttack(p, FindInRange(p, AllTeams, true), attacks);
                case ActionType.AttackStrongest:
                    return PlanAttack(p, FindStrongestInRange(p), attacks);
                case ActionType.AttackLeader:
                {
                    int leader = LeaderTeam(p);
                    if (leader < 0) return false;
                    return PlanAttack(p, FindInRange(p, 1 << leader, false), attacks);
                }
                case ActionType.AttackAggressor:
                    return PlanAttack(p, FindInRange(p, AggressorMask(p), false), attacks);
                case ActionType.MoveToNearestEnemy:
                    return PlanMove(p, NearestInMask(p, AllTeams), true, moves);
                case ActionType.MoveToEnemyKing:
                    return PlanMove(p, EnemyKing(p), true, moves);
                case ActionType.MoveToLeaderKing:
                {
                    int leader = LeaderTeam(p);
                    if (leader < 0) return false;
                    return PlanMove(p, KingOf(leader), true, moves);
                }
                case ActionType.MoveToAggressor:
                    return PlanMove(p, NearestInMask(p, AggressorMask(p)), true, moves);
                case ActionType.GuardKing:
                {
                    var myKing = OwnKing(p);
                    if (myKing == null || myKing == p) return false;
                    return PlanMove(p, myKing, true, moves);
                }
                case ActionType.MoveToNearestAlly:
                    return PlanMove(p, NearestAlly(p), true, moves);
                case ActionType.Flee:
                    return PlanMove(p, NearestInMask(p, AllTeams), false, moves);
                case ActionType.Hold:
                    return true;
                default:
                    return false;
            }
        }

        bool PlanAttack(Piece p, Piece target, List<AttackIntent> attacks)
        {
            if (target == null) return false;
            // Cible valide mais attaque en recharge : la pièce attend, la règle reste active.
            if (Tick >= p.AttackReadyTick)
                attacks.Add(new AttackIntent { Attacker = p, Target = target });
            return true;
        }

        bool PlanMove(Piece p, Piece reference, bool approach, List<MoveIntent> moves)
        {
            if (reference == null) return false;
            Vec2? step = ChooseStep(p, reference.Pos, approach);

            // Bloquée en ligne droite (alliés, ennemis, coin) : on cherche un chemin qui contourne les obstacles.
            if (step == null && approach)
            {
                bool waitForAllies;
                step = PathStep(p, reference.Pos, out waitForAllies);
                // Le chemin n'est bloqué que par des alliés : la pièce attend qu'ils bougent (la règle reste active).
                if (step == null) return waitForAllies;
            }

            if (step == null) return false;
            if (Tick >= p.MoveReadyTick)
                moves.Add(new MoveIntent { Piece = p, To = step.Value });
            return true;
        }

        /// <summary>
        /// Recherche de chemin (BFS) depuis la cible. Premier passage : toutes les pièces sont des obstacles.
        /// Second passage : seuls les non-alliés le sont ; si un chemin existe alors, la pièce doit attendre.
        /// </summary>
        Vec2? PathStep(Piece p, Vec2 target, out bool waitForAllies)
        {
            waitForAllies = false;
            for (int pass = 0; pass < 2; pass++)
            {
                var dist = DistanceMap(p, target, pass == 1);
                if (pass == 0)
                {
                    Vec2? best = null;
                    int bestDist = int.MaxValue;
                    foreach (var d in Directions) // ordre fixe : à égalité, la première direction est gardée
                    {
                        var n = p.Pos + d;
                        if (!InBounds(n) || _grid[n.X, n.Y] != null) continue;
                        int dn = dist[n.X, n.Y];
                        if (dn >= 0 && dn < bestDist) { bestDist = dn; best = n; }
                    }
                    if (best != null) return best;
                }
                else
                {
                    waitForAllies = dist[p.Pos.X, p.Pos.Y] >= 0;
                }
            }
            return null;
        }

        /// <summary>Distances (en cases) depuis la cible, en contournant les obstacles ; -1 si inatteignable.</summary>
        int[,] DistanceMap(Piece p, Vec2 target, bool alliesPassable)
        {
            var dist = new int[Config.Width, Config.Height];
            for (int x = 0; x < Config.Width; x++)
                for (int y = 0; y < Config.Height; y++)
                    dist[x, y] = -1;

            var queue = new Queue<Vec2>();
            dist[target.X, target.Y] = 0;
            queue.Enqueue(target);

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                foreach (var d in Directions)
                {
                    var n = cur + d;
                    if (!InBounds(n) || dist[n.X, n.Y] >= 0) continue;
                    var occupant = _grid[n.X, n.Y];
                    if (occupant != null && occupant != p && !(alliesPassable && occupant.Team == p.Team)) continue;
                    dist[n.X, n.Y] = dist[cur.X, cur.Y] + 1;
                    queue.Enqueue(n);
                }
            }
            return dist;
        }

        /// <summary>Meilleur voisin libre qui rapproche (ou éloigne) de la référence ; null si aucun.</summary>
        Vec2? ChooseStep(Piece p, Vec2 reference, bool approach)
        {
            int best = Vec2.Manhattan(p.Pos, reference);
            Vec2? result = null;
            foreach (var d in Directions)
            {
                var n = p.Pos + d;
                if (!InBounds(n) || _grid[n.X, n.Y] != null) continue;
                int dist = Vec2.Manhattan(n, reference);
                if (approach ? dist < best : dist > best)
                {
                    best = dist;
                    result = n;
                }
            }
            return result;
        }

        // ------------------------------------------------------------------ résolution

        void ResolveMoves(List<MoveIntent> moves)
        {
            // Un seul gagnant par case visée : poids le plus élevé, puis Id le plus bas.
            var winners = new Dictionary<Vec2, MoveIntent>();
            foreach (var m in moves) // déjà trié par Id
            {
                MoveIntent current;
                if (!winners.TryGetValue(m.To, out current) || m.Piece.Stats.Weight > current.Piece.Stats.Weight)
                    winners[m.To] = m;
            }

            // Application dans l'ordre des Id (événements stables).
            // Les cases visées étaient libres à l'instantané, donc l'ordre n'influe pas sur l'état.
            foreach (var m in moves)
            {
                if (winners[m.To] != m) continue;
                var p = m.Piece;
                var from = p.Pos;
                _grid[from.X, from.Y] = null;
                _grid[m.To.X, m.To.Y] = p;
                p.Pos = m.To;
                p.MoveReadyTick = Tick + p.Stats.MoveCooldown;
                Events.Add(new BattleEvent
                {
                    Tick = Tick, Type = BattleEventType.Move,
                    PieceId = p.Id, TargetId = -1, From = from, To = m.To
                });
            }
        }

        void ResolveAttacks(List<AttackIntent> attacks)
        {
            var damage = new int[Pieces.Count];
            var fromTeam = new int[Pieces.Count * TeamExt.Count];   // dégâts reçus par pièce, selon l'équipe qui les inflige
            int bonus = SuddenDeathBonus();

            foreach (var a in attacks)
            {
                int amount = a.Attacker.Stats.Damage + bonus;
                damage[a.Target.Id] += amount;
                fromTeam[a.Target.Id * TeamExt.Count + (int)a.Attacker.Team] += amount;
                a.Attacker.AttackReadyTick = Tick + a.Attacker.Stats.AttackCooldown;
                if (a.Target.IsKing) _kingAttackers[(int)a.Target.Team] |= 1 << (int)a.Attacker.Team;
                Events.Add(new BattleEvent
                {
                    Tick = Tick, Type = BattleEventType.Attack,
                    PieceId = a.Attacker.Id, TargetId = a.Target.Id, Amount = amount
                });
            }

            foreach (var p in Pieces)
            {
                if (!p.Alive || damage[p.Id] == 0) continue;
                p.Hp -= damage[p.Id];
                if (p.Hp <= 0)
                {
                    p.Hp = 0;
                    p.Alive = false;
                    _grid[p.Pos.X, p.Pos.Y] = null;
                    Events.Add(new BattleEvent
                    {
                        Tick = Tick, Type = BattleEventType.Death,
                        PieceId = p.Id, TargetId = -1
                    });

                    // La prime d'un roi va à l'équipe qui lui a fait le plus de dégâts ce tick-ci
                    // (à égalité : l'équipe d'indice le plus bas).
                    if (p.IsKing)
                    {
                        int best = -1, bestDamage = 0;
                        for (int t = 0; t < TeamExt.Count; t++)
                        {
                            int d = fromTeam[p.Id * TeamExt.Count + t];
                            if (d > bestDamage) { best = t; bestDamage = d; }
                        }
                        _killer[(int)p.Team] = best;
                    }
                }
            }
        }

        int SuddenDeathBonus()
        {
            if (Tick < Config.SuddenDeathTick) return 0;
            return 1 + (Tick - Config.SuddenDeathTick) / Math.Max(1, Config.SuddenDeathInterval);
        }

        /// <summary>Une équipe dont le roi est mort est éliminée : toutes ses pièces disparaissent.</summary>
        void EliminateTeams()
        {
            for (int t = 0; t < TeamExt.Count; t++)
            {
                if (!_participates[t] || _eliminatedAt[t] >= 0 || !IsDefeated((Team)t)) continue;
                _eliminatedAt[t] = Tick;

                foreach (var p in Pieces)
                {
                    if (!p.Alive || (int)p.Team != t) continue;
                    p.Hp = 0;
                    p.Alive = false;
                    _grid[p.Pos.X, p.Pos.Y] = null;
                    Events.Add(new BattleEvent
                    {
                        Tick = Tick, Type = BattleEventType.Death,
                        PieceId = p.Id, TargetId = -1
                    });
                }
            }
        }

        bool IsFinished()
        {
            if (Tick >= Config.MaxTicks) return true;
            int remaining = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if (_participates[t] && _eliminatedAt[t] < 0) remaining++;
            return remaining <= 1;
        }

        // ------------------------------------------------------------------ classement

        /// <summary>a est-elle strictement mieux classée que b ? (survivante > éliminée ; PV ; mort la plus tardive)</summary>
        bool BetterThan(int a, int b)
        {
            bool aAlive = _eliminatedAt[a] < 0, bAlive = _eliminatedAt[b] < 0;
            if (aAlive != bAlive) return aAlive;
            if (aAlive) return TotalHp((Team)a) > TotalHp((Team)b);
            return _eliminatedAt[a] > _eliminatedAt[b];
        }

        void ComputeRanks()
        {
            for (int a = 0; a < TeamExt.Count; a++)
            {
                if (!_participates[a]) { _rank[a] = 0; continue; }
                int better = 0;
                for (int b = 0; b < TeamExt.Count; b++)
                    if (b != a && _participates[b] && BetterThan(b, a)) better++;
                _rank[a] = better + 1;
            }
        }

        /// <summary>Rang final de l'équipe dans la manche (1 = meilleur, les égalités partagent le rang) ; 0 avant la fin.</summary>
        public int RankOf(Team team)
        {
            return Result == BattleResult.Finished ? _rank[(int)team] : 0;
        }

        public bool Participates(Team team) { return _participates[(int)team]; }
        public bool IsEliminated(Team team) { return _eliminatedAt[(int)team] >= 0; }

        /// <summary>Nombre de rois adverses achevés par cette équipe.</summary>
        public int KingsKilledBy(Team team)
        {
            int count = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if (_killer[t] == (int)team) count++;
            return count;
        }

        public int PlacementPointsOf(Team team)
        {
            int rank = RankOf(team);
            if (rank <= 0) return 0;
            var table = Config.PlacementPoints;
            return table[Math.Min(rank, table.Length) - 1];
        }

        /// <summary>Points de la manche : points de classement + prime par roi adverse achevé. À lire une fois le combat terminé.</summary>
        public int RoundPoints(Team team)
        {
            if (Result != BattleResult.Finished || !_participates[(int)team]) return 0;
            return PlacementPointsOf(team) + KingsKilledBy(team) * Config.KingKillBonus;
        }

        // ------------------------------------------------------------------ requêtes

        /// <summary>Une pièce de l'équipe « from » peut-elle viser l'équipe « to » ? (pas soi-même, pas une équipe épargnée)</summary>
        bool Hostile(Team from, Team to)
        {
            if (from == to) return false;
            var spare = Config.Spare;
            int index = (int)from * TeamExt.Count + (int)to;
            return spare == null || index >= spare.Length || !spare[index];
        }

        bool IsDefeated(Team team)
        {
            bool anyAlive = false;
            foreach (var p in Pieces)
            {
                if (!p.Alive || p.Team != team) continue;
                anyAlive = true;
                if (p.IsKing) return false;
            }
            // Équipe avec roi : le roi mort la fait perdre. Sans roi : il faut qu'il ne reste personne.
            return _teamHasKing[(int)team] ? true : !anyAlive;
        }

        public bool KingDead(Team team)
        {
            return _teamHasKing[(int)team] && IsDefeated(team);
        }

        public int TotalHp(Team team)
        {
            int total = 0;
            foreach (var p in Pieces)
                if (p.Alive && p.Team == team) total += p.Hp;
            return total;
        }

        /// <summary>
        /// Équipe en tête du match vue par la pièce : meilleur score (> 0) parmi les équipes visables et encore
        /// en lice ; à égalité, l'indice le plus bas. -1 s'il n'y en a pas.
        /// </summary>
        int LeaderTeam(Piece p)
        {
            int best = -1;
            var scores = Config.Scores;
            for (int t = 0; t < TeamExt.Count; t++)
            {
                if (!_participates[t] || _eliminatedAt[t] >= 0 || !Hostile(p.Team, (Team)t)) continue;
                int score = scores != null && t < scores.Length ? scores[t] : 0;
                if (score <= 0) continue;
                if (best < 0 || score > scores[best]) best = t;
            }
            return best;
        }

        /// <summary>Équipes visables qui ont frappé le roi de la pièce pendant ce combat (masque de bits).</summary>
        int AggressorMask(Piece p)
        {
            int mask = _kingAttackers[(int)p.Team];
            int result = 0;
            for (int t = 0; t < TeamExt.Count; t++)
                if ((mask & (1 << t)) != 0 && Hostile(p.Team, (Team)t)) result |= 1 << t;
            return result;
        }

        /// <summary>Cible à portée parmi les équipes du masque : la plus proche (ou la plus blessée).</summary>
        Piece FindInRange(Piece p, int teamMask, bool weakest)
        {
            Piece best = null;
            int bestDist = 0;
            foreach (var o in Pieces) // ordre d'Id : à égalité, l'Id le plus bas est gardé
            {
                if (!o.Alive || (teamMask & (1 << (int)o.Team)) == 0 || !Hostile(p.Team, o.Team)) continue;
                int dist = Vec2.Manhattan(p.Pos, o.Pos);
                if (dist > p.Stats.Range) continue;

                bool better;
                if (best == null) better = true;
                else if (weakest) better = o.Hp < best.Hp || (o.Hp == best.Hp && dist < bestDist);
                else better = dist < bestDist;

                if (better) { best = o; bestDist = dist; }
            }
            return best;
        }

        /// <summary>Pièce visable la plus proche parmi les équipes du masque (sans limite de portée).</summary>
        Piece NearestInMask(Piece p, int teamMask)
        {
            Piece best = null;
            int bestDist = 0;
            foreach (var o in Pieces)
            {
                if (!o.Alive || (teamMask & (1 << (int)o.Team)) == 0 || !Hostile(p.Team, o.Team)) continue;
                int dist = Vec2.Manhattan(p.Pos, o.Pos);
                if (best == null || dist < bestDist) { best = o; bestDist = dist; }
            }
            return best;
        }

        /// <summary>Ennemi à portée qui inflige le plus de dégâts ; à égalité, le plus proche.</summary>
        Piece FindStrongestInRange(Piece p)
        {
            Piece best = null;
            int bestDist = 0;
            foreach (var o in Pieces)
            {
                if (!o.Alive || !Hostile(p.Team, o.Team)) continue;
                int dist = Vec2.Manhattan(p.Pos, o.Pos);
                if (dist > p.Stats.Range) continue;
                if (best == null || o.Stats.Damage > best.Stats.Damage ||
                    (o.Stats.Damage == best.Stats.Damage && dist < bestDist))
                {
                    best = o;
                    bestDist = dist;
                }
            }
            return best;
        }

        Piece OwnKing(Piece p)
        {
            return KingOf((int)p.Team);
        }

        Piece KingOf(int team)
        {
            foreach (var o in Pieces)
                if (o.Alive && o.IsKing && (int)o.Team == team) return o;
            return null;
        }

        Piece NearestAlly(Piece p)
        {
            Piece best = null;
            int bestDist = 0;
            foreach (var o in Pieces)
            {
                if (!o.Alive || o == p || o.Team != p.Team) continue;
                int dist = Vec2.Manhattan(p.Pos, o.Pos);
                if (best == null || dist < bestDist) { best = o; bestDist = dist; }
            }
            return best;
        }

        /// <summary>Roi adverse (visable) le plus proche.</summary>
        Piece EnemyKing(Piece p)
        {
            Piece best = null;
            int bestDist = 0;
            foreach (var o in Pieces)
            {
                if (!o.Alive || !o.IsKing || !Hostile(p.Team, o.Team)) continue;
                int dist = Vec2.Manhattan(p.Pos, o.Pos);
                if (best == null || dist < bestDist) { best = o; bestDist = dist; }
            }
            return best;
        }

        bool InBounds(Vec2 v)
        {
            return v.X >= 0 && v.Y >= 0 && v.X < Config.Width && v.Y < Config.Height;
        }

        /// <summary>
        /// Empreinte de l'état courant. Deux combats identiques donnent la même valeur à chaque tick :
        /// utile pour tester le déterminisme et, plus tard, détecter une désynchronisation en réseau.
        /// </summary>
        public int StateHash()
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + Tick;
                foreach (var p in Pieces)
                {
                    h = h * 31 + p.Hp;
                    h = h * 31 + p.Pos.X;
                    h = h * 31 + p.Pos.Y;
                    h = h * 31 + (p.Alive ? 1 : 0);
                    h = h * 31 + p.MoveReadyTick;
                    h = h * 31 + p.AttackReadyTick;
                }
                for (int t = 0; t < TeamExt.Count; t++)
                {
                    h = h * 31 + _eliminatedAt[t];
                    h = h * 31 + _kingAttackers[t];
                }
                return h;
            }
        }
    }
}
