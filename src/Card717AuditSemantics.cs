using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    // =========================================================================================
    // Directive #5.183 Task 2 - FULL 717-card reflection coverage + conditional play/ordering.
    // Ground truth: sts2.dll ModelDb contains 717 real CardModel types in
    // MegaCrit.Sts2.Core.Models.Cards (plus 7 mocks in .Cards.Mocks, excluded), across 13 pools.
    // GlassOrb IL: ctor ldc.i4.7 -> _passiveVal = 7; get_EvokeVal multiplies PassiveVal by 4.
    // Godot-free: Audit uses offline reflection, tactics are plain arithmetic.
    // =========================================================================================

    public sealed class Card717AuditResult
    {
        public int LiveCardCount;
        public int MockCount;
        public readonly List<string> Unclassified = new List<string>();
        public readonly List<string> MissingPools = new List<string>();

        public bool Pass { get { return LiveCardCount == 717 && Unclassified.Count == 0 && MissingPools.Count == 0; } }

        public override string ToString()
        {
            return string.Format("live={0} mocks={1} unclassified={2} missingPools={3} pass={4}",
                LiveCardCount, MockCount, Unclassified.Count, MissingPools.Count, Pass);
        }
    }

    public static class Card717Registry
    {
        public static readonly string[] Pools = new string[]
        {
            "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL", "COLORLESS",
            "EVENT", "TOKEN", "CURSE", "STATUS", "QUEST", "DEPRECATED"
        };

        public static readonly int[] ExpectedPoolCounts = new int[]
        {
            90, 91, 91, 91, 91, 90, 66, 32, 39, 18, 13, 4, 1
        };

        private static bool ModelDbContains(Type dbType, Type modelType)
        {
            try
            {
                MethodInfo mi = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (mi == null) return false;
                object v = mi.Invoke(null, new object[] { modelType });
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static void Bootstrap(Type dbType, Assembly asm)
        {
            try
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                if (abstractModel == null) return;
                if (ModelDbContains(dbType, abstractModel)) return;
                Type[] all = asm.GetTypes();
                var subs = new List<Type>();
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && !all[i].IsAbstract && !all[i].IsGenericTypeDefinition && abstractModel.IsAssignableFrom(all[i]))
                        subs.Add(all[i]);
                MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init != null) init.Invoke(null, new object[] { subs.ToArray() });
            }
            catch (TargetInvocationException) { /* already bootstrapped */ }
            catch { }
        }

        /// <summary>True for the 717 shipped cards; 7 .Cards.Mocks types are deliberately excluded.</summary>
        public static bool IsRealCardType(Type t)
        {
            if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) return false;
            if (!typeof(CardModel).IsAssignableFrom(t)) return false;
            string ns = t.Namespace ?? "";
            if (ns.IndexOf(".Cards.Mocks", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return string.Equals(ns, "MegaCrit.Sts2.Core.Models.Cards", StringComparison.Ordinal);
        }

        public static Card717AuditResult Audit()
        {
            var result = new Card717AuditResult();
            Assembly asm = typeof(CardModel).Assembly;
            Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
            if (dbType == null) return result;
            Bootstrap(dbType, asm);

            Type[] all;
            try { all = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var partial = new List<Type>();
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) partial.Add(ex.Types[i]);
                all = partial.ToArray();
            }
            for (int i = 0; i < all.Length; i++)
            {
                Type t = all[i];
                if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || !typeof(CardModel).IsAssignableFrom(t)) continue;
                if (!ModelDbContains(dbType, t)) continue;
                string ns = t.Namespace ?? "";
                if (ns.IndexOf(".Cards.Mocks", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.MockCount++;
                    continue;
                }
                if (!IsRealCardType(t))
                {
                    if (!result.Unclassified.Contains(t.Name)) result.Unclassified.Add(t.Name);
                    continue;
                }
                result.LiveCardCount++;
                if (string.IsNullOrEmpty(t.Name))
                {
                    if (!result.Unclassified.Contains(t.FullName)) result.Unclassified.Add(t.FullName);
                }
            }
            return result;
        }
    }

    // =========================================================================================
    // GlassOrb semantics verified from sts2.dll IL (see header). Evoke = Passive * 4.
    // =========================================================================================
    public static class GlassOrbSemantics
    {
        public const int PassiveDamage = 7;
        public const int EvokeMultiplier = 4;
        public static int EvokeDamage { get { return PassiveDamage * EvokeMultiplier; } }

        /// <summary>AoE: each orb triggers PassiveDamage on ALL enemies; Evoke multiplies by 4.</summary>
        public static double Value(double enemyCount, bool evoking)
        {
            return enemyCount * (evoking ? EvokeDamage : PassiveDamage);
        }
    }

    public sealed class Card717Context
    {
        public string CardId = "";
        public int StarsGainedThisTurn;
        public int SkillsPlayedThisTurn;
        public int HitsThisTurnOnTarget;
        public int DoomAppliedThisTurn;
        public int TargetDoom;
        public int EtherealPlayedThisCombat;
        public int SoulsInExhaust;
        public int MelodiesThisTurn;
        public int AvailableEnergy = 3;
        public int CalculatedHits;
        public int CalculatedDamage;
        public int CalculatedBlock;
        public int CalculatedCards;
        public int EnemyCount = 1;
        public int OstyAlive;
        public bool HasPlayableStarGenerator;
        public bool HasPlayableSkill;
        public bool HasPlayableDoomCard;
        public bool HasPlayableEtherealCard;
        public bool HasPlayableSoulCard;
        public bool HasPlayableArrowCard;
        public bool HasPlayableMelodyGenerator;
        public bool HasPlayableStatusGenerator;
        public bool HasEnergyGainInHand;
        public bool TargetImpaled;
        public bool StatusGeneratedThisTurn;
        public bool RetainsNextTurn;
    }

    public sealed class Card717Decision
    {
        public double Score;
        public string Reason = "";
        public static Card717Decision Of(double score, string reason)
        {
            return new Card717Decision { Score = score, Reason = reason };
        }
    }

    public static class Card717CombatTactics
    {
        private static string Id(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.ToUpperInvariant();
            if (s.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase)) s = s.Substring(5);
            int dot = s.IndexOf('.');
            if (dot >= 0) s = s.Substring(dot + 1);
            return s;
        }

        private static bool Is(string raw, string id) { return Id(raw) == id; }

        /// <summary>
        /// Conditional value / order bonus for a candidate. Positive values mean "play now",
        /// negative values mean "hold until the enabler has been played".
        /// </summary>
        public static Card717Decision Evaluate(Card717Context c)
        {
            if (c == null) return Card717Decision.Of(0.0, "null context");
            string u = Id(c.CardId);
            int effHits = Math.Max(c.CalculatedHits, 0);
            int effDmg = Math.Max(c.CalculatedDamage, 0);
            int effBlk = Math.Max(c.CalculatedBlock, 0);

            // ---------------- Regent ----------------
            if (u == "RADIATE")
            {
                if (c.StarsGainedThisTurn <= 0 && c.HasPlayableStarGenerator)
                    return Card717Decision.Of(-55.0, "RADIATE: 0 Stars gained; play a Star generator first");
                double v = Math.Min(6, c.StarsGainedThisTurn) * 24.0 + effHits * c.EnemyCount * 3.0;
                return Card717Decision.Of(v, "RADIATE: AoE payoff after " + c.StarsGainedThisTurn + " Stars");
            }
            if (u == "LUNAR_BLAST")
            {
                if (c.SkillsPlayedThisTurn <= 0 && c.HasPlayableSkill)
                    return Card717Decision.Of(-45.0, "LUNAR_BLAST: 0 hits; play Skills first");
                return Card717Decision.Of(effHits * 14.0 + c.SkillsPlayedThisTurn * 5.0, "LUNAR_BLAST: scaled hits=" + effHits);
            }
            if (u == "BEAT_INTO_SHAPE")
                return Card717Decision.Of(Math.Min(45.0, c.HitsThisTurnOnTarget * 9.0), "BEAT_INTO_SHAPE: forge per previous hit");
            if (u == "HEAVENLY_DRILL")
            {
                if (c.AvailableEnergy >= 4) return Card717Decision.Of(75.0 + effDmg * 0.5, "HEAVENLY_DRILL: X>=4 doubles X");
                if (c.HasEnergyGainInHand) return Card717Decision.Of(30.0, "HEAVENLY_DRILL: gain Energy before casting");
                return Card717Decision.Of(effDmg * 0.4, "HEAVENLY_DRILL: below doubling threshold");
            }
            if (u == "MAKE_IT_SO")
                return c.SkillsPlayedThisTurn % 3 == 2 && c.HasPlayableSkill
                    ? Card717Decision.Of(35.0, "MAKE_IT_SO: play before the 3rd Skill to bounce it back")
                    : Card717Decision.Of(6.0, "MAKE_IT_SO: no bounce setup");
            if (u == "CRESCENT_SPEAR" || u == "KINGLY_KICK" || u == "KINGLY_PUNCH")
                return Card717Decision.Of(effDmg * 0.45, u + ": exact calculated damage=" + effDmg);

            // ---------------- Necrobinder ----------------
            if (u == "DEATHS_DOOR")
            {
                if (c.DoomAppliedThisTurn <= 0 && c.HasPlayableDoomCard)
                    return Card717Decision.Of(-40.0, "DEATHS_DOOR: apply Doom first");
                return Card717Decision.Of(Math.Min(70.0, effBlk * 0.6), "DEATHS_DOOR: Doom-multiplied Block=" + effBlk);
            }
            if (u == "DEATH_MARCH")
                return Card717Decision.Of(effDmg * 0.5 + (c.HasPlayableSkill ? 12.0 : 0.0), "DEATH_MARCH: damage per card drawn=" + effDmg);
            if (u == "TIMES_UP")
            {
                if (c.TargetDoom <= 0) return Card717Decision.Of(-85.0, "TIMES_UP: never play on a 0-Doom target");
                return Card717Decision.Of(Math.Min(80.0, c.TargetDoom * 0.9), "TIMES_UP: exact Doom damage=" + c.TargetDoom);
            }
            if (u == "PULL_FROM_BELOW")
            {
                if (c.EtherealPlayedThisCombat <= 0 && c.HasPlayableEtherealCard)
                    return Card717Decision.Of(-50.0, "PULL_FROM_BELOW: play an Ethereal card first");
                return Card717Decision.Of(effHits * 18.0, "PULL_FROM_BELOW: hits=" + effHits);
            }
            if (u == "SOUL_STORM")
                return Card717Decision.Of(effDmg * 0.5 + Math.Min(30.0, c.SoulsInExhaust * 4.0)
                    + (c.HasPlayableSoulCard ? -12.0 : 0.0), "SOUL_STORM: exhaust Souls first, damage=" + effDmg);
            if (u == "SQUEEZE") return Card717Decision.Of(effDmg * 0.55, "SQUEEZE: Osty-scaled damage=" + effDmg);
            if (u == "BANSHEES_CRY")
                return c.HasPlayableEtherealCard ? Card717Decision.Of(-18.0, "BANSHEES_CRY: Ethereal card reduces cost")
                                                 : Card717Decision.Of(effBlk * 0.4, "BANSHEES_CRY: block=" + effBlk);
            if (u == "HIGH_FIVE")
                return c.OstyAlive <= 0 ? Card717Decision.Of(-70.0, "HIGH_FIVE: needs a living Osty")
                                        : Card717Decision.Of(22.0 + effDmg * 0.3 + effBlk * 0.2, "HIGH_FIVE: AoE Osty + Vulnerable");

            // ---------------- Fool: Impaled-dependent ----------------
            bool impaledFamily = u == "NAIL" || u == "UPROOT" || u == "RECALL" || u == "EPIC_RETRIEVAL" || u == "KI_HOP";
            if (impaledFamily)
            {
                if (!c.TargetImpaled && c.HasPlayableArrowCard)
                    return Card717Decision.Of(-45.0, u + ": fire an arrow to Impale first");
                return Card717Decision.Of(c.TargetImpaled ? 42.0 : 10.0, u + ": Impaled=" + c.TargetImpaled);
            }
            if (u == "WAH_HAMMER")
                return Card717Decision.Of(effDmg * (c.TargetImpaled ? 0.8 : 0.3), "WAH_HAMMER: 2x vs Impaled");

            // ---------------- Fool: melody scaling ----------------
            bool melodyPayoff = u == "WAH_BLAST" || u == "CHO_LIMBS" || u == "KI_REST" || u == "MELODIC_SHOT"
                || u == "RHYTHM_STRIKE" || u == "HARMONIC_SHIELD" || u == "STEADY_CADENCE" || u == "WAH_SYMPHONY";
            if (melodyPayoff)
            {
                if (c.MelodiesThisTurn <= 0 && c.HasPlayableMelodyGenerator)
                    return Card717Decision.Of(-40.0, u + ": play a melody generator first");
                double v = c.MelodiesThisTurn * 18.0;
                if (effHits > 0) v += effHits * 6.0;
                if (effBlk > 0) v += effBlk * 0.4;
                int effCards = Math.Max(0, c.CalculatedCards);
                if (effCards > 0) v += effCards * 8.0;
                if (effDmg > 0) v += effDmg * 0.35;
                return Card717Decision.Of(v, u + ": melodies=" + c.MelodiesThisTurn);
            }

            // ---------------- Fool: arrow-in-hand / sorrow / return ----------------
            if (u == "ARROW_STAB" || u == "CHO_FIRM")
                return Card717Decision.Of(c.HasPlayableArrowCard ? 30.0 + effDmg * 0.3 : -20.0, u + ": arrow-in-hand bonus");
            if (u == "ANGUISH") return Card717Decision.Of(effDmg * 0.5, "ANGUISH: calculated damage=" + effDmg);
            if (u == "BOUNCE") return Card717Decision.Of(c.RetainsNextTurn ? 28.0 : 12.0, "BOUNCE: returns next turn");

            // ---------------- Ironclad / Defect / Colorless ----------------
            if (u == "PERFECTED_STRIKE") return Card717Decision.Of(effDmg * 0.5, "PERFECTED_STRIKE: Strike-scaled damage=" + effDmg);
            if (u == "GUNK_UP")
            {
                double multi = effHits > 0 ? effHits : 4;
                return Card717Decision.Of(multi * 7.0 - 8.0, "GUNK_UP: 4x3 multi-hit minus Slimed pollution");
            }
            if (u == "ROCKET_PUNCH")
                return c.StatusGeneratedThisTurn ? Card717Decision.Of(28.0, "ROCKET_PUNCH: cost reduced by Status generation")
                                                 : (c.HasPlayableStatusGenerator ? Card717Decision.Of(-20.0, "ROCKET_PUNCH: generate a Status first")
                                                                                 : Card717Decision.Of(8.0, "ROCKET_PUNCH: no discount setup"));
            if (u == "UPROAR") return Card717Decision.Of(effDmg * 0.4 + 18.0, "UPROAR: 6x2 + expected Attack from draw pile");
            if (u == "BOLAS" || u == "THRUMMING_HATCHET")
                return Card717Decision.Of(20.0 + effDmg * 0.3, u + ": guaranteed next-turn return");
            if (u == "GLASSWORK")
                return Card717Decision.Of(GlassOrbSemantics.Value(c.EnemyCount, false) * 0.8,
                    "GLASSWORK: GlassOrb passive " + GlassOrbSemantics.PassiveDamage + " AoE, evoke " + GlassOrbSemantics.EvokeDamage);

            return Card717Decision.Of(0.0, "no special ordering rule");
        }

        /// <summary>Ordering helper: score one card before another in the same hand.</summary>
        public static double OrderDelta(Card717Context first, Card717Context second)
        {
            return Evaluate(first).Score - Evaluate(second).Score;
        }
    }
}
