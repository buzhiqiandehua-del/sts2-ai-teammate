// Directive #5.191 Task 2 - same-turn Osty growth -> scaled payoff ordering.
//
// sts2.dll IL (tests/probe_5_191_osty_il.cs, read-only): OstyCmd.Summon calls
// CreatureCmd.GainMaxHp(amount) while the pet is alive, then CreatureCmd.Heal(pet, amount) in the
// same async chain. So a BODYGUARD(+5) / CLEANSE(+3) / INVOKE(+2) / REAPER_FORM(+20) played THIS
// turn raises BOTH Osty.CurrentHp and Osty.MaxHp before UNLEASH (6 + 1 x current HP) or PROTECTOR
// (10 + 1 x max HP) resolves. The beam previously cloned SimOstyHp only and fell back to the live
// MaxHp, so it scored "UNLEASH first" as if the summon had already happened.
//
// All helpers here are Godot-free / pure so the acceptance suite can prove the ordering property.

using System;

namespace AiTeammate
{
    public static class OstySequencePolicy5_191
    {
        /// <summary>Extra score per HP of Osty growth already banked when a scaled payoff is played.</summary>
        public const double ScoreBonusPerSummonedHp = 1.25;
        /// <summary>Guarantees a strict margin even when the damage term is saturated at its cap.</summary>
        public const double StrictOrderingMargin = 0.5;

        public static string Norm(string cardId)
        {
            return NecrobinderSemantics5_190.Norm(cardId);
        }

        /// <summary>Cards whose Summon DynamicVar grows an already living Osty this turn.</summary>
        public static bool IsOstyGrowthCard(string cardId)
        {
            switch (Norm(cardId))
            {
                case "BODYGUARD":
                case "CLEANSE":
                case "INVOKE":
                case "REAPER":
                case "REAPER_FORM":
                case "SUMMON_FORTH":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Cards whose damage reads the Osty HP the enabler just grew.</summary>
        public static bool IsHpScaledPayoff(string cardId)
        {
            OstyDamageScale5_190 scale = NecrobinderSemantics5_190.ScaleOf(cardId);
            return scale == OstyDamageScale5_190.OstyCurrentHp
                || scale == OstyDamageScale5_190.OstyMaxHp;
        }

        /// <summary>
        /// OstyCmd.Summon -> GainMaxHp + Heal: both current and max HP grow by the summon amount.
        /// </summary>
        public static void ApplyGrowth(int summon, ref int currentHp, ref int maxHp)
        {
            if (summon <= 0) return;
            currentHp += summon;
            maxHp = Math.Max(maxHp + summon, currentHp);
        }

        /// <summary>Extra damage a scaled payoff deals because growth happened first.</summary>
        public static int DamageGain(string payoffCardId, int extraDamage, int growthThisTurn)
        {
            if (!IsHpScaledPayoff(payoffCardId) || growthThisTurn <= 0) return 0;
            return Math.Max(1, extraDamage) * growthThisTurn;
        }

        /// <summary>
        /// Added to ScoreCombatCardPlay only when the sim proves growth already happened in this
        /// sequence. The reverse order has no growth in its sim, so the route is strictly worse.
        /// </summary>
        public static double PayoffScoreBonus(string payoffCardId, int extraDamage, int growthThisTurn)
        {
            int gain = DamageGain(payoffCardId, extraDamage, growthThisTurn);
            if (gain <= 0) return 0.0;
            return gain * ScoreBonusPerSummonedHp + StrictOrderingMargin;
        }

        /// <summary>PURE route total used by the tests to compare the two play orders.</summary>
        public static double RouteScore(double firstCardScore, double secondCardScore)
        {
            return firstCardScore + secondCardScore;
        }
    }
}
