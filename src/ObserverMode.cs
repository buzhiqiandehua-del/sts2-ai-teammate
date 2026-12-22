// Directive #5.176 - pure observer (read-only sampling) mode for real multiplayer 1-4P.
//
// Ground truth (sts2.dll reflection only, tests/probe_5_176_net*.cs):
//   RunManager.Instance.NetService : INetGameService (null in singleplayer) with .Type : NetGameType
//     = { None, Singleplayer, Host, Client, Replay }.
//   RunManager.Instance.IsSingleplayerOrFakeMultiplayer == true for singleplayer AND LocalDuoHost's
//     local simulated multiplayer, so it is the authoritative "not a real remote room" signal.
//   RunState.Players is the authoritative 1..4 player roster -> P1..P4 slot labels.
//   AiTeammate.json affects_gameplay=false lets friends join without this mod (HandshakeManager
//     only rejects gameplay-affecting mod differences).
//
// Godot-free: ObserverModeConfig / ObserverRuntimeInfo are plain data; IsObserverOnlyActive(byte[])
// and the slot-label helpers are pure functions so unit tests can assert them with no live game.

using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Players;

namespace AiTeammate
{
    /// <summary>Config flags (from aiteammate_settings.json) - plain data, unit-testable.</summary>
    public sealed class ObserverModeConfig
    {
        public bool ObserverOnlyMode;               // default false
        public bool AutoObserverInRemoteMultiplayer = true;  // default true
    }

    /// <summary>Runtime signals used to decide whether we are in a real remote multiplayer room.</summary>
    public sealed class ObserverRuntimeInfo
    {
        public bool HasNetService;
        public int NetGameType;      // 0 None, 1 Singleplayer, 2 Host, 3 Client, 4 Replay
        public bool IsSingleplayerOrFakeMultiplayer = true;
        public int PlayerCount = 1;
        public bool MultiAiHostingExplicitlyEnabled;  // a true AI host was explicitly requested
        /// <summary>
        /// Directive #5.177 Task 1: TRUE when our OWN LocalDuoHost loopback room is running.
        /// That room uses a real NetHostGameService (NetGameType = Host) but there is no human on
        /// the other side, so it must NEVER be treated as remote multiplayer.
        /// </summary>
        public bool IsLocalDuoHostActive;
        /// <summary>
        /// Directive v1.2.0-M2: TRUE when this Host runs a real Steam/ENet multiplayer lobby/run
        /// that includes at least one locally simulated virtual AI bot in HybridRoomRoster.
        /// </summary>
        public bool HasHybridManagedBots;
        /// <summary>
        /// Directive #5.264 Task 4: TRUE when RunManager currently has an active RunState.
        /// Distinguishes an active vanilla singleplayer run from main-menu/lobby idle screens.
        /// </summary>
        public bool HasRunState;
    }

    public static class ObserverMode
    {
        // Raw config (set by LoadSettings).
        public static bool ObserverOnlyModeRaw = false;
        public static bool AutoObserverInRemoteMultiplayer = true;

        // Cached detection from the last probe, used for diagnostics / UI.
        public static int LastDetectedPartySize = 1;
        public static bool LastDetectedRealRemote;

        private static string _lastReason = "";
        public static string LastDecisionReason { get { return _lastReason; } }

        /// <summary>
        /// PURE decision function. Observer-only is active if the user forced it, or if auto-protection
        /// is on and we are in a real remote room (Host/Client, not singleplayer/fake-local) with a
        /// human on the other side. Unit tests call this directly with crafted runtime info.
        /// </summary>
        public static bool IsObserverOnlyActive(ObserverModeConfig cfg, ObserverRuntimeInfo info)
        {
            _lastReason = "";
            if (cfg != null && cfg.ObserverOnlyMode)
            {
                _lastReason = "manual-observer";
                return true;
            }
            if (cfg != null && !cfg.AutoObserverInRemoteMultiplayer) return false;
            if (IsRealRemoteMultiplayer(info) && (info == null || !info.MultiAiHostingExplicitlyEnabled))
            {
                _lastReason = "auto-remote-protection";
                return true;
            }
            return false;
        }

        /// <summary>PURE: true only for a genuine remote Host/Client room without host-managed AI bots.</summary>
        public static bool IsRealRemoteMultiplayer(ObserverRuntimeInfo info)
        {
            if (info == null) return false;
            if (info.IsLocalDuoHostActive) return false;
            if (!info.HasNetService) return false;
            if (info.NetGameType == 3) return true;
            // M2 hybrid room: Host(2) with >=1 registered virtual AI bot exits full observer mode so
            // Type-A bot control runs for AI slots, while remote humans remain strictly un-hijacked.
            if (info.NetGameType == 2) return !info.HasHybridManagedBots;
            if (info.IsSingleplayerOrFakeMultiplayer) return false;
            // 3+ players in a net service without an explicit multi-AI host => remote humans.
            if (info.PlayerCount >= 3 && !info.HasHybridManagedBots) return true;
            return false;
        }

        /// <summary>Safe helper for HybridRoomRoster / guards that checks only Client vs non-Client without recursion.</summary>
        internal static MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType GetCurrentNetGameTypeSafe()
        {
            try
            {
                var rm = MegaCrit.Sts2.Core.Runs.RunManager.Instance;
                if (rm != null && rm.NetService != null && rm.NetService.IsConnected)
                {
                    return rm.NetService.Type;
                }
                var hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc != null && hostSvc.IsConnected)
                {
                    return hostSvc.Type;
                }
            }
            catch { }
            return MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.None;
        }

        /// <summary>PURE: P1..P4 label from a zero-based roster index, clamped to 1..4.</summary>
        public static string GetPlayerSlotLabel(int rosterIndex)
        {
            int n = rosterIndex + 1;
            if (n < 1) n = 1;
            if (n > 4) n = 4;
            return "P" + n;
        }

        /// <summary>PURE: control label for a slot. aiSlots is a bitmask (bit i = slot i is AI).</summary>
        public static string GetActorControlLabel(int rosterIndex, int aiSlots, bool isLocalPlayer)
        {
            int bit = 1 << Math.Max(0, rosterIndex);
            if ((aiSlots & bit) != 0) return "ai";
            return isLocalPlayer ? "human_local" : "human_remote";
        }

        /// <summary>
        /// Directive #5.264 Task 4: PURE check deciding whether vanilla singleplayer silent mode is active.
        /// Returns false in headless/AutoTest, when info is null, when LocalDuoHost is active,
        /// or in any 2P+ / non-singleplayer run.
        /// </summary>
        public static bool IsVanillaSingleplayerSilent(ObserverRuntimeInfo info, bool isHeadlessOrAutoTest)
        {
            if (isHeadlessOrAutoTest) return false;
            if (info == null) return false;
            if (info.IsLocalDuoHostActive) return false;
            if (info.HasNetService && info.NetGameType == 1 && info.PlayerCount <= 1) return true;
            if (!info.HasNetService && info.IsSingleplayerOrFakeMultiplayer && info.PlayerCount == 1 && info.HasRunState) return true;
            return false;
        }

        /// <summary>
        /// Live wrapper for vanilla singleplayer silent mode. Fails closed (false) on any error.
        /// Shares the unified TTL-cached DetectRuntime() snapshot with IsObserverOnlyActive().
        /// </summary>
        public static bool IsVanillaSingleplayerSilent()
        {
            try
            {
                bool isHeadlessOrAuto = HeadlessClimbRuntime.IsHeadlessActive || LocalDuoHost.IsDualAiTestEnv();
                if (isHeadlessOrAuto) return false;
                long snapshotSeq;
                ObserverRuntimeInfo info = GetCachedRuntimeInfo(out snapshotSeq);
                return IsVanillaSingleplayerSilent(info, isHeadlessOrAuto);
            }
            catch (Exception ex)
            {
                try { BattleTraceRecorder.SafePrintErr("[AiTeammate][Observer] IsVanillaSingleplayerSilent error: " + ex.Message); }
                catch (Exception exLog) { Console.WriteLine("[AiTeammate][Observer] IsVanillaSingleplayerSilent error: " + ex.Message + " / " + exLog.Message); }
                return false;
            }
        }

        /// <summary>Live wrapper: reads current game state reflectively (never throws) and delegates to the pure decision.</summary>
        public static bool IsObserverOnlyActive()
        {
            long snapshotSeq;
            ObserverRuntimeInfo rt = GetCachedRuntimeInfo(out snapshotSeq);
            bool cfgObserverOnly = ObserverOnlyModeRaw;
            bool cfgAutoObserver = AutoObserverInRemoteMultiplayer;
            if (_hasCachedActive
                && _lastActiveEvalSeq == snapshotSeq
                && _cachedConfigObserverOnlyRaw == cfgObserverOnly
                && _cachedConfigAutoObserver == cfgAutoObserver)
            {
                return _cachedActive;
            }

            LastDetectedRealRemote = IsRealRemoteMultiplayer(rt);
            LastDetectedPartySize = rt.PlayerCount;
            _cachedConfig.ObserverOnlyMode = cfgObserverOnly;
            _cachedConfig.AutoObserverInRemoteMultiplayer = cfgAutoObserver;
            bool active = IsObserverOnlyActive(_cachedConfig, rt);
            LogDiagnostics(active, rt);

            _cachedActive = active;
            _cachedConfigObserverOnlyRaw = cfgObserverOnly;
            _cachedConfigAutoObserver = cfgAutoObserver;
            _lastActiveEvalSeq = snapshotSeq;
            _lastCacheTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _hasCachedActive = true;
            return active;
        }

        /// <summary>
        /// Returns the unified TTL-cached ObserverRuntimeInfo snapshot shared by
        /// IsObserverOnlyActive() and IsVanillaSingleplayerSilent().
        /// </summary>
        public static ObserverRuntimeInfo GetCachedRuntimeInfo()
        {
            long unusedSeq;
            return GetCachedRuntimeInfo(out unusedSeq);
        }

        private static ObserverRuntimeInfo GetCachedRuntimeInfo(out long snapshotSeq)
        {
            long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            int verBefore;
            lock (_cacheLock)
            {
                if (_hasCachedRuntimeInfo
                    && _cachedRuntimeInfo != null
                    && nowTicks >= _lastRuntimeCacheTicks
                    && (nowTicks - _lastRuntimeCacheTicks) < CacheTtlTicks)
                {
                    snapshotSeq = _runtimeSnapshotSeq;
                    return _cachedRuntimeInfo;
                }
                verBefore = _cacheVersion;
            }

            ObserverRuntimeInfo fresh = DetectRuntime();
            lock (_cacheLock)
            {
                if (_cacheVersion == verBefore)
                {
                    _cachedRuntimeInfo = fresh;
                    _lastRuntimeCacheTicks = nowTicks;
                    _hasCachedRuntimeInfo = true;
                    _runtimeSnapshotSeq++;
                    snapshotSeq = _runtimeSnapshotSeq;
                }
                else
                {
                    snapshotSeq = _runtimeSnapshotSeq;
                }
            }
            return fresh;
        }

        // ------------------------------------------------------------------------------------
        // Directive #5.184 Task 1 - authoritative "is this slot AI controlled?" helpers.
        //
        // The #5.184 remote co-op StateDivergence desync happened because P2 identity lookups
        // (FlowCoordinator.GetPlayer2 / TurnCoordinator.GetPlayer2NetId) were treated as proof of
        // AI control. In a real 3P room P2 is a HUMAN peer: the same NetId must never authorize
        // an auto-discard, auto-choice or sender-scope switch. These helpers are the ONLY valid
        // way to answer that question; they fail closed (false) whenever observer mode is active.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// PURE AI-control decision for offline tests. Never true in observer mode, even when a
        /// caller reports a local-duo room or a P2 net id.
        /// </summary>
        public static bool IsAiControlledNetId(ulong netId, bool observerActive, bool localDuoActive, ulong botNetId, bool hasHybridBots = false)
        {
            if (observerActive) return false;             // unconditional remote-human protection
            if (netId == 0) return false;
            if (localDuoActive)
            {
                return botNetId != 0 && netId == botNetId;
            }
            if (hasHybridBots)
            {
                return HybridRoomRoster.IsVirtualBotReservedRange(netId);
            }
            return false;
        }

        /// <summary>
        /// PURE overload used by unit tests: pass a roster slot net id plus runtime signals.
        /// </summary>
        public static bool IsAiControlledNetId(ulong netId, ObserverRuntimeInfo info)
        {
            if (info == null) return false;
            return IsAiControlledNetId(netId, IsObserverOnlyActive(new ObserverModeConfig(), info),
                info.IsLocalDuoHostActive, 2UL, info.HasHybridManagedBots);
        }

        /// <summary>
        /// Live net-id reader. Returns false in observer mode without exception, before touching
        /// any game state. Recognizes both LocalDuoHost bots and HybridRoomRoster bots on Host.
        /// </summary>
        public static bool IsAiControlledNetId(ulong netId)
        {
            if (IsObserverOnlyActive()) return false;
            if (netId == 0) return false;
            try
            {
                if (LocalDuoHost.IsLocalDuoHostActive)
                {
                    return LocalSquadManager5_209.IsLoopbackManagedBotNetId(netId, LocalSquadManager5_209.ResolveActivePartySize());
                }
                return HybridRoomRoster.IsHybridRealMultiplayerBot(netId);
            }
            catch { return false; }
        }

        /// <summary>
        /// Live player reader. Null and observer mode both fail closed.
        /// </summary>
        public static bool IsAiControlledPlayer(Player player)
        {
            if (player == null) return false;
            if (IsObserverOnlyActive()) return false;
            try
            {
                return IsAiControlledNetId(player.NetId);
            }
            catch { return false; }
        }

        /// <summary>Reflection overload for offline probes that only have an opaque player object.</summary>
        public static bool IsAiControlledPlayer(object player)
        {
            if (player == null) return false;
            if (IsObserverOnlyActive()) return false;
            try
            {
                PropertyInfo p = GetCachedInstanceProp(_playerNetIdProps, player.GetType(), "NetId");
                if (p == null) return false;
                object v = p.GetValue(player, null);
                if (v == null) return false;
                return IsAiControlledNetId(Convert.ToUInt64(v));
            }
            catch { return false; }
        }

        private static bool _hasLastDiag = false;
        private static bool _lastDiagActive = false;
        private static string _lastLoggedReason = null;
        private static bool _lastDiagLocalDuo = false;
        private static int _lastDiagNetType = 0;
        private static int _lastDiagParty = 0;

        // Directive v1.2.1-Perf-1 / v1.5.0-Mobile-Phase1: Static reflection & unified 180ms TTL caches
        private static readonly object _cacheLock = new object();
        private static bool _rmReflectionInit = false;
        private static PropertyInfo _rmInstProp;
        private static PropertyInfo _rmNetProp;
        private static PropertyInfo _rmSpProp;
        private static PropertyInfo _rmStateProp;
        private static MethodInfo _rmDebugStateMethod;
        private static readonly Dictionary<Type, PropertyInfo> _netTypeProps = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _netConnectedProps = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _statePlayersProps = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _playerNetIdProps = new Dictionary<Type, PropertyInfo>();

        private static readonly ObserverModeConfig _cachedConfig = new ObserverModeConfig();
        private static ObserverRuntimeInfo _cachedRuntimeInfo;
        private static volatile bool _hasCachedRuntimeInfo = false;
        private static long _lastRuntimeCacheTicks = 0L;
        private static int _cacheVersion = 0;
        private static long _runtimeSnapshotSeq = 0L;
        private static long _lastActiveEvalSeq = -1L;
        private static volatile bool _cachedConfigObserverOnlyRaw = false;
        private static volatile bool _cachedConfigAutoObserver = true;
        private static volatile bool _hasCachedActive = false;
        private static volatile bool _cachedActive = false;
        private static long _lastCacheTicks = 0L;
        public static readonly int CacheTtlMs = 180;
        private static readonly long CacheTtlTicks = Math.Max(1L, (long)(System.Diagnostics.Stopwatch.Frequency * 0.180));
        public static int DetectRuntimeCallCount = 0;

        public static void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _cacheVersion++;
                _hasCachedRuntimeInfo = false;
                _cachedRuntimeInfo = null;
                _lastRuntimeCacheTicks = 0L;
                _hasCachedActive = false;
                _lastActiveEvalSeq = -1L;
                _lastCacheTicks = 0L;
            }
            LocalDuoHost.InvalidateDualAiTestEnvCache();
        }

        private static void EnsureRunManagerReflection()
        {
            if (_rmReflectionInit) return;
            lock (_cacheLock)
            {
                if (_rmReflectionInit) return;
                Type rmType = typeof(MegaCrit.Sts2.Core.Runs.RunManager);
                BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _rmInstProp = rmType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _rmNetProp = rmType.GetProperty("NetService", instFlags);
                _rmSpProp = rmType.GetProperty("IsSingleplayerOrFakeMultiplayer", instFlags);
                _rmStateProp = rmType.GetProperty("State", instFlags);
                _rmDebugStateMethod = rmType.GetMethod("DebugOnlyGetState", instFlags, null, Type.EmptyTypes, null);
                _rmReflectionInit = true;
            }
        }

        private static PropertyInfo GetCachedInstanceProp(Dictionary<Type, PropertyInfo> map, Type t, string propName)
        {
            if (t == null) return null;
            lock (_cacheLock)
            {
                PropertyInfo p;
                if (map.TryGetValue(t, out p)) return p;
                p = t.GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                map[t] = p;
                return p;
            }
        }

        /// <summary>
        /// #5.177 Task 1.4: one clear line per mode change (startup, first room entry, duo host up).
        /// Format is fixed so a bug report can be read at a glance:
        ///   [AiTeammate][Observer] active={0} reason={1} localDuo={2} netType={3} party={4}
        /// </summary>
        public static void LogDiagnostics(bool active, ObserverRuntimeInfo rt)
        {
            try
            {
                if (rt == null) return;
                string reason = _lastReason;
                if (string.IsNullOrEmpty(reason)) reason = active ? "manual-or-auto" : "local-ai-control";
                int party = Math.Max(1, rt.PlayerCount);
                if (_hasLastDiag
                    && active == _lastDiagActive
                    && rt.IsLocalDuoHostActive == _lastDiagLocalDuo
                    && rt.NetGameType == _lastDiagNetType
                    && party == _lastDiagParty
                    && string.Equals(reason, _lastLoggedReason, StringComparison.Ordinal))
                {
                    return;
                }
                _hasLastDiag = true;
                _lastDiagActive = active;
                _lastLoggedReason = reason;
                _lastDiagLocalDuo = rt.IsLocalDuoHostActive;
                _lastDiagNetType = rt.NetGameType;
                _lastDiagParty = party;
                string line = string.Format(
                    "[AiTeammate][Observer] active={0} reason={1} localDuo={2} netType={3} party={4}",
                    active, reason, rt.IsLocalDuoHostActive, rt.NetGameType, party);
                try { BattleTraceRecorder.SafePrint(line); }
                catch { Console.WriteLine(line); }
            }
            catch { }
        }

        public static bool IsNetObjectConnected(object net)
        {
            if (net == null) return false;
            try
            {
                PropertyInfo connProp = GetCachedInstanceProp(_netConnectedProps, net.GetType(), "IsConnected");
                if (connProp != null)
                {
                    object cv = connProp.GetValue(net, null);
                    if (cv is bool) return (bool)cv;
                }
            }
            catch { }
            return true;
        }

        /// <summary>Reflective, fail-safe runtime detection. No hard type dependency on RunManager in tests.</summary>
        public static ObserverRuntimeInfo DetectRuntime()
        {
            System.Threading.Interlocked.Increment(ref DetectRuntimeCallCount);
            ObserverRuntimeInfo info = new ObserverRuntimeInfo();
            try
            {
                EnsureRunManagerReflection();
                object rm = _rmInstProp != null ? _rmInstProp.GetValue(null, null) : null;
                if (rm == null)
                {
                    var activeHostSvc = HybridRoomRoster.GetActiveHostService();
                    if (activeHostSvc != null && activeHostSvc.IsConnected && HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        info.HasNetService = true;
                        info.NetGameType = (int)activeHostSvc.Type;
                        info.IsLocalDuoHostActive = DetectLocalDuoHost(activeHostSvc);
                        info.HasHybridManagedBots = !info.IsLocalDuoHostActive && info.NetGameType == 2;
                    }
                    return info;
                }

                object net = _rmNetProp != null ? _rmNetProp.GetValue(rm, null) : null;
                if (net != null && !IsNetObjectConnected(net))
                {
                    net = null;
                }
                if (net == null)
                {
                    var activeHostSvc = HybridRoomRoster.GetActiveHostService();
                    if (activeHostSvc != null && activeHostSvc.IsConnected)
                    {
                        net = activeHostSvc;
                    }
                }
                info.HasNetService = net != null;
                if (net != null)
                {
                    PropertyInfo typeProp = GetCachedInstanceProp(_netTypeProps, net.GetType(), "Type");
                    object tv = typeProp != null ? typeProp.GetValue(net, null) : null;
                    if (tv != null)
                    {
                        try { info.NetGameType = Convert.ToInt32(tv); }
                        catch { info.NetGameType = 0; }
                    }
                }
                if (_rmSpProp != null)
                {
                    object sp = _rmSpProp.GetValue(rm, null);
                    if (sp is bool) info.IsSingleplayerOrFakeMultiplayer = (bool)sp;
                }
                // #5.177 Task 1.2: consult LocalDuoHost's own state (Godot-free static, never throws)
                // so our loopback human+AI duo is not mistaken for a remote room.
                info.IsLocalDuoHostActive = DetectLocalDuoHost(net);
                info.HasHybridManagedBots = !info.IsLocalDuoHostActive && info.NetGameType == 2 && HybridRoomRoster.HasHybridRealMultiplayerBots();
                object state = _rmStateProp != null ? _rmStateProp.GetValue(rm, null) : null;
                if (state == null && _rmDebugStateMethod != null)
                {
                    state = _rmDebugStateMethod.Invoke(rm, null);
                }
                info.HasRunState = state != null;
                if (state != null)
                {
                    PropertyInfo plProp = GetCachedInstanceProp(_statePlayersProps, state.GetType(), "Players");
                    var players = plProp != null ? plProp.GetValue(state, null) as System.Collections.IEnumerable : null;
                    if (players != null)
                    {
                        int n = 0;
                        foreach (var _ in players) n++;
                        info.PlayerCount = n;
                    }
                }
            }
            catch { }
            return info;
        }

        /// <summary>
        /// #5.177 Task 1.2: TRUE when this process IS our own LocalDuoHost room. Two independent
        /// signals: LocalDuoHost's static state, and the run's net service being our loopback host
        /// service (double insurance across save/load + act transitions).
        /// </summary>
        private static bool DetectLocalDuoHost(object netService)
        {
            try { if (LocalDuoHost.IsLocalDuoHostActive) return true; }
            catch { }
            try { if (LocalDuoHost.IsLocalLoopbackNetService(netService)) return true; }
            catch { }
            return false;
        }

        /// <summary>Diagnostic UI text: 模式: 联机观战采样 (N人) / AI托管.</summary>
        public static string GetModeLabel()
        {
            bool obs = IsObserverOnlyActive();
            string mode = obs ? "联机观战采样" : "AI托管";
            return "模式: " + mode + " (" + Math.Max(1, LastDetectedPartySize) + "人)";
        }
    }
}
