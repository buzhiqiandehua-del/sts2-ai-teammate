using System;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.197: SILENT draft synergy gates (Shiv/Discard/Poison) and Act-1
    /// attack-defense ratio rebalance. Pure unit-testable core + live RunState bridge.
    /// </summary>
    public static class SilentDraftPolicy5_197
    {
        public static string LastGateReason = "none";

        public static string Normalize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string u = raw.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u;
        }

        public static bool IsSilentActor(Player actor)
        {
            if (actor == null || actor.Character == null || actor.Character.Id == null) return false;
            string e = actor.Character.Id.Entry ?? "";
            return e.IndexOf("SILENT", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsShivGenerator(string u)
        {
            return u == "BLADE_DANCE" || u == "CLOAK_AND_DAGGER" || u == "HIDDEN_DAGGERS"
                || u == "LEADING_STRIKE" || u == "INFINITE_BLADES" || u == "STORM_OF_STEEL"
                || u == "UP_MY_SLEEVE" || u == "BLADE_OF_INK" || u == "BLADE_SYMPHONY"
                || u == "FAN_OF_KNIVES";
        }

        public static bool IsShivAmpPayoff(string u)
        {
            return u == "PHANTOM_BLADES" || u == "ACCURACY" || u == "FINISHER"
                || u == "AFTERIMAGE" || u == "KNIFE_TRAP" || u == "FLECHETTES";
        }

        public static bool IsActiveDiscardSource(string u)
        {
            return u == "SURVIVOR" || u == "ACROBATICS" || u == "DAGGER_THROW"
                || u == "PREPARED" || u == "CALCULATED_GAMBLE" || u == "TOOLS_OF_THE_TRADE"
                || u == "STORM_OF_STEEL" || u == "CONCENTRATE" || u == "UNTOUCHABLE";
        }

        public static bool IsStrictDiscardTriggeredCard(string u)
        {
            return u == "REFLEX" || u == "TACTICIAN";
        }

        public static bool IsPoisonSource(string u)
        {
            return u == "DEADLY_POISON" || u == "POISONED_STAB" || u == "BOUNCING_FLASK"
                || u == "SNAKEBITE" || u == "NOXIOUS_FUMES" || u == "ENVENOM"
                || u == "HAZE" || u == "OUTBREAK" || u == "BUBBLE_BUBBLE"
                || u == "CORROSIVE_WAVE" || u == "CONCOCT";
        }

        public static bool IsPoisonAmpPayoff(string u)
        {
            return u == "ACCELERANT" || u == "CATALYST" || u == "BUBBLE_BUBBLE";
        }

        public static bool IsPureDefenseSkill(string u)
        {
            return u == "BACKFLIP" || u == "DEFLECT" || u == "ESCAPE_PLAN"
                || u == "DODGE_AND_ROLL" || u == "PANIC_BUTTON" || u == "PIERCING_WAIL"
                || u == "BLUR" || u == "ANTICIPATE" || u == "FADE" || u == "MIRAGE";
        }

        public static bool IsNonBasicDamageCard(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            if (u == "STRIKE_SILENT" || u == "NEUTRALIZE" || u == "DEFEND_SILENT") return false;
            if (IsShivGenerator(u) || IsPoisonSource(u)) return true;
            return u == "PREDATOR" || u == "DAGGER_THROW" || u == "DAGGER_SPRAY"
                || u == "RICOCHET" || u == "SKEWER" || u == "DASH" || u == "POUNCE"
                || u == "BACKSTAB" || u == "ASSASSINATE" || u == "PINPOINT"
                || u == "PRECISE_CUT" || u == "ECHOING_SLASH" || u == "FLICK_FLACK"
                || u == "SLICE" || u == "SUCKER_PUNCH" || u == "STRANGLE"
                || u == "MURDER" || u == "THE_HUNT" || u == "EVISCERATE"
                || u == "SNEAKY_STRIKE" || u == "MEMENTO_MORI" || u == "FINISHER";
        }

        public static double EvaluateSilentDraftAdjustment(
            string candId,
            int actIndex,
            int floor,
            int shivGenCount,
            int activeDiscardCount,
            int poisonSourceCount,
            int nonBasicDmgCount,
            int pureDefSkillCount,
            out string gateReason)
        {
            gateReason = "none";
            string u = Normalize(candId);
            if (string.IsNullOrEmpty(u)) return 0.0;

            double adj = 0.0;

            // 1. Air-synergy hard gates
            if (IsShivAmpPayoff(u))
            {
                if (shivGenCount == 0)
                {
                    adj -= 32.0;
                    gateReason = "no_shiv_source";
                }
                else
                {
                    adj += 6.0 + Math.Min(10.0, shivGenCount * 3.5);
                    gateReason = "shiv_synergy";
                }
            }

            if (IsStrictDiscardTriggeredCard(u))
            {
                if (activeDiscardCount < 2)
                {
                    adj -= 38.0;
                    gateReason = "low_discard_source";
                }
                else if (activeDiscardCount >= 3)
                {
                    adj += 10.0 + Math.Min(8.0, (activeDiscardCount - 2) * 3.0);
                    gateReason = "discard_synergy";
                }
            }

            if (IsPoisonAmpPayoff(u))
            {
                if (poisonSourceCount == 0)
                {
                    adj -= 30.0;
                    gateReason = "no_poison_source";
                }
                else if (poisonSourceCount >= 2)
                {
                    adj += 10.0 + Math.Min(8.0, poisonSourceCount * 2.5);
                    gateReason = "poison_synergy";
                }
            }

            // 2. Act-1 (act == 0 && floor <= 15) attack vs defense ratio rebalance
            if (actIndex == 0 && floor <= 15)
            {
                if (nonBasicDmgCount < 3)
                {
                    if (IsNonBasicDamageCard(u))
                    {
                        double boost = (nonBasicDmgCount == 0) ? 20.0 : (nonBasicDmgCount == 1 ? 17.0 : 14.0);
                        adj += boost;
                        if (gateReason == "none") gateReason = "act1_need_dmg";
                    }
                    else if (IsPureDefenseSkill(u) && pureDefSkillCount >= 2)
                    {
                        adj -= 14.0;
                        if (gateReason == "none") gateReason = "act1_def_cap";
                    }
                }
            }

            return adj;
        }

        public static double EvaluateLive(CardModel card, Player actor, RunState runState)
        {
            LastGateReason = "none";
            if (card == null || card.Id == null || actor == null) return 0.0;
            if (!IsSilentActor(actor)) return 0.0;

            int shivGen = 0, discSrc = 0, poisonSrc = 0, nonBasicDmg = 0, pureDef = 0;
            try
            {
                if (actor.Deck != null && actor.Deck.Cards != null)
                {
                    for (int i = 0; i < actor.Deck.Cards.Count; i++)
                    {
                        var dc = actor.Deck.Cards[i];
                        if (dc == null || dc.Id == null) continue;
                        string du = Normalize(dc.Id.Entry);
                        if (IsShivGenerator(du)) shivGen++;
                        if (IsActiveDiscardSource(du)) discSrc++;
                        if (IsPoisonSource(du)) poisonSrc++;
                        if (IsNonBasicDamageCard(du)) nonBasicDmg++;
                        if (IsPureDefenseSkill(du)) pureDef++;
                    }
                }
            }
            catch { }

            int actIdx = 0, floor = 1;
            try
            {
                if (runState != null)
                {
                    actIdx = runState.CurrentActIndex;
                    floor = runState.TotalFloor;
                }
            }
            catch { }

            string reason;
            double adj = EvaluateSilentDraftAdjustment(
                card.Id.Entry, actIdx, floor,
                shivGen, discSrc, poisonSrc, nonBasicDmg, pureDef, out reason);
            LastGateReason = reason;
            return adj;
        }
    }
}
