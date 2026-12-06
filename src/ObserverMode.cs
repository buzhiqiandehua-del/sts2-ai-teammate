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

        /// <summary>PURE: true only for a genuine remote Host/Client room (never local/fake/replay).</summary>
        public static bool IsRealRemoteMultiplayer(ObserverRuntimeInfo info)
        {
            if (info == null) return false;
            // Directive #5.177 Task 1: our own loopback duo host is NEVER a remote room, no matter
            // what NetGameType reports (it reports Host). Without this the AI/AutoClimb paths were
            // switched off mid-Neow and the run deadlocked on the relic pick.
            // Directive #5.183 P0: during RunStart / InitializeNewRun / SetUpNewMultiplayer the
            // RunState.Players roster may still be empty and IsSingleplayerOrFakeMultiplayer can
            // still report its default. The net service type is available much earlier, so trust
            // the transport signal directly: Client(3) always, Host(2) unless it is our own
            // LocalDuoHost loopback room. Waiting for the roster let RunStartIdentityToP1
            // impersonate the host and got the client kicked (1202 AppInternalError).
            if (info.IsLocalDuoHostActive) return false;
            if (!info.HasNetService) return false;
            if (info.NetGameType == 3) return true;
            if (info.NetGameType == 2) return true;
            if (info.IsSingleplayerOrFakeMultiplayer) return false;
            // 3+ players in a net service without an explicit multi-AI host => remote humans.
            if (info.PlayerCount >= 3) return true;
            return false;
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
        /// </summary>
        public static bool IsVanillaSingleplayerSilent()
        {
            try
            {
                bool isHeadlessOrAuto = HeadlessClimbRuntime.IsHeadlessActive || LocalDuoHost.IsDualAiTestEnv();
                if (isHeadlessOrAuto) return false;
                ObserverRuntimeInfo info = DetectRuntime();
                return IsVanillaSingleplayerSilent(info, isHeadlessOrAuto);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Live wrapper: reads current game state reflectively (never throws) and delegates to the pure decision.</summary>
        public static bool IsObserverOnlyActive()
        {
            ObserverRuntimeInfo rt = DetectRuntime();
            LastDetectedRealRemote = IsRealRemoteMultiplayer(rt);
            LastDetectedPartySize = rt.PlayerCount;
            ObserverModeConfig cfg = new ObserverModeConfig();
            cfg.ObserverOnlyMode = ObserverOnlyModeRaw;
            cfg.AutoObserverInRemoteMultiplayer = AutoObserverInRemoteMultiplayer;
            bool active = IsObserverOnlyActive(cfg, rt);
            LogDiagnostics(active, rt);
            return active;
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
        public static bool IsAiControlledNetId(ulong netId, bool observerActive, bool localDuoActive, ulong botNetId)
        {
            if (observerActive) return false;             // unconditional remote-human protection
            if (netId == 0) return false;
            if (!localDuoActive) return false;
            return botNetId != 0 && netId == botNetId;
        }

        /// <summary>
        /// PURE overload used by unit tests: pass a roster slot net id plus runtime signals.
        /// </summary>
        public static bool IsAiControlledNetId(ulong netId, ObserverRuntimeInfo info)
        {
            if (info == null) return false;
            return IsAiControlledNetId(netId, IsObserverOnlyActive(new ObserverModeConfig(), info),
                info.IsLocalDuoHostActive, 2UL);
        }

        /// <summary>
        /// Live net-id reader. Returns false in observer mode without exception, before touching
        /// any game state. The only AI-controlled net id in this mod is the LocalDuoHost bot.
        /// </summary>
        public static bool IsAiControlledNetId(ulong netId)
        {
            if (IsObserverOnlyActive()) return false;
            if (netId == 0) return false;
            try
            {
                if (!LocalDuoHost.IsLocalDuoHostActive) return false;
                return netId == LocalDuoHost.BotNetId;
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
                PropertyInfo p = player.GetType().GetProperty("NetId",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p == null) return false;
                object v = p.GetValue(player, null);
                if (v == null) return false;
                return IsAiControlledNetId(Convert.ToUInt64(v));
            }
            catch { return false; }
        }

        private static string _lastDiagSignature;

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
                string sig = (active ? "1" : "0") + "|" + reason + "|" + (rt.IsLocalDuoHostActive ? "1" : "0")
                    + "|" + rt.NetGameType + "|" + rt.PlayerCount;
                if (sig == _lastDiagSignature) return;
                _lastDiagSignature = sig;
                string line = string.Format(
                    "[AiTeammate][Observer] active={0} reason={1} localDuo={2} netType={3} party={4}",
                    active, reason, rt.IsLocalDuoHostActive, rt.NetGameType, Math.Max(1, rt.PlayerCount));
                try { BattleTraceRecorder.SafePrint(line); }
                catch { Console.WriteLine(line); }
            }
            catch { }
        }

        /// <summary>Reflective, fail-safe runtime detection. No hard type dependency on RunManager in tests.</summary>
        public static ObserverRuntimeInfo DetectRuntime()
        {
            ObserverRuntimeInfo info = new ObserverRuntimeInfo();
            try
            {
                var rmType = typeof(MegaCrit.Sts2.Core.Runs.RunManager);
                var instProp = rmType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object rm = instProp != null ? instProp.GetValue(null, null) : null;
                if (rm == null) return info;

                var netProp = rmType.GetProperty("NetService",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object net = netProp != null ? netProp.GetValue(rm, null) : null;
                info.HasNetService = net != null;
                if (net != null)
                {
                    var typeProp = net.GetType().GetProperty("Type",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object tv = typeProp != null ? typeProp.GetValue(net, null) : null;
                    if (tv != null)
                    {
                        try { info.NetGameType = Convert.ToInt32(tv); }
                        catch { info.NetGameType = 0; }
                    }
                }
                var spProp = rmType.GetProperty("IsSingleplayerOrFakeMultiplayer",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (spProp != null)
                {
                    object sp = spProp.GetValue(rm, null);
                    if (sp is bool) info.IsSingleplayerOrFakeMultiplayer = (bool)sp;
                }
                // #5.177 Task 1.2: consult LocalDuoHost's own state (Godot-free static, never throws)
                // so our loopback human+AI duo is not mistaken for a remote room.
                info.IsLocalDuoHostActive = DetectLocalDuoHost(net);
                var stProp = rmType.GetProperty("State",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object state = stProp != null ? stProp.GetValue(rm, null) : null;
                if (state == null)
                {
                    var stMethod = rmType.GetMethod("DebugOnlyGetState",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (stMethod != null) state = stMethod.Invoke(rm, null);
                }
                info.HasRunState = state != null;
                if (state != null)
                {
                    var plProp = state.GetType().GetProperty("Players",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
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
