// Directive #5.190 Task 3 - post-combat false-death guard.
//
// Symptom (#5.189 section 8.4, 2 of 20 headless runs): an Act-1 boss dies
// (`CHARACTER.REGENT has won against encounter ENCOUNTER.WATERFALL_GIANT_BOSS`), the reward screen
// is auto-resolved, the map screen is already up, and yet `RunState.CurrentRoom` is still the
// CombatRoom. `IsInCombat()` only checks "CombatManager has a state with players", which stays
// true in that window, so:
//   * OverlayStackPushPrefix suppresses P1's own NRewardsScreen ("overlay-suppressed"), and
//   * after 20s CRITICAL-lifeline calls ForceEndTurnForPlayer2 -> PlayerCmd.EndTurn on a combat
//     that already ended, which freezes the room for good.
//
// This policy separates "a CombatState exists" from "a fight is actually live" and defines when a
// safe post-combat recovery should run. Pure functions only.
using System;

namespace AiTeammate
{
    public static class PostCombatStallPolicy5_190
    {
        /// <summary>How long a resolved-but-still-CombatRoom state may linger before recovery.</summary>
        public const double RecoveryThresholdSeconds = 8.0;

        /// <summary>Never run the recovery more than once per window.</summary>
        public const double RecoveryCooldownSeconds = 12.0;

        /// <summary>
        /// A fight is LIVE only when the manager is in progress, has not started ending, nobody on
        /// our side is dead, and at least one enemy is still standing.
        /// </summary>
        public static bool IsCombatLive(bool cmExists, bool cmInProgress, bool cmOverOrEnding,
            bool allPlayersDead, int livingEnemies)
        {
            if (!cmExists) return false;
            if (!cmInProgress) return false;
            if (cmOverOrEnding) return false;
            if (allPlayersDead) return false;
            return livingEnemies > 0;
        }

        /// <summary>
        /// `PlayerCmd.EndTurn` is only legal against a live fight. Anything else must go through the
        /// reward / room-advance recovery path instead.
        /// </summary>
        public static bool ShouldForceEndTurn(bool cmExists, bool cmInProgress, bool cmOverOrEnding,
            bool allPlayersDead, int livingEnemies)
        {
            return IsCombatLive(cmExists, cmInProgress, cmOverOrEnding, allPlayersDead, livingEnemies);
        }

        /// <summary>
        /// Recover only when the room object is stale (still a CombatRoom) while the UI already
        /// moved on (map screen), the fight is not live, and the state has been stuck long enough.
        /// </summary>
        public static bool ShouldRecoverStaleRoom(bool roomIsCombatRoom, bool mapScreenVisible,
            bool combatLive, double secondsStuck, bool autoPilotActive)
        {
            if (!autoPilotActive) return false;       // never touch a human/remote session
            if (combatLive) return false;
            if (!roomIsCombatRoom) return false;
            if (!mapScreenVisible) return false;
            return secondsStuck >= RecoveryThresholdSeconds;
        }

        /// <summary>
        /// A sticky "post-combat but still in the combat room" state that has NOT reached the map
        /// screen yet: the reward gate is what has to be released, not the room.
        /// </summary>
        public static bool ShouldReleaseRewardGate(bool roomIsCombatRoom, bool combatLive,
            bool rewardGateActive, double secondsStuck)
        {
            if (combatLive) return false;
            if (!roomIsCombatRoom) return false;
            if (!rewardGateActive) return false;
            return secondsStuck >= RecoveryThresholdSeconds;
        }

        public static bool CooldownElapsed(double secondsSinceLastRecovery)
        {
            return secondsSinceLastRecovery >= RecoveryCooldownSeconds;
        }
    }
}
