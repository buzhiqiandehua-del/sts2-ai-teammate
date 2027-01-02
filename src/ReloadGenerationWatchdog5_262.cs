using System;
using System.Threading;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.262 Task 2:
    /// Universal Quick-SL / save-reload resilience via object-identity + RoundNumber regression tracking.
    /// Zero hardcoding of third-party SL mods: detects any in-place RunState / CurrentRoom / CombatState
    /// replacement (including same-floor reloads) or RoundNumber regression, atomically bumps monotonic
    /// generation counters, purges stale transient caches / fuses / locks, aborts stale async work via
    /// generation tokens, and rebinds virtual bot proxies to the new RunState.Players.
    /// </summary>
    public static class ReloadGenerationWatchdog5_262
    {
        private static readonly object _sync = new object();
        private static WeakReference _lastRunRef;
        private static WeakReference _lastRoomRef;
        private static WeakReference _lastCombatRef;
        private static int _lastCombatRound = -1;

        private static int _runGen = 1;
        private static int _roomGen = 1;
        private static int _combatGen = 1;
        private static int _purgeCount = 0;

        public static int RunGen { get { return Volatile.Read(ref _runGen); } }
        public static int RoomGen { get { return Volatile.Read(ref _roomGen); } }
        public static int CombatGen { get { return Volatile.Read(ref _combatGen); } }
        public static int PurgeCount { get { return Volatile.Read(ref _purgeCount); } }

        public static bool IsTokenCurrent(int capturedRunGen, int capturedRoomGen, int capturedCombatGen)
        {
            return capturedRunGen == RunGen && capturedRoomGen == RoomGen && capturedCombatGen == CombatGen;
        }

        public static bool IsRunGenCurrent(int capturedRunGen)
        {
            return capturedRunGen == Volatile.Read(ref _runGen);
        }

        public static bool IsRoomGenCurrent(int capturedRoomGen)
        {
            return capturedRoomGen == RoomGen;
        }

        public static bool IsCombatGenCurrent(int capturedCombatGen)
        {
            return capturedCombatGen == CombatGen;
        }

        public static void ResetForTests()
        {
            lock (_sync)
            {
                _lastRunRef = null;
                _lastRoomRef = null;
                _lastCombatRef = null;
                _lastCombatRound = -1;
                Interlocked.Exchange(ref _runGen, 1);
                Interlocked.Exchange(ref _roomGen, 1);
                Interlocked.Exchange(ref _combatGen, 1);
                Interlocked.Exchange(ref _purgeCount, 0);
            }
        }

        /// <summary>
        /// Pure object-identity + round-regression detector. Returns true if an unexpected reload or
        /// state replacement was detected and generations were bumped. When <paramref name="purgeLiveRuntime"/>
        /// is true, also resets live runtime caches and rebinds bot proxies.
        /// </summary>
        private static bool _hadActiveRunBeforeNull = false;

        public static bool ObserveState(
            object runState,
            object currentRoom,
            object combatState,
            int combatRound,
            out bool runChanged,
            out bool roomChanged,
            out bool combatChanged,
            bool purgeLiveRuntime = false)
        {
            runChanged = false;
            roomChanged = false;
            combatChanged = false;
            bool roundRegressed = false;

            lock (_sync)
            {
                object prevRun = (_lastRunRef != null && _lastRunRef.IsAlive) ? _lastRunRef.Target : null;
                object prevRoom = (_lastRoomRef != null && _lastRoomRef.IsAlive) ? _lastRoomRef.Target : null;
                object prevCombat = (_lastCombatRef != null && _lastCombatRef.IsAlive) ? _lastCombatRef.Target : null;

                if (prevRun != null && runState != null && !object.ReferenceEquals(prevRun, runState))
                {
                    runChanged = true;
                }
                else if (prevRun == null && runState != null && _hadActiveRunBeforeNull)
                {
                    runChanged = true;
                }
                if (runState != null)
                {
                    _hadActiveRunBeforeNull = false;
                }
                else if (prevRun != null)
                {
                    _hadActiveRunBeforeNull = true;
                }
                if (prevRoom != null && currentRoom != null && !object.ReferenceEquals(prevRoom, currentRoom))
                {
                    roomChanged = true;
                }
                if (prevCombat != null && combatState != null)
                {
                    if (!object.ReferenceEquals(prevCombat, combatState))
                    {
                        combatChanged = true;
                    }
                    else if (_lastCombatRound > 0 && combatRound > 0 && combatRound < _lastCombatRound)
                    {
                        combatChanged = true;
                        roundRegressed = true;
                    }
                }

                if (runChanged)
                {
                    Interlocked.Increment(ref _runGen);
                    Interlocked.Increment(ref _roomGen);
                    Interlocked.Increment(ref _combatGen);
                }
                else if (roomChanged || combatChanged)
                {
                    if (roomChanged) Interlocked.Increment(ref _roomGen);
                    if (combatChanged) Interlocked.Increment(ref _combatGen);
                }

                // Update tracked references cleanly without allocating redundant WeakReferences
                if (!object.ReferenceEquals(prevRun, runState) || (runState == null && _lastRunRef != null))
                {
                    _lastRunRef = runState != null ? new WeakReference(runState) : null;
                }
                if (!object.ReferenceEquals(prevRoom, currentRoom) || (currentRoom == null && _lastRoomRef != null))
                {
                    _lastRoomRef = currentRoom != null ? new WeakReference(currentRoom) : null;
                }
                if (combatState != null)
                {
                    if (!object.ReferenceEquals(prevCombat, combatState))
                    {
                        _lastCombatRef = new WeakReference(combatState);
                    }
                    _lastCombatRound = combatRound > 0 ? combatRound : (combatChanged ? -1 : _lastCombatRound);
                }
                else
                {
                    _lastCombatRef = null;
                    _lastCombatRound = -1;
                }
            }

            if (runChanged || roomChanged || combatChanged)
            {
                Interlocked.Increment(ref _purgeCount);
                if (purgeLiveRuntime)
                {
                    string reason = roundRegressed
                        ? "fast-sl-round-regress"
                        : (runChanged ? "fast-sl-run-replaced" : (combatChanged ? "fast-sl-combat-replaced" : "room-replaced"));
                    PurgeAllTransientStates(reason, runState as RunState, runChanged, roomChanged, combatChanged);
                }
                return true;
            }
            return false;
        }

        public static void ForceBumpForLocalReload(string reason, bool purgeLiveRuntime = true)
        {
            lock (_sync)
            {
                Interlocked.Increment(ref _runGen);
                Interlocked.Increment(ref _roomGen);
                Interlocked.Increment(ref _combatGen);
                _lastRunRef = null;
                _lastRoomRef = null;
                _lastCombatRef = null;
                _lastCombatRound = -1;
            }
            Interlocked.Increment(ref _purgeCount);
            if (purgeLiveRuntime)
            {
                PurgeAllTransientStates(reason ?? "LocalDuoRoomRestartSL", null, true, true, true);
            }
        }

        public static void TickObserveLive()
        {
            if (ObserverMode.IsObserverOnlyActive()) return;
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                object curRoom = rs != null ? (object)rs.CurrentRoom : null;
                CombatState cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                int round = cs != null ? cs.RoundNumber : -1;
                bool rChg, rmChg, cChg;
                ObserveState(rs, curRoom, cs, round, out rChg, out rmChg, out cChg, true);
            }
            catch { }
        }

        public static void PurgeAllTransientStates(string reason, RunState newRunState, bool runChanged, bool roomChanged, bool combatChanged)
        {
            try { FlowPatches.TreasureVoteRetryPolicy5_237.Reset(); } catch { }
            try { FlowPatches.TreasureRoomRelicProbePatch.Reset(); } catch { }
            try { AutopilotFuse.ResetAll(); } catch { }
            try { ObserverMode.InvalidateCache(); }
            catch (Exception exObs)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Watchdog] ObserverMode cache invalidate failed: " + exObs.Message);
            }
            try { FlowCoordinator.InvalidateHighPerfEnvCache(); }
            catch (Exception exHp)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Watchdog] HighPerf env cache invalidate failed: " + exHp.Message);
            }

            try { FlowCoordinator.ResetInFlightEventState(); } catch { }
            try { FlowCoordinator.ForceResetAbandonedRewardTransactionForReload(); } catch { }
            try { FlowCoordinator.ResetPostCombatStallTracking(reason ?? "fast-sl-reload"); } catch { }
            try { FlowCoordinator.ResetRewardRouteState(); } catch { }

            try { LocalDuoHost.ClearPendingCombatSyncRetries(); } catch { }
            try { LocalDuoHost.ResetTransientStateForReload(reason ?? "fast-sl-reload"); } catch { }
            if (runChanged && newRunState != null)
            {
                try { LocalDuoHost.RebindBotProxiesForReload(newRunState); } catch { }
            }

            try { CoopPhaseScheduler5_232.ResetAll(); } catch { }
            try { CoopIntentBlackboard5_320.ResetAll(); }
            catch (Exception exBb)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Watchdog] CoopIntentBlackboard reset failed: " + exBb.Message);
            }
            try { HumanFirstTurnGate.ResetAll(reason ?? "fast-sl-reload"); } catch { }
            try { CombatCardBlacklistAndWatchdog.ResetAll(reason ?? "fast-sl-reload"); } catch { }
            try { ModCompatModalAndVoteGuard.ResetAll(reason ?? "fast-sl-reload"); } catch { }
            try { HextechCompatBridge.ClearTransientStateForReload(reason ?? "fast-sl-reload"); } catch { }
            try { CombatModCardProbe.DiscardPending(reason ?? "fast-sl-reload"); } catch { }
            try { ModAdaptiveLedger.FlushIfDirty(reason ?? "fast-sl-reload", false); } catch { }
            try { P1EmergencyPotionRescue.ResetAll(); } catch { }
            if (runChanged || combatChanged)
            {
                if (runChanged)
                {
                    try { SpireNetBrainAdapter.ResetForNewRun(); } catch { }
                }
                try { ShadowCoordinator.ResetForBattle(); } catch { }
                try { NativeTacticalRlEngine.ResetForNewBattle(); } catch { }
                try { TurnCoordinator.ResetHoldKillForCombatEnd(reason ?? "fast-sl-reload"); } catch { }
                try { TurnCoordinator.ClearAllP1Choices(reason ?? "fast-sl-reload"); } catch { }
                try { BattleTraceRecorder.AbortActiveTraceForReload(); } catch { }
            }

            try
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][Watchdog] reload-purge reason={0} runChg={1} roomChg={2} combatChg={3} gen=({4},{5},{6})",
                    reason ?? "reload", runChanged ? 1 : 0, roomChanged ? 1 : 0, combatChanged ? 1 : 0,
                    RunGen, RoomGen, CombatGen));
            }
            catch { }
        }
    }
}
