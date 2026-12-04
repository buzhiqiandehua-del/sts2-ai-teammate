// Directive #5.191 Task 1 - headless P2 auto-flag fail-safe (MEMORY ONLY).
//
// Failure being fixed: a daytime remote session saved all seven P2 auto-flags as false in
// mods/AiTeammate/aiteammate_settings.json. The headless batch then loaded those false values,
// P1 kept voting but P2 never did, and 40/40 runs died at the act-1 map screen (STALL_ABORT).
//
// Contract:
//   * Only when HeadlessClimbRuntime.IsHeadlessActive AND AITEAMMATE_FAST_CLIMB=1 AND this is not
//     a real remote room / ObserverMode session, the seven flags are forced TRUE IN MEMORY.
//   * The disk settings file is never rewritten with those forced values: SaveSettings refuses
//     while ForcedThisProcess is true, and TryWriteSettingsIfAllowed is the pure, testable gate.
//   * Rendered play, remote co-op and ObserverMode see zero change: ShouldForceInMemory is false.
//
// Godot-free and side-effect-free except for the two explicit opt-in IO helpers, so the offline
// unit suite can exercise the whole decision chain.

using System;
using System.IO;

namespace AiTeammate
{
    public static class HeadlessAutoFlags5_191
    {
        public const string EnvFastClimb = "AITEAMMATE_FAST_CLIMB";
        public const string ForcedLogLine =
            "[AiTeammate][Headless] auto-flags forced in-memory=true (disk settings preserved)";

        public static readonly string[] AutoFlagNames = new string[]
        {
            "autoRouteFollowEnabled",
            "autoCardRewardEnabled",
            "autoEventEnabled",
            "autoRestSiteEnabled",
            "autoNeowEnabled",
            "autoShopEnabled",
            "shopCardRemovalEnabled"
        };

        /// <summary>True while this process is running with the in-memory override installed.</summary>
        public static bool ForcedThisProcess;

        /// <summary>PURE: AITEAMMATE_FAST_CLIMB accepts the same truthy spellings as the headless env.</summary>
        public static bool IsFastClimbEnabled(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            string v = raw.Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes" || v == "on";
        }

        /// <summary>
        /// PURE: the complete gate. Remote rooms and observer sessions are explicitly excluded even
        /// when the process happens to be headless, so zero-intrusion isolation is never weakened.
        /// </summary>
        public static bool ShouldForceInMemory(bool headlessActive, bool fastClimbEnabled,
            ObserverModeConfig cfg, ObserverRuntimeInfo runtime)
        {
            if (!headlessActive || !fastClimbEnabled) return false;
            if (ObserverMode.IsRealRemoteMultiplayer(runtime)) return false;
            return !ObserverMode.IsObserverOnlyActive(cfg, runtime);
        }

        /// <summary>PURE: seven flags, original order, all set to true when forced.</summary>
        public static bool[] ResolveFlags(bool[] diskFlags, bool force)
        {
            bool[] result = new bool[AutoFlagNames.Length];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = force ? true : (diskFlags != null && i < diskFlags.Length && diskFlags[i]);
            }
            return result;
        }

        /// <summary>
        /// The disk-write gate. A forced headless session NEVER persists the in-memory values,
        /// including when a UI callback reaches SaveSettings during the batch.
        /// </summary>
        public static bool ShouldWriteDisk(bool forceInMemory)
        {
            return !forceInMemory;
        }

        /// <summary>Opt-in helper for tests: writes only when the gate allows it.</summary>
        public static bool TryWriteSettingsIfAllowed(string path, string json, bool forceInMemory)
        {
            if (!ShouldWriteDisk(forceInMemory)) return false;
            if (string.IsNullOrEmpty(path)) return false;
            File.WriteAllText(path, json);
            return true;
        }

        /// <summary>Test hook: forget the process-wide latch between scenarios.</summary>
        public static void ResetForTests()
        {
            ForcedThisProcess = false;
        }
    }
}
