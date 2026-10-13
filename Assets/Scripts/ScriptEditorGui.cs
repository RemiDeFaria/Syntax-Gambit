using System;
using UnityEngine;

namespace AutoDuel
{
    /// <summary>Copie indépendante d'un script (les règles sont des structs, donc copiées par valeur).</summary>
    public static class PieceScriptExt
    {
        public static PieceScript Clone(this PieceScript script)
        {
            var copy = new PieceScript();
            if (script != null) copy.Rules.AddRange(script.Rules);
            return copy;
        }
    }

    /// <summary>
    /// Éditeur de règles en IMGUI : aucun asset ni Canvas nécessaire.
    /// Un clic sur une valeur (condition, action) passe à la suivante parmi celles que l'équipe a débloquées.
    /// </summary>
    public static class ScriptEditorGui
    {
        const float RuleHeight = 62f;

        static GUIStyle _title, _label, _small, _valueLabel, _alert;

        static void EnsureStyles()
        {
            if (_title != null) return;
            _title = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold };
            _title.normal.textColor = Color.white;
            _label = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleLeft };
            _label.normal.textColor = Color.white;
            _small = new GUIStyle(GUI.skin.label) { fontSize = 11 };
            _small.normal.textColor = new Color(1f, 1f, 1f, 0.6f);
            _alert = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold };
            _alert.normal.textColor = new Color(1f, 0.4f, 0.4f);
            _valueLabel = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            _valueLabel.normal.textColor = new Color(1f, 0.84f, 0.3f);
        }

        /// <param name="budgetLeft">Règles que l'équipe peut encore ajouter (budget d'équipe).</param>
        /// <param name="slotsLeft">Règles que la pièce peut encore porter (slots).</param>
        /// <param name="library">Comportements débloqués par l'équipe de la pièce.</param>
        public static void Draw(Rect area, PieceScript script, int budgetLeft, int slotsLeft,
                                RuleLibrary library, ref Vector2 scroll, string title)
        {
            EnsureStyles();

            GUI.Box(area, GUIContent.none);
            GUI.Label(new Rect(area.x + 10f, area.y + 6f, area.width - 20f, 24f), title, _title);
            GUI.Label(new Rect(area.x + 10f, area.y + 28f, area.width - 20f, 18f),
                      "Lues de haut en bas. Clic = valeur suivante. Rouge ! = règle jamais exécutée.", _small);

            var rules = script.Rules;
            float listTop = area.y + 52f;
            float listHeight = area.height - 52f - 8f;
            float contentWidth = area.width - 24f;
            float contentHeight = rules.Count * RuleHeight + 44f;

            scroll = GUI.BeginScrollView(new Rect(area.x + 4f, listTop, area.width - 8f, listHeight),
                                         scroll, new Rect(0f, 0f, contentWidth, contentHeight));

            int remove = -1, moveUp = -1, moveDown = -1;

            for (int i = 0; i < rules.Count; i++)
            {
                float y = i * RuleHeight;
                var rule = rules[i];
                bool changed = false;

                // Une règle jamais exécutée (masquée par « ne rien faire » au-dessus, ou condition impossible) est teintée.
                bool dead = IsNeverRun(rules, i);
                var previousColor = GUI.color;
                if (dead) GUI.color = new Color(1f, 0.55f, 0.55f, 1f);
                GUI.Box(new Rect(2f, y, contentWidth - 4f, RuleHeight - 4f), GUIContent.none);
                GUI.color = previousColor;

                // Ligne 1 : SI [PAS] condition [paramètre]
                float x = 8f;
                if (dead) GUI.Label(new Rect(x, y + 4f, 26f, 24f), (i + 1) + "!", _alert);
                else GUI.Label(new Rect(x, y + 4f, 22f, 24f), (i + 1) + ".", _label);
                x += 24f;

                // « SI PAS » n'est disponible qu'une fois la carte d'inversion achetée.
                GUI.enabled = library.HasNot || rule.Condition.Not;
                if (GUI.Button(new Rect(x, y + 4f, 64f, 24f), rule.Condition.Not ? "SI PAS" : "SI"))
                {
                    rule.Condition.Not = !rule.Condition.Not;
                    changed = true;
                }
                GUI.enabled = true;
                x += 68f;

                if (GUI.Button(new Rect(x, y + 4f, 150f, 24f), ConditionName(rule.Condition.Type)))
                {
                    rule.Condition.Type = NextAllowed(rule.Condition.Type, t => library.Has(t));
                    rule.Condition.Param = DefaultParam(rule.Condition.Type);
                    changed = true;
                }
                x += 154f;

                if (HasParam(rule.Condition.Type))
                {
                    int step = ParamStep(rule.Condition.Type);
                    int min = ParamMin(rule.Condition.Type);
                    int max = ParamMax(rule.Condition.Type);

                    if (GUI.Button(new Rect(x, y + 4f, 22f, 24f), "-"))
                    {
                        rule.Condition.Param = Mathf.Clamp(rule.Condition.Param - step, min, max);
                        changed = true;
                    }
                    GUI.Label(new Rect(x + 22f, y + 4f, 40f, 24f), ParamText(rule.Condition), _valueLabel);
                    if (GUI.Button(new Rect(x + 62f, y + 4f, 22f, 24f), "+"))
                    {
                        rule.Condition.Param = Mathf.Clamp(rule.Condition.Param + step, min, max);
                        changed = true;
                    }
                }

                // Ligne 2 : ALORS action + boutons d'ordre / suppression
                x = 8f;
                GUI.Label(new Rect(x, y + 32f, 50f, 24f), "ALORS", _label);
                x += 54f;

                if (GUI.Button(new Rect(x, y + 32f, 220f, 24f), ActionName(rule.Action)))
                {
                    rule.Action = NextAllowed(rule.Action, a => library.Has(a));
                    changed = true;
                }
                x += 226f;

                GUI.enabled = i > 0;
                if (GUI.Button(new Rect(x, y + 32f, 28f, 24f), "^")) moveUp = i;
                GUI.enabled = i < rules.Count - 1;
                if (GUI.Button(new Rect(x + 30f, y + 32f, 28f, 24f), "v")) moveDown = i;
                GUI.enabled = true;
                if (GUI.Button(new Rect(x + 60f, y + 32f, 28f, 24f), "X")) remove = i;

                if (changed) rules[i] = rule;
            }

            // Ajout d'une règle : limité par les slots de la pièce et par le budget de l'équipe.
            bool canAdd = budgetLeft > 0 && slotsLeft > 0;
            string addLabel;
            if (slotsLeft <= 0) addLabel = "Slots pleins (achète un slot en boutique)";
            else if (budgetLeft <= 0) addLabel = "Budget de règles de l'équipe atteint";
            else addLabel = "+ Ajouter une règle  (" + slotsLeft + " slot" + (slotsLeft > 1 ? "s" : "") + " libre" + (slotsLeft > 1 ? "s" : "") + ")";

            GUI.enabled = canAdd;
            if (GUI.Button(new Rect(2f, rules.Count * RuleHeight + 6f, contentWidth - 4f, 30f), addLabel))
                rules.Add(new Rule(ConditionType.EnemyInRange, 0, ActionType.AttackNearest));
            GUI.enabled = true;

            GUI.EndScrollView();

            // Modifications structurelles appliquées après la boucle.
            if (remove >= 0) rules.RemoveAt(remove);
            else if (moveUp > 0) Swap(rules, moveUp, moveUp - 1);
            else if (moveDown >= 0 && moveDown < rules.Count - 1) Swap(rules, moveDown, moveDown + 1);
        }

        /// <summary>
        /// Vrai si la règle ne peut jamais s'exécuter : sa condition est impossible (« PAS toujours »),
        /// ou une règle au-dessus a la même condition (ou « toujours ») avec l'action « ne rien faire »,
        /// qui est toujours faisable et arrête donc la lecture.
        /// </summary>
        static bool IsNeverRun(System.Collections.Generic.List<Rule> rules, int index)
        {
            var me = rules[index].Condition;
            if (me.Type == ConditionType.Always && me.Not) return true;

            for (int j = 0; j < index; j++)
            {
                var r = rules[j];
                if (r.Action != ActionType.Hold) continue;
                var c = r.Condition;
                if (c.Type == ConditionType.Always && !c.Not) return true;
                if (c.Type == me.Type && c.Param == me.Param && c.Not == me.Not) return true;
            }
            return false;
        }

        static void Swap(System.Collections.Generic.List<Rule> list, int a, int b)
        {
            var tmp = list[a];
            list[a] = list[b];
            list[b] = tmp;
        }

        /// <summary>Valeur suivante de l'énumération parmi celles autorisées (reste inchangée si aucune ne l'est).</summary>
        static T NextAllowed<T>(T value, Func<T, bool> allowed) where T : struct
        {
            var all = (T[])Enum.GetValues(typeof(T));
            int index = Array.IndexOf(all, value);
            for (int i = 1; i <= all.Length; i++)
            {
                var candidate = all[(index + i) % all.Length];
                if (allowed(candidate)) return candidate;
            }
            return value;
        }

        // ------------------------------------------------------------------ paramètres des conditions

        static bool HasParam(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.HpBelowPercent:
                case ConditionType.AllyWithin:
                case ConditionType.EnemyKingWithin:
                case ConditionType.EnemiesNearAtLeast:
                case ConditionType.TimeAfter:
                    return true;
                default:
                    return false;
            }
        }

        static int DefaultParam(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.HpBelowPercent:    return 30;
                case ConditionType.AllyWithin:        return 2;
                case ConditionType.EnemyKingWithin:   return 3;
                case ConditionType.EnemiesNearAtLeast: return 2;
                case ConditionType.TimeAfter:         return 20;
                default:                              return 0;
            }
        }

        static int ParamStep(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.HpBelowPercent: return 10;
                case ConditionType.TimeAfter:      return 5;
                default:                           return 1;
            }
        }

        static int ParamMin(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.HpBelowPercent: return 10;
                case ConditionType.TimeAfter:      return 5;
                default:                           return 1;
            }
        }

        static int ParamMax(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.HpBelowPercent:   return 90;
                case ConditionType.TimeAfter:        return 60;
                case ConditionType.EnemiesNearAtLeast: return 6;
                default:                             return 8;
            }
        }

        static string ParamText(Condition c)
        {
            switch (c.Type)
            {
                case ConditionType.HpBelowPercent: return c.Param + "%";
                case ConditionType.TimeAfter:      return c.Param + " s";
                default:                           return c.Param.ToString();
            }
        }

        // ------------------------------------------------------------------ noms affichés

        static string ConditionName(ConditionType t)
        {
            switch (t)
            {
                case ConditionType.Always:             return "toujours";
                case ConditionType.EnemyInRange:       return "ennemi à portée";
                case ConditionType.HpBelowPercent:     return "mes PV sous";
                case ConditionType.AllyWithin:         return "allié à moins de";
                case ConditionType.EnemyKingWithin:    return "roi ennemi à moins de";
                case ConditionType.EnemiesNearAtLeast: return "ennemis proches >=";
                case ConditionType.KingThreatened:     return "mon roi est menacé";
                case ConditionType.TimeAfter:          return "après (durée du combat)";
                default:                               return t.ToString();
            }
        }

        static string ActionName(ActionType a)
        {
            switch (a)
            {
                case ActionType.AttackNearest:      return "attaquer le plus proche";
                case ActionType.AttackWeakest:      return "attaquer le plus faible";
                case ActionType.AttackStrongest:    return "attaquer le plus dangereux";
                case ActionType.MoveToNearestEnemy: return "avancer vers l'ennemi le plus proche";
                case ActionType.MoveToEnemyKing:    return "avancer vers le roi ennemi";
                case ActionType.GuardKing:          return "protéger mon roi";
                case ActionType.MoveToNearestAlly:  return "se regrouper avec un allié";
                case ActionType.AttackLeader:       return "attaquer l'équipe en tête";
                case ActionType.MoveToLeaderKing:   return "avancer vers le roi du leader";
                case ActionType.AttackAggressor:    return "riposter à qui a frappé mon roi";
                case ActionType.MoveToAggressor:    return "poursuivre qui a frappé mon roi";
                case ActionType.Flee:               return "fuir";
                case ActionType.Hold:               return "ne rien faire";
                default:                            return a.ToString();
            }
        }
    }
}
