using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.263 (v1.1.0 Module 2.3):
    /// Expanded combat state fingerprint for anti-false-positive card blacklisting and
    /// 8.0s turn deadlock detection. Pure C# logic with zero Godot/sts2 hard dependencies
    /// so offline unit tests can exercise every edge case deterministically.
    /// </summary>
    public struct CombatBotStateFingerprint : IEquatable<CombatBotStateFingerprint>
    {
        public int HandCount;
        public long HandInstanceHash;
        public int DiscardCount;
        public int ExhaustCount;
        public int Energy;
        public int Stars;
        public int BotPowerCount;
        public int BotPowerStackSum;
        public int EnemyHpSum;
        public int BotBlock;

        public static long ComputeHandInstanceHash(System.Collections.IList cards)
        {
            if (cards == null) return 0L;
            long h = 17L;
            for (int i = 0; i < cards.Count; i++)
            {
                object c = cards[i];
                int rh = c != null ? RuntimeHelpers.GetHashCode(c) : 0;
                h = h * 31L + rh;
            }
            return h;
        }

        public bool Equals(CombatBotStateFingerprint other)
        {
            return HandCount == other.HandCount
                && HandInstanceHash == other.HandInstanceHash
                && DiscardCount == other.DiscardCount
                && ExhaustCount == other.ExhaustCount
                && Energy == other.Energy
                && Stars == other.Stars
                && BotPowerCount == other.BotPowerCount
                && BotPowerStackSum == other.BotPowerStackSum
                && EnemyHpSum == other.EnemyHpSum
                && BotBlock == other.BotBlock;
        }

        public override bool Equals(object obj)
        {
            if (!(obj is CombatBotStateFingerprint)) return false;
            return Equals((CombatBotStateFingerprint)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = HandCount;
                h = h * 397 ^ HandInstanceHash.GetHashCode();
                h = h * 397 ^ DiscardCount;
                h = h * 397 ^ ExhaustCount;
                h = h * 397 ^ Energy;
                h = h * 397 ^ Stars;
                h = h * 397 ^ BotPowerCount;
                h = h * 397 ^ BotPowerStackSum;
                h = h * 397 ^ EnemyHpSum;
                h = h * 397 ^ BotBlock;
                return h;
            }
        }
    }

    /// <summary>
    /// Per-bot card play failure blacklist (blacklists after 2 consecutive no-progress
    /// or exception attempts in the same round) + 8.0s turn stall watchdog.
    /// </summary>
    public static class CombatCardBlacklistAndWatchdog
    {
        public const int CardFailLimit = 2;
        public const double StallEndTurnThresholdSec = 8.0;
        public const double StallForceCooldownSec = 3.0;

        private sealed class RefEqComparer : IEqualityComparer<object>
        {
            public static readonly RefEqComparer Instance = new RefEqComparer();
            public new bool Equals(object x, object y) { return object.ReferenceEquals(x, y); }
            public int GetHashCode(object obj) { return obj != null ? RuntimeHelpers.GetHashCode(obj) : 0; }
        }

        private sealed class PendingDispatch
        {
            public object CardInstance;
            public int Round;
            public int CombatGen;
            public CombatBotStateFingerprint BeforeFp;
        }

        private sealed class BotStallState
        {
            public int Round;
            public int CombatGen;
            public bool HasFp;
            public CombatBotStateFingerprint LastFp;
            public double StallSinceSec;
            public double LastForcedSec;
        }

        private static readonly object _sync = new object();
        private static int _activeRound = -1;
        private static int _activeCombatGen = -1;

        private static readonly Dictionary<ulong, Dictionary<object, int>> _failCountsByBot =
            new Dictionary<ulong, Dictionary<object, int>>();

        private static readonly Dictionary<ulong, PendingDispatch> _pendingByBot =
            new Dictionary<ulong, PendingDispatch>();

        private static readonly Dictionary<ulong, BotStallState> _stallByBot =
            new Dictionary<ulong, BotStallState>();

        private static void EnsureScopeLocked(int round, int combatGen)
        {
            if (_activeRound != round || _activeCombatGen != combatGen)
            {
                _activeRound = round;
                _activeCombatGen = combatGen;
                _failCountsByBot.Clear();
                _pendingByBot.Clear();
            }
        }

        private static Dictionary<object, int> GetBotFailMapLocked(ulong botNetId)
        {
            Dictionary<object, int> map;
            if (!_failCountsByBot.TryGetValue(botNetId, out map))
            {
                map = new Dictionary<object, int>(RefEqComparer.Instance);
                _failCountsByBot[botNetId] = map;
            }
            return map;
        }

        public static void RecordDispatchAttempt(
            ulong botNetId,
            object cardInstance,
            int round,
            int combatGen,
            CombatBotStateFingerprint beforeFp)
        {
            if (botNetId == 0UL || cardInstance == null) return;
            lock (_sync)
            {
                EnsureScopeLocked(round, combatGen);
                _pendingByBot[botNetId] = new PendingDispatch
                {
                    CardInstance = cardInstance,
                    Round = round,
                    CombatGen = combatGen,
                    BeforeFp = beforeFp
                };
            }
        }

        public static int RecordDispatchException(
            ulong botNetId,
            object cardInstance,
            int round,
            int combatGen)
        {
            if (botNetId == 0UL || cardInstance == null) return 0;
            lock (_sync)
            {
                EnsureScopeLocked(round, combatGen);
                _pendingByBot.Remove(botNetId);
                Dictionary<object, int> map = GetBotFailMapLocked(botNetId);
                int prev = 0;
                map.TryGetValue(cardInstance, out prev);
                int next = prev + 1;
                map[cardInstance] = next;
                return next;
            }
        }

        /// <summary>
        /// Checks whether the last dispatched card for <paramref name="botNetId"/> produced zero
        /// observable state progress (still in hand AND identical expanded fingerprint).
        /// Returns true if the card just reached the blacklist threshold (&gt;= 2).
        /// </summary>
        public static object GetPendingCardForBot(ulong botNetId, int round, int combatGen)
        {
            if (botNetId == 0UL) return null;
            lock (_sync)
            {
                if (_activeRound != round || _activeCombatGen != combatGen) return null;
                PendingDispatch pending;
                if (_pendingByBot.TryGetValue(botNetId, out pending) && pending != null
                    && pending.Round == round && pending.CombatGen == combatGen)
                {
                    return pending.CardInstance;
                }
                return null;
            }
        }

        public static bool ObserveBeforeNextDecision(
            ulong botNetId,
            int round,
            int combatGen,
            bool lastCardStillInHand,
            CombatBotStateFingerprint nowFp,
            out object newlyBlacklistedCard,
            out int failCount)
        {
            newlyBlacklistedCard = null;
            failCount = 0;
            if (botNetId == 0UL) return false;
            lock (_sync)
            {
                EnsureScopeLocked(round, combatGen);
                PendingDispatch pending;
                if (!_pendingByBot.TryGetValue(botNetId, out pending) || pending == null)
                {
                    return false;
                }
                _pendingByBot.Remove(botNetId);
                if (pending.Round != round || pending.CombatGen != combatGen || pending.CardInstance == null)
                {
                    return false;
                }
                if (lastCardStillInHand && nowFp.Equals(pending.BeforeFp))
                {
                    Dictionary<object, int> map = GetBotFailMapLocked(botNetId);
                    int prev = 0;
                    map.TryGetValue(pending.CardInstance, out prev);
                    int next = prev + 1;
                    map[pending.CardInstance] = next;
                    failCount = next;
                    if (next >= CardFailLimit)
                    {
                        newlyBlacklistedCard = pending.CardInstance;
                        return true;
                    }
                }
                return false;
            }
        }

        public static bool IsCardBlacklisted(ulong botNetId, object cardInstance, int round, int combatGen)
        {
            if (botNetId == 0UL || cardInstance == null) return false;
            lock (_sync)
            {
                if (_activeRound != round || _activeCombatGen != combatGen) return false;
                Dictionary<object, int> map;
                if (!_failCountsByBot.TryGetValue(botNetId, out map) || map == null) return false;
                int count;
                return map.TryGetValue(cardInstance, out count) && count >= CardFailLimit;
            }
        }

        public static int GetCardFailCount(ulong botNetId, object cardInstance, int round, int combatGen)
        {
            if (botNetId == 0UL || cardInstance == null) return 0;
            lock (_sync)
            {
                if (_activeRound != round || _activeCombatGen != combatGen) return 0;
                Dictionary<object, int> map;
                if (!_failCountsByBot.TryGetValue(botNetId, out map) || map == null) return 0;
                int count;
                return map.TryGetValue(cardInstance, out count) ? count : 0;
            }
        }

        /// <summary>
        /// Evaluates whether <paramref name="botNetId"/> has stalled with zero state fingerprint
        /// progress for &gt;= 8.0s while allowed to act. Never triggers during WaitForP1 or while P1
        /// is in a choice/hand-selection/card-drag state.
        /// </summary>
        public static bool ShouldForceEndTurnOnStall(
            ulong botNetId,
            int round,
            int combatGen,
            bool isWaitingForP1,
            bool isPlayPhase,
            bool isQueueEmpty,
            bool p1ChoiceOrDragActive,
            bool botAliveAndUnready,
            CombatBotStateFingerprint nowFp,
            double nowSec,
            out double stalledSec)
        {
            stalledSec = 0.0;
            if (botNetId == 0UL) return false;
            lock (_sync)
            {
                BotStallState st;
                if (!_stallByBot.TryGetValue(botNetId, out st))
                {
                    st = new BotStallState();
                    _stallByBot[botNetId] = st;
                }

                if (!botAliveAndUnready || isWaitingForP1 || !isPlayPhase || !isQueueEmpty || p1ChoiceOrDragActive)
                {
                    st.StallSinceSec = 0.0;
                    return false;
                }

                if (st.Round != round || st.CombatGen != combatGen || !st.HasFp || !nowFp.Equals(st.LastFp))
                {
                    st.Round = round;
                    st.CombatGen = combatGen;
                    st.HasFp = true;
                    st.LastFp = nowFp;
                    st.StallSinceSec = nowSec;
                    return false;
                }

                if (st.StallSinceSec <= 0.0)
                {
                    st.StallSinceSec = nowSec;
                    return false;
                }

                stalledSec = nowSec - st.StallSinceSec;
                if (stalledSec >= StallEndTurnThresholdSec && (nowSec - st.LastForcedSec) >= StallForceCooldownSec)
                {
                    st.LastForcedSec = nowSec;
                    st.StallSinceSec = nowSec;
                    return true;
                }
                return false;
            }
        }

        public static void ResetBotStallTimer(ulong botNetId)
        {
            lock (_sync)
            {
                BotStallState st;
                if (_stallByBot.TryGetValue(botNetId, out st))
                {
                    st.StallSinceSec = 0.0;
                }
            }
        }

        public static void ResetAll(string reason)
        {
            lock (_sync)
            {
                _activeRound = -1;
                _activeCombatGen = -1;
                _failCountsByBot.Clear();
                _pendingByBot.Clear();
                _stallByBot.Clear();
            }
        }
    }
}
