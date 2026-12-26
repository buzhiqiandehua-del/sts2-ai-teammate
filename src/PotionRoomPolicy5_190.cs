// Directive #5.190 Task 1 - Potion opportunity cost per ROOM TIER.
//
// Problem: the last 200 BattleTraces show 161 normal monster rooms drinking 66 potions
// (0.410 / room) while only 18 boss rooms drank 62 (3.444 / room) — the belt is being emptied
// on trash and then refilled by drops, so the AI reaches the Act-1 boss with whatever happened
// to drop. #5.169 already charged a flat belt-slot cost in the beam, but a Common potion's
// 52 points is small next to 20 damage x the damage weight, so a "free" 20 damage keep-on-rolling.
//
// This policy makes the ROOM TIER the dominant factor:
//   Normal : only three narrow windows may spend a potion (see NormalGate5_190)
//   Elite  : moderate retention, mid/low value potions are allowed for real damage reduction
//   Boss   : opportunity cost is ZERO - empty the belt
//
// Everything here is pure and Godot-free so `tests/run_test_5_190.py` can drive it offline.
using System;

namespace AiTeammate
{
    public enum PotionRoomKind5_190
    {
        Normal = 0,
        Elite = 1,
        Boss = 2
    }

    public enum PotionGateVerdict5_190
    {
        Allow = 0,
        Deny = 1
    }

    /// <summary>
    /// Why a normal-room potion was allowed. Kept as an enum so the log line and the tests share
    /// one vocabulary.
    /// </summary>
    public enum PotionNormalReason5_190
    {
        Denied = 0,
        LethalPrevention = 1,   // would die this turn without the potion
        MassiveHpSwing = 2,     // one potion clearly saves >= MassiveHpSwingThreshold net HP
        BeltFullValue = 3       // belt full + the potion still converts into real value now
    }

    public sealed class PotionGateInput5_190
    {
        public PotionRoomKind5_190 Room = PotionRoomKind5_190.Normal;
        public string PotionToken = "";
        public int ActorHp = 60;
        public int ActorMaxHp = 80;
        public int ActorBlock;
        public double TotalIncoming;
        public int EmptyPotionSlots = 2;
        public int LivingEnemies = 1;
        public int EnemyTotalEffectiveHp;
        public int PotionDamage;            // direct damage the potion deals (0 if none)
        public int PotionBlock;             // block / heal / damage-prevention the potion grants
        public bool PotionIsIntangible;
        public bool PotionIsRevive;
        public bool PotionKillsAllRemaining; // damage >= every remaining enemy's effective HP
        public bool PotionIsMetaOnly;        // FRUIT_JUICE / FOUL_POTION style: no combat effect
        public bool EnemySnowballThreatNextTurn; // scaling/summon threat even if unblocked == 0 this turn
        public bool IsBossApproach;          // Directive #5.239: last 3 floors before act Boss
        public bool GroundHasPotionDrop;     // true when swapping out of a full belt keeps value
        public bool PotionAllowsEliteSetup;  // Necrobinder summon/doom/tempo potions allowed in Elite setup turns
        public bool AllowFruitJuiceInCombat; // v1.5.0 Sprint 4: allow FRUIT_JUICE in safe 2P+ combat
        public int PartySize = 1;            // v1.6.0 PR-A1: 1 = 1P (legacy behavior unchanged), >= 2 = MP co-op
        public bool AnyAllyLethal;           // v1.6.0 PR-A1: true if any living teammate faces unblocked >= hp
        public double TeamHpRatio = 1.0;     // v1.6.0 PR-A1: sum(living hp) / sum(living maxHp)
        public double TeamUnblocked;         // v1.6.0 PR-A1: sum of unblocked incoming across living teammates
        public bool PotionIsEliteCombatValue;// v1.6.0 PR-A1: true for core scaling/buff/debuff/tempo combat potions
        public bool IsDecimillipedeHighPressure4P; // v1.6.2 PR-A4: relax 4P potion hold in high-pressure Decimillipede
    }

    public static class PotionRoomPolicy5_190
    {
        /// <summary>Net HP a single potion must save before a normal room may drink.</summary>
        public const int MassiveHpSwingThreshold = 20;

        /// <summary>Never spend a potion in a normal room while the projected loss is under this.</summary>
        public const double TrivialLossCeiling = 8.0;

        /// <summary>
        /// Belt-slot cost multipliers. Boss is 0.0 by directive ("机会成本归零"), normal is the
        /// punitive tier that makes a chip potion strictly worse than a card-only line.
        /// </summary>
        public static double OpportunityCostMultiplier(PotionRoomKind5_190 room)
        {
            if (room == PotionRoomKind5_190.Boss) return 0.0;
            if (room == PotionRoomKind5_190.Elite) return 0.60;
            return 2.60;
        }

        public static PotionRoomKind5_190 Resolve(bool isBossRoom, bool isEliteRoom)
        {
            if (isBossRoom) return PotionRoomKind5_190.Boss;
            if (isEliteRoom) return PotionRoomKind5_190.Elite;
            return PotionRoomKind5_190.Normal;
        }

        public static string Name(PotionRoomKind5_190 room)
        {
            if (room == PotionRoomKind5_190.Boss) return "boss";
            if (room == PotionRoomKind5_190.Elite) return "elite";
            return "normal";
        }

        /// <summary>Unblocked damage the actor is about to eat this turn.</summary>
        public static int UnblockedIncoming(PotionGateInput5_190 g)
        {
            if (g == null) return 0;
            int raw = (int)Math.Round(g.TotalIncoming);
            return Math.Max(0, raw - Math.Max(0, g.ActorBlock));
        }

        public static bool IsLethalNow(PotionGateInput5_190 g)
        {
            if (g == null) return false;
            int hp = Math.Max(0, g.ActorHp);
            return hp > 0 && UnblockedIncoming(g) >= hp;
        }

        /// <summary>
        /// How much of the incoming damage this potion actually removes. Block/heal is capped by
        /// the unblocked damage (healing for 20 when you only take 6 is worth 6), Intangible
        /// removes all of it, and a lethal-damage potion removes the whole next swing by killing.
        /// </summary>
        public static int PreventedHpLoss(PotionGateInput5_190 g)
        {
            if (g == null) return 0;
            int unblocked = UnblockedIncoming(g);
            if (g.PotionKillsAllRemaining) return unblocked;
            if (g.PotionIsIntangible) return unblocked;
            int gain = Math.Max(0, g.PotionBlock);
            return Math.Min(unblocked, gain);
        }

        /// <summary>True on final 3 floors approaching each Act Boss ([13..15], [28..30], [43..45]).</summary>
        public static bool ComputeIsBossApproach(int actIndex, int totalFloor, int floorInAct)
        {
            if (floorInAct >= 13 && floorInAct <= 15) return true;
            if ((totalFloor >= 13 && totalFloor <= 15)
                || (totalFloor >= 28 && totalFloor <= 30)
                || (totalFloor >= 43 && totalFloor <= 45))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Task 1 core: normal monster rooms may only drink inside the directive windows,
        /// and Boss-approach normal rooms lock potions unless lethal or full-belt swap.
        /// </summary>
        public static PotionNormalReason5_190 NormalGate(PotionGateInput5_190 g)
        {
            if (g == null) return PotionNormalReason5_190.Denied;
            if (g.PotionIsRevive) return PotionNormalReason5_190.Denied;
            if (g.AllowFruitJuiceInCombat && g.PotionToken == "FRUIT_JUICE" && !IsLethalNow(g))
            {
                return PotionNormalReason5_190.BeltFullValue;
            }
            if (g.PotionIsMetaOnly) return PotionNormalReason5_190.Denied;

            int unblocked = UnblockedIncoming(g);
            int hp = Math.Max(0, g.ActorHp);

            // 1. 防暴毙: without the potion this turn kills the actor.
            if (IsLethalNow(g)) return PotionNormalReason5_190.LethalPrevention;

            // v1.6.2 PR-A4: 4P high-pressure Decimillipede relaxes potion hold even if room is Normal/BossApproach.
            if (g.PartySize >= 2 && g.IsDecimillipedeHighPressure4P)
            {
                if (IsDecimillipedeTempoPotionToken(g.PotionToken)
                    || IsEliteCombatValueAllowedForMp(g)
                    || g.PotionBlock > 0
                    || g.PotionDamage > 0
                    || g.PotionIsIntangible)
                {
                    return PotionNormalReason5_190.BeltFullValue;
                }
            }

            // #5.239 Task 3.2: Boss-approach potion protection lock on last 3 normal floors before Boss.
            if (g.IsBossApproach)
            {
                if (g.PartySize >= 2)
                {
                    if (g.AnyAllyLethal) return PotionNormalReason5_190.LethalPrevention;
                    if (g.TeamHpRatio < 0.40 && g.TeamUnblocked >= 30.0) return PotionNormalReason5_190.MassiveHpSwing;
                }
                if (g.EmptyPotionSlots <= 0 && g.GroundHasPotionDrop)
                {
                    return PotionNormalReason5_190.BeltFullValue;
                }
                return PotionNormalReason5_190.Denied;
            }

            // 2. 挡巨额战损: the potion must actually remove >= 20 net HP, or kill the board so the
            //    next 20+ swing never lands.
            int prevented = PreventedHpLoss(g);
            if (prevented >= MassiveHpSwingThreshold) return PotionNormalReason5_190.MassiveHpSwing;
            if (g.PotionKillsAllRemaining && unblocked >= MassiveHpSwingThreshold && g.LivingEnemies > 0)
                return PotionNormalReason5_190.MassiveHpSwing;

            // 3. 满槽正收益: nothing to lose by spending, but avoid burning kill/damage potions on
            //    already-blocked low-HP cleanup unless the enemy clearly threatens a snowball next turn.
            if (g.EmptyPotionSlots <= 0)
            {
                bool blockedLowHpCleanup = unblocked <= 0
                    && g.EnemyTotalEffectiveHp > 0
                    && g.EnemyTotalEffectiveHp <= 20
                    && !g.EnemySnowballThreatNextTurn;
                if (blockedLowHpCleanup) return PotionNormalReason5_190.Denied;

                bool realValue = g.PotionKillsAllRemaining
                    || prevented >= 10
                    || (g.PotionDamage > 0 && g.EnemyTotalEffectiveHp > 0 && g.PotionDamage >= g.EnemyTotalEffectiveHp / 2);
                if (realValue) return PotionNormalReason5_190.BeltFullValue;
            }

            // Everything else: keep the potion. A chip-damage potion into a 40 HP monster with a
            // 9-point swing is exactly the waste this directive is about.
            return PotionNormalReason5_190.Denied;
        }

        public static bool IsEliteCombatValueAllowedForMp(PotionGateInput5_190 g)
        {
            if (g == null) return false;
            if (g.PotionIsRevive || g.PotionIsMetaOnly) return false;
            if (g.PotionIsEliteCombatValue) return true;
            if (string.IsNullOrEmpty(g.PotionToken)) return false;
            string tok = g.PotionToken.Trim().ToUpperInvariant();
            if (tok == "FAIRY_IN_A_BOTTLE" || tok == "FOUL_POTION" || tok == "GHOST_IN_A_JAR")
            {
                return false;
            }
            PotionEntry entry = PotionFullRegistry.GetById(tok);
            if (entry == null || entry.IsNonPlayable || entry.Usage == PotionUsageKind.Automatic)
            {
                return false;
            }
            if (entry.Category == PotionCategory.BossDefense
                || entry.Category == PotionCategory.BossScaling
                || entry.Category == PotionCategory.ComboRequiresHand
                || entry.Category == PotionCategory.Debuff
                || entry.Category == PotionCategory.ResourceTempo
                || entry.Category == PotionCategory.ClassMechanic)
            {
                return true;
            }
            if (entry.Category == PotionCategory.InstantBlock && g.TeamUnblocked >= 8.0)
            {
                return true;
            }
            return false;
        }

        /// <summary>Full three-tier verdict.</summary>
        public static PotionNormalReason5_190 Evaluate(PotionGateInput5_190 g)
        {
            if (g == null) return PotionNormalReason5_190.Denied;
            if (g.PotionIsRevive) return PotionNormalReason5_190.Denied;
            if (g.AllowFruitJuiceInCombat && g.PotionToken == "FRUIT_JUICE" && !IsLethalNow(g))
            {
                return PotionNormalReason5_190.BeltFullValue;
            }
            if (g.PotionIsMetaOnly) return PotionNormalReason5_190.Denied;
            if (g.Room == PotionRoomKind5_190.Boss) return PotionNormalReason5_190.BeltFullValue;
            if (g.Room == PotionRoomKind5_190.Elite)
            {
                // Elites keep a looser gate than trash, but NEVER burn a kill-all potion solely on
                // PotionKillsAllRemaining when the turn is already fully blocked / damage prevented < 8.
                int unblockedElite = UnblockedIncoming(g);
                int preventedElite = PreventedHpLoss(g);
                if (IsLethalNow(g)) return PotionNormalReason5_190.LethalPrevention;
                if (g.PartySize >= 2 && g.AnyAllyLethal) return PotionNormalReason5_190.LethalPrevention;
                if (preventedElite >= 8) return PotionNormalReason5_190.MassiveHpSwing;
                if (unblockedElite >= MassiveHpSwingThreshold && (g.PotionDamage > 0 || g.PotionKillsAllRemaining))
                    return PotionNormalReason5_190.MassiveHpSwing;
                if (g.PotionAllowsEliteSetup) return PotionNormalReason5_190.BeltFullValue;
                if (g.PartySize >= 2 && g.IsDecimillipedeHighPressure4P
                    && (IsDecimillipedeTempoPotionToken(g.PotionToken) || g.PotionBlock > 0 || g.PotionDamage > 0 || g.PotionIsIntangible))
                {
                    return PotionNormalReason5_190.BeltFullValue;
                }
                if (g.PartySize >= 2 && IsEliteCombatValueAllowedForMp(g)) return PotionNormalReason5_190.BeltFullValue;
                return PotionNormalReason5_190.Denied;
            }
            return NormalGate(g);
        }

        public static bool Allows(PotionGateInput5_190 g)
        {
            return Evaluate(g) != PotionNormalReason5_190.Denied;
        }

        public static double ComputeBossPotionScoreBoostPure(
            int partySize,
            bool isObserverOnly,
            bool isBossRoom,
            int actIndex,
            int roundNumber,
            string potionToken,
            double teamAvgHpRatio,
            double bossHpRatio,
            int unblockedDamage)
        {
            if (isObserverOnly || partySize < 2 || !isBossRoom) return 0.0;
            string tok = (potionToken ?? "").Trim().ToUpperInvariant();
            if (tok == "FAIRY_IN_A_BOTTLE" || tok.IndexOf("FAIRY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("FOUL_POTION", StringComparison.Ordinal) >= 0)
            {
                return 0.0;
            }

            bool isScalingOrUtility =
                tok.IndexOf("STRENGTH", StringComparison.Ordinal) >= 0
                || tok.IndexOf("DEXTERITY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("CULTIST", StringComparison.Ordinal) >= 0
                || tok.IndexOf("FOCUS", StringComparison.Ordinal) >= 0
                || tok.IndexOf("SPEED", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ENERGY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("DUPLICATION", StringComparison.Ordinal) >= 0
                || tok.IndexOf("LIQUID_MEMORIES", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ENTROPIC_BREW", StringComparison.Ordinal) >= 0
                || tok.IndexOf("DISTILLED_CHAOS", StringComparison.Ordinal) >= 0
                || tok.IndexOf("POWER", StringComparison.Ordinal) >= 0
                || tok.IndexOf("SKILL", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ATTACK", StringComparison.Ordinal) >= 0
                || tok.IndexOf("COLORLESS", StringComparison.Ordinal) >= 0
                || tok.IndexOf("CAPACITY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ESSENCE_OF_DARKNESS", StringComparison.Ordinal) >= 0
                || tok.IndexOf("SWIFT", StringComparison.Ordinal) >= 0
                || tok.IndexOf("GAMBLERS", StringComparison.Ordinal) >= 0
                || tok.IndexOf("REGEN", StringComparison.Ordinal) >= 0
                || tok.IndexOf("HEART_OF_IRON", StringComparison.Ordinal) >= 0
                || tok.IndexOf("FRUIT_JUICE", StringComparison.Ordinal) >= 0
                || tok.IndexOf("BLESSING", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ANCIENT", StringComparison.Ordinal) >= 0;

            if (actIndex >= 2)
            {
                if (isScalingOrUtility)
                {
                    return (roundNumber <= 4) ? 55.0 : 35.0;
                }
                return 35.0 + ((unblockedDamage > 0 || bossHpRatio < 0.40) ? 15.0 : 0.0);
            }

            if (actIndex == 1)
            {
                double boost = (isScalingOrUtility && roundNumber <= 3) ? 32.0 : 12.0;
                if (teamAvgHpRatio < 0.75 || roundNumber >= 4 || bossHpRatio < 0.35)
                {
                    boost += 28.0;
                }
                return boost;
            }

            return 0.0;
        }

        public static double ComputeBossPotionTerminalBonusPure(
            int partySize,
            bool isObserverOnly,
            bool isBossRoom,
            int actIndex,
            int roundNumber,
            int potionsUsedCount,
            double teamAvgHpRatio,
            double bossHpRatio,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty)
        {
            if (isObserverOnly || partySize < 2 || !isBossRoom || potionsUsedCount <= 0
                || lethalIncomingPenalty > 0.0 || (effectiveHp > 0.0 && netHpLoss >= effectiveHp))
            {
                return 0.0;
            }
            if (actIndex >= 2)
            {
                return Math.Min(22.0, potionsUsedCount * ((roundNumber <= 4) ? 12.0 : 8.0));
            }
            if (actIndex == 1)
            {
                bool urgent = (teamAvgHpRatio < 0.75 || roundNumber >= 4 || bossHpRatio < 0.35);
                return Math.Min(16.0, potionsUsedCount * (urgent ? 9.0 : 5.0));
            }
            return 0.0;
        }

        public static bool IsDecimillipedeTempoPotionToken(string potionToken)
        {
            if (string.IsNullOrEmpty(potionToken)) return false;
            string tok = potionToken.Trim().ToUpperInvariant();
            return tok == "ENERGY_POTION" || tok == "ATTACK_POTION" || tok == "SKILL_POTION" || tok == "SWIFT_POTION"
                || tok.IndexOf("ENERGY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("ATTACK_POTION", StringComparison.Ordinal) >= 0
                || tok.IndexOf("SKILL_POTION", StringComparison.Ordinal) >= 0
                || tok.IndexOf("SWIFT", StringComparison.Ordinal) >= 0;
        }

        public static bool IsDecimillipedeHighPressure4PPure(
            int partySize,
            bool isObserverOnly,
            bool hasDecimillipede,
            int attackingSegments,
            bool anySegmentRevivingOrRevived,
            double teamHpRatio,
            bool anyAllyLethal,
            double teamUnblocked,
            int actorUnblocked,
            int actorHp)
        {
            if (isObserverOnly || partySize < 2 || !hasDecimillipede) return false;
            if (anyAllyLethal) return true;
            if (anySegmentRevivingOrRevived) return true;
            if (teamHpRatio < 0.72) return true;
            if (actorHp > 0 && actorUnblocked >= actorHp * 0.40) return true;
            if (attackingSegments >= 2 && (teamUnblocked >= 25.0 || (actorHp > 0 && actorUnblocked >= actorHp * 0.25)))
            {
                return true;
            }
            return false;
        }

        public static double ComputeDecimillipedePotionBoostPure(
            int partySize,
            bool isObserverOnly,
            bool isDecimillipedeHighPressure,
            string potionToken,
            int unblockedDamage)
        {
            if (isObserverOnly || partySize < 2 || !isDecimillipedeHighPressure) return 0.0;
            string tok = (potionToken ?? "").Trim().ToUpperInvariant();
            if (tok == "FAIRY_IN_A_BOTTLE" || tok.IndexOf("FAIRY", StringComparison.Ordinal) >= 0
                || tok.IndexOf("FOUL_POTION", StringComparison.Ordinal) >= 0)
            {
                return 0.0;
            }
            if (IsDecimillipedeTempoPotionToken(tok))
            {
                return 32.0 + (unblockedDamage > 0 ? 8.0 : 0.0);
            }
            return 18.0 + (unblockedDamage > 0 ? 6.0 : 0.0);
        }

        public static string ReasonName(PotionNormalReason5_190 r)
        {
            switch (r)
            {
                case PotionNormalReason5_190.LethalPrevention: return "lethal-prevention";
                case PotionNormalReason5_190.MassiveHpSwing: return "massive-hp-swing";
                case PotionNormalReason5_190.BeltFullValue: return "belt-full-value";
                default: return "denied";
            }
        }
    }
}
