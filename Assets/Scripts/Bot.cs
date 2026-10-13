using System;
using System.Collections.Generic;

namespace AutoDuel
{
    /// <summary>
    /// Joueur automatique : prépare une équipe comme le ferait un humain (achats de pièces et de comportements,
    /// écriture des scripts, pactes). Sans dépendance à Unity. Chaque bot reçoit un style au hasard.
    /// </summary>
    public static class Bot
    {
        enum Style { Aggressive, Balanced, Defensive }

        class Draft
        {
            public PieceSetup Setup;
            public List<Rule> Rules = new List<Rule>();
            public List<bool> Extra = new List<bool>();   // true = règle facultative, retirée en premier si le budget manque

            public void Add(Rule rule, bool extra)
            {
                Rules.Add(rule);
                Extra.Add(extra);
            }
        }

        /// <summary>Prépare l'équipe : à appeler au début de la phase de préparation de chaque manche.</summary>
        public static void Prepare(MatchState match, List<PieceSetup> setups, BattleConfig cfg, Team team, Random rng)
        {
            int t = (int)team;
            var lib = match.Libraries[t];
            var style = (Style)((t + match.Round + rng.Next(3)) % 3);

            int budget = match.RuleBudget;
            int pieceCap = Math.Max(1, (budget - 2) / 3);   // jusqu'à 3 règles de base par pièce + 2 pour le roi

            // 1. Quelques pièces d'abord, pour ne pas arriver au combat avec un roi seul.
            int wanted = Math.Min(pieceCap, 2 + (match.Round - 1) / 2);
            while (CountPieces(setups, team) < wanted && BuyPiece(match, setups, cfg, team, style, rng)) { }

            // 2. Un ou deux comportements.
            int cardsToBuy = match.Round == 1 ? 1 : 2;
            for (int i = 0; i < cardsToBuy; i++) BuyCard(match, lib, t, style, rng);
            if (match.Round >= 2 && !lib.HasPact && rng.Next(4) == 0) BuyKind(match, lib, t, CardKind.Pact);

            // 3. Le reste de l'or part en pièces.
            while (CountPieces(setups, team) < pieceCap && BuyPiece(match, setups, cfg, team, style, rng)) { }

            // 4. Scripts de toute l'équipe.
            WriteScripts(setups, team, lib, style, rng, budget);

            // 5. Diplomatie : un seul voisin épargné, une fois sur deux.
            for (int o = 0; o < TeamExt.Count; o++) match.SetSpared(team, (Team)o, false);
            if (lib.HasPact && rng.Next(2) == 0)
            {
                int other = (t + 1 + rng.Next(TeamExt.Count - 1)) % TeamExt.Count;
                match.SetSpared(team, (Team)other, true);
            }
        }

        // ------------------------------------------------------------------ achats

        static int CountPieces(List<PieceSetup> setups, Team team)
        {
            int n = 0;
            foreach (var s in setups)
                if (s.Team == team && !s.IsKing) n++;
            return n;
        }

        static bool BuyPiece(MatchState match, List<PieceSetup> setups, BattleConfig cfg, Team team, Style style, Random rng)
        {
            int t = (int)team;
            Vec2 cell;
            if (!MatchRules.TryFindFreeCell(team, setups, cfg, out cell)) return false;

            var options = new List<ShopItem>();
            var weights = new List<int>();
            int total = 0;
            foreach (var item in MatchRules.Shop)
            {
                if (item.Cost > match.Gold[t]) continue;
                int w = 2;
                if (item.Stats == PieceLibrary.Knight) w = style == Style.Aggressive ? 4 : 2;
                else if (item.Stats == PieceLibrary.Tank) w = style == Style.Defensive ? 4 : 2;
                else if (item.Stats == PieceLibrary.Archer) w = 3;
                options.Add(item);
                weights.Add(w);
                total += w;
            }
            if (options.Count == 0) return false;

            int roll = rng.Next(total);
            int pick = 0;
            for (; pick < options.Count - 1; pick++)
            {
                if (roll < weights[pick]) break;
                roll -= weights[pick];
            }

            var chosen = options[pick];
            match.Gold[t] -= chosen.Cost;
            setups.Add(new PieceSetup { Team = team, Stats = chosen.Stats, Pos = cell, Script = chosen.NewScript() });
            return true;
        }

        static void BuyCard(MatchState match, RuleLibrary lib, int t, Style style, Random rng)
        {
            // Liste de souhaits selon le style ; on achète la première carte abordable que l'on n'a pas encore.
            ActionType[] actions;
            switch (style)
            {
                case Style.Aggressive:
                    actions = new[] { ActionType.AttackWeakest, ActionType.MoveToEnemyKing, ActionType.AttackLeader,
                                      ActionType.AttackStrongest, ActionType.AttackAggressor };
                    break;
                case Style.Defensive:
                    actions = new[] { ActionType.Flee, ActionType.GuardKing, ActionType.AttackAggressor,
                                      ActionType.AttackWeakest, ActionType.MoveToNearestAlly };
                    break;
                default:
                    actions = new[] { ActionType.AttackWeakest, ActionType.Flee, ActionType.GuardKing,
                                      ActionType.MoveToEnemyKing, ActionType.AttackAggressor };
                    break;
            }

            foreach (var action in actions)
            {
                var card = FindAction(action);
                if (card == null || lib.Owns(card) || card.Cost > match.Gold[t]) continue;
                match.Gold[t] -= card.Cost;
                lib.Unlock(card);

                // Les cartes d'action « Fuir » et « Protéger le roi » ne servent qu'avec leur condition.
                if (action == ActionType.Flee) BuyCondition(match, lib, t, ConditionType.HpBelowPercent);
                if (action == ActionType.GuardKing) BuyCondition(match, lib, t, ConditionType.KingThreatened);
                return;
            }
        }

        static void BuyCondition(MatchState match, RuleLibrary lib, int t, ConditionType type)
        {
            foreach (var card in RuleCatalog.Cards)
            {
                if (card.Kind != CardKind.Condition || card.Condition != type) continue;
                if (lib.Owns(card) || card.Cost > match.Gold[t]) return;
                match.Gold[t] -= card.Cost;
                lib.Unlock(card);
                return;
            }
        }

        static void BuyKind(MatchState match, RuleLibrary lib, int t, CardKind kind)
        {
            foreach (var card in RuleCatalog.Cards)
            {
                if (card.Kind != kind) continue;
                if (lib.Owns(card) || card.Cost > match.Gold[t]) return;
                match.Gold[t] -= card.Cost;
                lib.Unlock(card);
                return;
            }
        }

        static RuleCard FindAction(ActionType action)
        {
            foreach (var card in RuleCatalog.Cards)
                if (card.Kind == CardKind.Action && card.Action == action) return card;
            return null;
        }

        // ------------------------------------------------------------------ scripts

        static void WriteScripts(List<PieceSetup> setups, Team team, RuleLibrary lib, Style style, Random rng, int budget)
        {
            var drafts = new List<Draft>();
            foreach (var s in setups)
            {
                if (s.Team != team) continue;
                drafts.Add(Build(s, lib, style, rng));
            }

            // Respect des slots de chaque pièce, puis du budget de l'équipe : on retire d'abord les règles facultatives.
            foreach (var d in drafts)
            {
                int slots = MatchRules.MaxSlots(d.Setup);
                while (d.Rules.Count > slots && RemoveExtra(d)) { }
            }

            int total = 0;
            foreach (var d in drafts) total += d.Rules.Count;
            for (int i = drafts.Count - 1; i >= 0 && total > budget; i--)
            {
                while (total > budget && RemoveExtra(drafts[i])) total--;
            }

            foreach (var d in drafts)
            {
                var script = new PieceScript();
                foreach (var rule in d.Rules) script.Add(rule);
                d.Setup.Script = script;
            }
        }

        static bool RemoveExtra(Draft d)
        {
            for (int i = d.Rules.Count - 1; i >= 0; i--)
            {
                if (!d.Extra[i]) continue;
                d.Rules.RemoveAt(i);
                d.Extra.RemoveAt(i);
                return true;
            }
            return false;
        }

        static Draft Build(PieceSetup s, RuleLibrary lib, Style style, Random rng)
        {
            var d = new Draft { Setup = s };
            bool canFlee = lib.Has(ConditionType.HpBelowPercent) && lib.Has(ActionType.Flee);
            var attack = lib.Has(ActionType.AttackWeakest) ? ActionType.AttackWeakest : ActionType.AttackNearest;

            if (s.IsKing)
            {
                if (canFlee) d.Add(new Rule(ConditionType.HpBelowPercent, 40, ActionType.Flee), true);
                d.Add(new Rule(ConditionType.EnemyInRange, 0, attack), false);
                d.Add(new Rule(ConditionType.Always, 0, ActionType.Hold), false);
                return d;
            }

            bool tank = s.Stats == PieceLibrary.Tank;
            bool archer = s.Stats == PieceLibrary.Archer;

            // Règles facultatives, lues en premier.
            if (canFlee && !tank) d.Add(new Rule(ConditionType.HpBelowPercent, archer ? 50 : 30, ActionType.Flee), true);
            if (lib.Has(ConditionType.KingThreatened) && lib.Has(ActionType.GuardKing) && tank)
                d.Add(new Rule(ConditionType.KingThreatened, 0, ActionType.GuardKing), true);
            if (lib.Has(ActionType.AttackAggressor))
                d.Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackAggressor), true);
            if (lib.Has(ActionType.AttackLeader) && rng.Next(2) == 0)
                d.Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackLeader), true);

            // Règles de base.
            d.Add(new Rule(ConditionType.EnemyInRange, 0, attack), false);

            // Déplacement : on avance vers l'ennemi (ou vers son roi pour un style offensif). On ne se « suit » pas
            // entre alliés et on ne reste pas collé au roi, sinon tout le monde s'attend et il ne se passe plus rien.
            ActionType move = ActionType.MoveToNearestEnemy;
            if (style == Style.Aggressive && !archer && lib.Has(ActionType.MoveToEnemyKing))
                move = ActionType.MoveToEnemyKing;
            d.Add(new Rule(ConditionType.Always, 0, move), false);

            // Filet de sécurité (règle de base) : si ce déplacement est impossible, on avance quand même vers l'ennemi.
            if (move != ActionType.MoveToNearestEnemy)
                d.Add(new Rule(ConditionType.Always, 0, ActionType.MoveToNearestEnemy), false);

            return d;
        }
    }
}
