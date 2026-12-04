// Directive #5.190 Task 2 - NECROBINDER (亡灵) ground truth, expressed as pure functions.
//
// Why this file exists: the Necrobinder is 0/38 on reaching Act 2 while every other class
// reaches it sometimes. The gap is not drafting (#5.189 already changed the draft side) - it is
// that the combat evaluator scores the class's three engines as if they were vanilla cards.
//
// Ground truth (sts2.dll read-only reflection + IL, tests/probe_5_190_necro.cs / probe_5_190_il*.cs):
//
//   * Osty is a real PET creature: `Player.Osty => PlayerCombatState.GetPet(...)`, and
//     `Player.IsOstyAlive => Osty != null && Osty.IsAlive`. It is a persistent damage sponge,
//     NOT a per-card summon - `Summon` adds HP to the existing body.
//
//   * UNLEASH is NOT a 6-damage attack. `CanonicalVars` registers
//        CalculationBaseVar(6)
//        ExtraDamageVar(1).FromOsty()
//        CalculatedDamageVar(...).FromOsty().WithMultiplier(card => Osty.IsAlive ? Osty.CurrentHp : 0)
//     i.e. damage = 6 + 1 x Osty CURRENT HP. `OnPlay` starts with `Osty.CheckMissingWithAnim` and
//     returns without attacking when the pet is gone.
//
//   * PROTECTOR = 10 + 1 x Osty MAX HP (its multiplier lambda reads `Creature.MaxHp`).
//
//   * SQUEEZE = 25 + 5 x (number of cards carrying the Osty tag, excluding itself).
//
//   * SOUL_STORM = 9 + 4 x (number of SOUL cards sitting in the ExhaustPile).
//
//   * RATTLE deals `OstyDamage` (7) per hit and its hit count is
//        1 + (CombatHistory entries whose Actor IS the Osty and HappenedThisTurn)
//     i.e. the third Osty attack in a turn makes Rattle hit 4 times.
//
//   * DOOM_POWER kills through `IsOwnerDoomed => !(CurrentHp > Amount)` - a strict
//     `CurrentHp <= Doom` comparison. BLOCK IS IGNORED, and the check runs at the end of the
//     enemy side turn (`BeforeSideTurnEnd`) / player side turn (`AfterSideTurnEnd`).
//
// Everything here is Godot-free so tests/run_test_5_190.py can drive it offline.
using System;

namespace AiTeammate
{
    public enum OstyDamageScale5_190
    {
        None = 0,
        OstyCurrentHp = 1,
        OstyMaxHp = 2,
        OstyTaggedCards = 3,
        SoulsExhausted = 4,
        OstyAttacksThisTurn = 5
    }

    public static class NecrobinderSemantics5_190
    {
        /// <summary>Cards whose damage is `CalculationBase + ExtraDamage x Osty/board scalar`.</summary>
        public static OstyDamageScale5_190 ScaleOf(string cardId)
        {
            string u = Norm(cardId);
            if (u == "UNLEASH") return OstyDamageScale5_190.OstyCurrentHp;
            if (u == "PROTECTOR") return OstyDamageScale5_190.OstyMaxHp;
            if (u == "SQUEEZE") return OstyDamageScale5_190.OstyTaggedCards;
            if (u == "SOUL_STORM") return OstyDamageScale5_190.SoulsExhausted;
            return OstyDamageScale5_190.None;
        }

        /// <summary>True when the card's damage is not the printed static number.</summary>
        public static bool IsScaled(string cardId)
        {
            return ScaleOf(cardId) != OstyDamageScale5_190.None;
        }

        /// <summary>
        /// Cards that early-return through `Osty.CheckMissingWithAnim` and therefore deal ZERO
        /// damage while the pet is gone (`ShouldGlowRedInternal => Player.IsOstyMissing`).
        /// </summary>
        public static bool DamageIsZeroWithoutOsty(string cardId)
        {
            string u = Norm(cardId);
            return u == "UNLEASH" || u == "PROTECTOR" || u == "SQUEEZE" || u == "RATTLE"
                || u == "FETCH" || u == "SNAP" || u == "POKE" || u == "HIGH_FIVE"
                || u == "FLATTEN" || u == "BONE_SHARDS" || u == "SIC_EM" || u == "RIGHT_HAND_HAND";
        }

        /// <summary>Rattle's hit count is banked off the Osty's own attacks this turn.</summary>
        public static bool HitsScaleWithOstyAttacks(string cardId)
        {
            return Norm(cardId) == "RATTLE";
        }

        public static int Multiplier(OstyDamageScale5_190 scale, int ostyCurrentHp, int ostyMaxHp,
            int ostyTaggedCards, int soulsExhausted)
        {
            switch (scale)
            {
                case OstyDamageScale5_190.OstyCurrentHp: return Math.Max(0, ostyCurrentHp);
                case OstyDamageScale5_190.OstyMaxHp: return Math.Max(0, ostyMaxHp);
                case OstyDamageScale5_190.OstyTaggedCards: return Math.Max(0, ostyTaggedCards);
                case OstyDamageScale5_190.SoulsExhausted: return Math.Max(0, soulsExhausted);
                default: return 0;
            }
        }

        /// <summary>
        /// The real damage of a scaled card. `calcBase` / `extra` come from the LIVE DynamicVars so
        /// upgrades are already baked in; this only supplies the multiplier the engine computes
        /// from the board.
        /// </summary>
        public static int ScaledDamage(string cardId, int calcBase, int extra, bool ostyAlive,
            int ostyCurrentHp, int ostyMaxHp, int ostyTaggedCards, int soulsExhausted)
        {
            OstyDamageScale5_190 scale = ScaleOf(cardId);
            if (scale == OstyDamageScale5_190.None)
            {
                return Math.Max(0, calcBase + extra * 0);
            }
            if (scale != OstyDamageScale5_190.SoulsExhausted && !ostyAlive
                && DamageIsZeroWithoutOsty(cardId))
            {
                return 0;
            }
            int mult = Multiplier(scale, ostyCurrentHp, ostyMaxHp, ostyTaggedCards, soulsExhausted);
            return Math.Max(0, calcBase + extra * mult);
        }

        /// <summary>`1 + Osty attacks already performed this turn` (Rattle).</summary>
        public static int RattleHits(int ostyAttacksThisTurn)
        {
            return 1 + Math.Max(0, ostyAttacksThisTurn);
        }

        /// <summary>
        /// A card counts toward Squeeze's "Osty tagged" multiplier. The engine reads
        /// `CardModel.Tags.Contains(CardTag 4)`; we reproduce the membership from the card ids the
        /// Necrobinder pool actually ships.
        /// </summary>
        public static bool IsOstyTaggedCard(string cardId)
        {
            string u = Norm(cardId);
            if (u.Length == 0) return false;
            switch (u)
            {
                case "UNLEASH": case "PROTECTOR": case "SQUEEZE": case "RATTLE": case "FETCH":
                case "SNAP": case "POKE": case "HIGH_FIVE": case "FLATTEN": case "BONE_SHARDS":
                case "SIC_EM": case "RIGHT_HAND_HAND": case "BODYGUARD": case "CLEANSE":
                case "LEGION_OF_BONE": case "REANIMATE": case "INVOKE": case "SPUR": case "DIRGE":
                case "AFTERLIFE": case "NECRO_MASTERY": case "PULL_AGGRO": case "CALCIFY":
                case "SACRIFICE": case "MINION_SACRIFICE":
                    return true;
                default:
                    return false;
            }
        }

        public static string Norm(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return "";
            string u = cardId.ToUpperInvariant();
            if (u.StartsWith("CARD.")) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u.Trim();
        }
    }

    /// <summary>
    /// DOOM lethal predicate. Mirrors `DoomPower.IsOwnerDoomed` exactly: the check is
    /// `!(CurrentHp > Amount)`, so Block does NOT save the target.
    /// </summary>
    public static class DoomLethal5_190
    {
        public static bool IsLethal(int targetCurrentHp, int doomOnTarget, int addedDoom)
        {
            if (targetCurrentHp <= 0) return true;
            return targetCurrentHp <= Math.Max(0, doomOnTarget) + Math.Max(0, addedDoom);
        }

        /// <summary>
        /// Doom kills at side-turn end, so a target that is already doomed dies before it can
        /// swing again. `IgnoreBlock` documents the IL contract for callers that used to add Block.
        /// </summary>
        public static bool IgnoresBlock()
        {
            return true;
        }

        /// <summary>Minimum Doom stacks that would kill a target right now (0 when unreachable).</summary>
        public static int DoomNeededToKill(int targetCurrentHp, int doomOnTarget)
        {
            int need = targetCurrentHp - Math.Max(0, doomOnTarget);
            return need <= 0 ? 0 : need;
        }
    }

    /// <summary>
    /// Soul (灵魂) bookkeeping. `CARD.SOUL` is a 0-cost Token Skill with the Exhaust keyword that
    /// draws 2, so every Soul played moves from the hand into the exhaust pile and feeds
    /// SOUL_STORM's multiplier.
    /// </summary>
    public static class SoulCycle5_190
    {
        public static bool IsSoulCard(string cardId)
        {
            return NecrobinderSemantics5_190.Norm(cardId) == "SOUL";
        }

        /// <summary>SOUL_STORM damage = 9 + 4 x souls in the exhaust pile (upgrade adds 2 per).</summary>
        public static int SoulStormDamage(int soulsInExhaust, int calcBase, int extra)
        {
            return Math.Max(0, calcBase + extra * Math.Max(0, soulsInExhaust));
        }
    }
}
