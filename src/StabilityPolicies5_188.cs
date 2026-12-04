// Directive #5.188 - pure decision helpers extracted from the live AutoClimb paths so the
// stability rules can be unit-tested offline (no Godot, no CombatManager, no run state).
//
// Every type in this file is deliberately dependency-free: LocalDuoHost / TurnCoordinator keep
// owning the engine bindings and simply delegate the "what should happen" decision here.

using System;
using System.Collections.Generic;

namespace AiTeammate
{
    /// <summary>
    /// #5.188 Task 2: generic "same option, same page, no progress" guard for event rooms.
    ///
    /// The live bug: EVENT.CRYSTAL_SPHERE kept its INITIAL options while its async chain waited on
    /// the divination minigame, so AutoClimb re-submitted option 1 for 237 consecutive ticks and
    /// the 90s watchdog had to abort the run. This guard compares the *pre-choice* page identity
    /// (event id + option keys + page description) across submissions. Three identical submits
    /// prove the page did not move, so the option is blacklisted for that page and the pick is
    /// forced onto a different, non-lethal (preferably Proceed) option.
    /// </summary>
    public sealed class EventLoopGuardState
    {
        public string Fingerprint = "";
        public int ChosenIndex = -1;
        public int RepeatCount = 0;
        public readonly HashSet<int> Blacklist = new HashSet<int>();
    }

    public static class EventLoopGuard
    {
        /// <summary>Identical submissions of one option on an unchanged page before it is banned.</summary>
        public const int BlacklistAfterRepeats = 3;

        public static string Fingerprint(int floor, string eventId, IList<string> optionKeys, string pageDescription)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(floor).Append('|').Append(eventId ?? "").Append('|').Append(optionKeys != null ? optionKeys.Count : 0);
            if (!string.IsNullOrEmpty(pageDescription))
            {
                // Option lists alone cannot distinguish two pages of the same event; without the
                // description a legitimate multi-page event would look frozen.
                sb.Append('|').Append(pageDescription.Length).Append('|').Append(pageDescription);
            }
            if (optionKeys != null)
            {
                for (int i = 0; i < optionKeys.Count; i++) sb.Append('|').Append(optionKeys[i] ?? "");
            }
            return sb.ToString();
        }

        public static int PickNonBlacklisted(EventLoopGuardState state, IList<int> validIndices, IList<bool> isProceed, IList<bool> willKill)
        {
            if (validIndices == null || validIndices.Count == 0) return -1;
            int bestProceed = -1;
            int bestSafe = -1;
            for (int i = 0; i < validIndices.Count; i++)
            {
                int idx = validIndices[i];
                if (idx < 0) continue;
                if (state != null && state.Blacklist.Contains(idx)) continue;
                bool proceed = isProceed != null && idx < isProceed.Count && isProceed[idx];
                bool lethal = willKill != null && idx < willKill.Count && willKill[idx];
                if (proceed && bestProceed < 0) bestProceed = idx;
                if (!lethal && bestSafe < 0) bestSafe = idx;
            }
            if (bestProceed >= 0) return bestProceed;
            if (bestSafe >= 0) return bestSafe;
            for (int i = 0; i < validIndices.Count; i++)
            {
                if (state == null || !state.Blacklist.Contains(validIndices[i])) return validIndices[i];
            }
            return -1;
        }

        /// <summary>
        /// Applies the guard to one decision. Returns the index to actually submit; <paramref name="reason"/>
        /// is "state_no_progress_rotate" when the guard overrode the chooser's pick.
        /// </summary>
        public static int Resolve(
            EventLoopGuardState state,
            string fingerprint,
            int chosenIndex,
            IList<int> validIndices,
            IList<bool> isProceed,
            IList<bool> willKill,
            out string reason,
            out bool blacklistedNow)
        {
            reason = null;
            blacklistedNow = false;
            if (state == null) return chosenIndex;

            int count = validIndices != null ? validIndices.Count : 0;
            if (!string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                state.Fingerprint = fingerprint ?? "";
                state.ChosenIndex = -1;
                state.RepeatCount = 0;
                state.Blacklist.Clear();
            }

            if (count > 1 && state.Blacklist.Contains(chosenIndex))
            {
                int alt = PickNonBlacklisted(state, validIndices, isProceed, willKill);
                if (alt >= 0 && alt != chosenIndex)
                {
                    chosenIndex = alt;
                    reason = "state_no_progress_rotate";
                }
            }

            if (state.ChosenIndex == chosenIndex)
            {
                state.RepeatCount++;
            }
            else
            {
                state.ChosenIndex = chosenIndex;
                state.RepeatCount = 1;
            }

            if (count > 1 && state.RepeatCount >= BlacklistAfterRepeats)
            {
                // Never ban the last selectable option: a fully blacklisted page would fall back
                // to the very option that is looping, which is worse than leaving one exit open.
                if (state.Blacklist.Count < count - 1 && state.Blacklist.Add(chosenIndex))
                {
                    blacklistedNow = true;
                    int alt = PickNonBlacklisted(state, validIndices, isProceed, willKill);
                    if (alt >= 0 && alt != chosenIndex)
                    {
                        chosenIndex = alt;
                        state.ChosenIndex = alt;
                        state.RepeatCount = 1;
                        reason = "state_no_progress_rotate";
                    }
                }
            }
            return chosenIndex;
        }
    }

    /// <summary>
    /// #5.188 Task 4: turn-advance policy. Extracted because both rules are pure boolean math that
    /// used to be buried in two 100-line engine methods, and both caused 90s false deadlocks.
    /// </summary>
    public struct StuckTurnSnapshot
    {
        public bool InProgress;
        public bool OverOrEnding;
        public bool PlayerActionsDisabled;
        public bool EndingPlayerTurnPhaseOne;
        public bool EndingPlayerTurnPhaseTwo;
        public bool EnemyTurnStarted;
        public bool PlayerSideActive;
        public bool PlayPhase;
        public bool P1Alive;
        public bool P1ReadyToEndTurn;
        public bool P1ActionExecuting;
        public bool P2PendingChoice;
        public bool QueueEmpty;
        public int P1QueueCount;
        public int P2QueueCount;
        public bool P1ChoiceScreenActive;
    }

    public static class TurnRecoveryPolicy
    {
        /// <summary>Frozen-board duration before the stale flag is cleared (well above any animation).</summary>
        public const double StuckActionsRecoverySeconds = 8.0;

        /// <summary>
        /// #5.188 Task 4(a): ForceEndTurnForPlayer2 must defer while P1 still owns a queued or
        /// executing PlayCardAction. Forcing the end mid-flight left
        /// CombatManager.PlayerActionsDisabled stuck true after P1's action completed.
        /// </summary>
        public static bool ShouldDeferForceEndForP1InFlight(bool p1Dead, int p1QueueCount, bool p1ActionExecuting)
        {
            if (p1Dead) return false;
            return p1QueueCount > 0 || p1ActionExecuting;
        }

        /// <summary>
        /// #5.188 Task 4(b): every precondition that makes clearing PlayerActionsDisabled safe.
        /// Any single false result means "not provably stuck" and the recovery must not fire.
        /// Split from the duration check so the live path can run the cheap gates first and only
        /// pay for the (log-emitting) choice-screen probe once they all passed.
        /// </summary>
        public static bool PreconditionsMet(StuckTurnSnapshot s)
        {
            if (!s.InProgress || s.OverOrEnding) return false;
            if (!s.PlayerActionsDisabled) return false;
            if (s.EndingPlayerTurnPhaseOne || s.EndingPlayerTurnPhaseTwo || s.EnemyTurnStarted) return false;
            if (!s.PlayerSideActive || !s.PlayPhase) return false;
            if (!s.P1Alive || s.P1ReadyToEndTurn) return false;
            if (s.P1ActionExecuting) return false;
            if (s.P2PendingChoice) return false;
            if (!s.QueueEmpty) return false;
            if (s.P1QueueCount > 0 || s.P2QueueCount > 0) return false;
            if (s.P1ChoiceScreenActive) return false;
            return true;
        }

        public static bool ShouldRecoverStuckActions(StuckTurnSnapshot s, double frozenSeconds)
        {
            return PreconditionsMet(s) && frozenSeconds >= StuckActionsRecoverySeconds;
        }

        /// <summary>
        /// Directive #5.238 Task 1: When P1 is dead (!P1Alive), surviving bots (P2/P3/P4) can still
        /// be wedged by a stale CombatManager.PlayerActionsDisabled == true. Allow recovery when
        /// P1 is dead AND at least one bot is alive and unready.
        /// </summary>
        public static bool ShouldRecoverStuckActionsAllowDeadP1(StuckTurnSnapshot s, double frozenSeconds, bool anyBotAliveUnready)
        {
            if (PreconditionsMet(s))
            {
                return frozenSeconds >= StuckActionsRecoverySeconds;
            }
            if (s.P1Alive || !anyBotAliveUnready) return false;
            if (!s.InProgress || s.OverOrEnding) return false;
            if (!s.PlayerActionsDisabled) return false;
            if (s.EndingPlayerTurnPhaseOne || s.EndingPlayerTurnPhaseTwo || s.EnemyTurnStarted) return false;
            if (!s.PlayerSideActive || !s.PlayPhase) return false;
            if (s.P1ActionExecuting || s.P2PendingChoice) return false;
            if (!s.QueueEmpty || s.P1QueueCount > 0 || s.P2QueueCount > 0) return false;
            return frozenSeconds >= StuckActionsRecoverySeconds;
        }
    }

    /// <summary>
    /// Directive #5.238 Task 1: Pure decision helper for PlayPhase empty-queue surviving-bot idle recovery.
    /// Triggers only after IdleRecoveryThresholdSeconds (12.0s) of zero progress while a bot is alive & unready.
    /// </summary>
    public static class SoloSurvivorIdleRecoveryPolicy5_238
    {
        public const double IdleRecoveryThresholdSeconds = 12.0;

        public static bool ShouldTriggerIdleRecovery(
            bool isPlayerSide,
            bool isPlayPhase,
            bool isQueueEmpty,
            bool hasAliveUnreadyBot,
            double idleSeconds)
        {
            if (!isPlayerSide || !isPlayPhase || !isQueueEmpty || !hasAliveUnreadyBot)
            {
                return false;
            }
            return idleSeconds >= IdleRecoveryThresholdSeconds;
        }

        public static string ResolveRecoveryAction(bool replanProducedPlayableStep)
        {
            return replanProducedPlayableStep ? "replan" : "force_endturn";
        }
    }

    /// <summary>
    /// #5.188 Task 3: ownership gate for releasing a P2 card reward. The live defect was a
    /// mis-attributed screen: the P2 "skip" flow tore down P1's live selection screen, whose
    /// _ExitTree then completed with TaskCanceledException and the reward was lost.
    /// </summary>
    public static class CardSkipPolicy
    {
        public static bool ShouldRefuseSkip(ulong p2NetId, ulong rewardOwnerNetId, bool ownerKnown, bool screenVerified)
        {
            if (p2NetId == 0) return true;                    // no P2 identity -> touch nothing
            if (!ownerKnown) return true;                     // unknown owner -> touch nothing
            if (rewardOwnerNetId != p2NetId) return true;      // someone else's reward
            if (!screenVerified) return true;                  // screen does not offer these cards
            return false;
        }
    }

    /// <summary>
    /// Directive #5.188 T4.5. Counts how many times the P2 driver re-enqueued an
    /// <c>EndPlayerTurnAction</c> for the *same* turn number. A healthy turn ends exactly once; a
    /// second/third attempt means the native rejected the action (turn-number mismatch inside
    /// <c>EndPlayerTurnAction.ExecuteAction</c> - it compares against
    /// <c>Player.PlayerCombatState.TurnNumber</c>) and the driver is about to spin. Live batch run 3
    /// (act 0, floor 7, 2026-11-22 17:42) produced 157 rejected actions in ~60s: every one logged
    /// "Ignoring end turn action. Current turn number: 5 action turn number: 4", and because each
    /// rejected action still *completed*, the postfix treated it as a settled turn and re-armed the
    /// driver. The guard turns that storm into a bounded retry plus a cool-off.
    /// </summary>
    public sealed class EndTurnRepeatGuard
    {
        private int _observedNumber = -1;
        private int _count;
        private readonly int _limit;

        public EndTurnRepeatGuard(int limit)
        {
            _limit = limit < 1 ? 1 : limit;
        }

        public int Limit { get { return _limit; } }
        public int Count { get { return _count; } }
        public int ObservedNumber { get { return _observedNumber; } }

        public void Observe(int turnNumber)
        {
            if (_observedNumber == turnNumber)
            {
                _count++;
            }
            else
            {
                _observedNumber = turnNumber;
                _count = 1;
            }
        }

        public bool ShouldBackOff(int turnNumber)
        {
            return _observedNumber == turnNumber && _count >= _limit;
        }

        /// <summary>Consume the streak: the driver may try again after the cool-off expires.</summary>
        public void ClearCount()
        {
            _count = 0;
        }

        /// <summary>Full reset - leaving combat must never poison the next battle's turn 1.</summary>
        public void Reset()
        {
            _observedNumber = -1;
            _count = 0;
        }
    }
}
