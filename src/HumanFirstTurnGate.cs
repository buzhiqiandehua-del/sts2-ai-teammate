using System;
using System.Threading;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.263 (v1.1.0 Module 1):
    /// Minimal 3-state zero-deadlock turn coordination gate allowing a live human P1
    /// to act first (apply Vulnerable/Weak, team buffs, potions) before AI teammates act.
    /// Strictly bypassed in Headless / AutoClimb modes.
    /// Note: F9 (HoldKill) deliberately does NOT release this gate.
    /// </summary>
    public static class HumanFirstTurnGate
    {
        public enum GateState
        {
            Idle = 0,
            WaitingForP1 = 1,
            ReleasedForRound = 2
        }

        private static readonly object _sync = new object();
        private static volatile bool _waitForHumanFirstEnabled = false;
        private static GateState _state = GateState.Idle;
        private static int _gateRound = -1;
        private static int _gateCombatGen = -1;
        private static string _lastReleaseReason = "";

        public static bool WaitForHumanFirstEnabled
        {
            get { return _waitForHumanFirstEnabled; }
            set
            {
                lock (_sync)
                {
                    _waitForHumanFirstEnabled = value;
                    if (!value && _state == GateState.WaitingForP1)
                    {
                        _state = GateState.ReleasedForRound;
                        _lastReleaseReason = "mode-toggled-sync";
                    }
                }
            }
        }

        public static GateState CurrentState
        {
            get
            {
                lock (_sync)
                {
                    return _state;
                }
            }
        }

        public static bool IsWaitingForP1
        {
            get { return CurrentState == GateState.WaitingForP1; }
        }

        public static string LastReleaseReason
        {
            get
            {
                lock (_sync)
                {
                    return _lastReleaseReason ?? "";
                }
            }
        }

        public static int GateRound
        {
            get
            {
                lock (_sync)
                {
                    return _gateRound;
                }
            }
        }

        public static GateState Evaluate(
            bool waitForHumanFirst,
            bool isHeadlessOrAutoP1,
            bool inCombat,
            bool isPlayerSide,
            int roundNumber,
            int combatGen,
            bool p1Alive,
            bool p1ReadyToEndTurn)
        {
            lock (_sync)
            {
                if (!waitForHumanFirst || isHeadlessOrAutoP1 || !inCombat || !isPlayerSide)
                {
                    _state = GateState.Idle;
                    if (!inCombat)
                    {
                        _gateRound = -1;
                        _gateCombatGen = -1;
                        _lastReleaseReason = "";
                    }
                    return _state;
                }

                if (_gateRound != roundNumber || _gateCombatGen != combatGen)
                {
                    _gateRound = roundNumber;
                    _gateCombatGen = combatGen;
                    _lastReleaseReason = "";
                    _state = (!p1Alive || p1ReadyToEndTurn)
                        ? GateState.ReleasedForRound
                        : GateState.WaitingForP1;
                    if (_state == GateState.ReleasedForRound)
                    {
                        _lastReleaseReason = !p1Alive ? "p1-dead-round-start" : "p1-already-ready";
                    }
                    return _state;
                }

                if (_state == GateState.Idle)
                {
                    _state = GateState.WaitingForP1;
                }

                if (_state == GateState.WaitingForP1)
                {
                    if (!p1Alive)
                    {
                        _state = GateState.ReleasedForRound;
                        _lastReleaseReason = "p1-dead";
                    }
                    else if (p1ReadyToEndTurn)
                    {
                        _state = GateState.ReleasedForRound;
                        _lastReleaseReason = "p1-end-turn";
                    }
                }
                return _state;
            }
        }

        /// <summary>
        /// Releases all AI teammates for the current (roundNumber, combatGen).
        /// Shared round-level latch ensures 2P/3P/4P teammates all proceed together.
        /// Returns true if state transitioned from WaitingForP1 to ReleasedForRound.
        /// </summary>
        public static bool ReleaseForCurrentRound(int roundNumber, int combatGen, string reason)
        {
            lock (_sync)
            {
                bool wasWaiting = (_state == GateState.WaitingForP1)
                    && (_gateRound == roundNumber && _gateCombatGen == combatGen);
                _gateRound = roundNumber;
                _gateCombatGen = combatGen;
                _state = GateState.ReleasedForRound;
                _lastReleaseReason = reason ?? "manual-release";
                return wasWaiting;
            }
        }

        public static bool ToggleWaitForHumanFirst(string source)
        {
            bool next = !WaitForHumanFirstEnabled;
            WaitForHumanFirstEnabled = next;
            return next;
        }

        public static void ResetAll(string reason)
        {
            lock (_sync)
            {
                _state = GateState.Idle;
                _gateRound = -1;
                _gateCombatGen = -1;
                _lastReleaseReason = "";
            }
        }
    }
}
