// Directive #5.187 — Headless AutoClimb runtime support.
//
// Everything in this file is INERT unless HeadlessClimbRuntime.IsHeadlessActive is true
// (AITEAMMATE_HEADLESS=1 or Godot's DisplayServer reports "headless"). Rendered gameplay and the
// #5.184/#5.185 remote co-op ObserverMode paths never observe a behavioural change: every entry
// point below early-returns, and the only Harmony patches installed by this directive (Cmd.Wait
// duration clamping) are applied at runtime only when headless is active.
//
// Design notes:
//  * All parsing / JSON / math helpers are pure static functions with no Godot dependency so the
//    offline unit suite (tests/test_5_187_unit.cs) can exercise them without a running engine.
//  * Godot / sts2 touches (Quit, ReturnToMainMenu, DisplayServer.GetName) are wrapped in
//    try/catch and are only reachable from the live runtime path, never from the helpers.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
// Godot also defines a type named Environment; every ambient read in this file must hit System.
using Environment = System.Environment;

namespace AiTeammate
{
    public static class HeadlessClimbRuntime
    {
        // ---------------------------------------------------------------- env contracts
        public const string EnvHeadless = "AITEAMMATE_HEADLESS";
        public const string EnvTimeScale = "AITEAMMATE_TIMESCALE";
        public const string EnvMaxRuns = "AITEAMMATE_MAX_RUNS";
        public const string EnvMaxFloors = "AITEAMMATE_MAX_FLOORS";
        public const string EnvStallTimeout = "AITEAMMATE_STALL_TIMEOUT_SEC";
        public const string EnvSummaryPath = "AITEAMMATE_SUMMARY_PATH";
        public const string EnvSeedBase = "AITEAMMATE_SEED_BASE";
        public const string EnvMaxBattles = "AITEAMMATE_MAX_BATTLES";
        public const string EnvSnapshotId = "AITEAMMATE_SNAPSHOT_ID";
        public const string EnvPinnedSnapshotDir = "AITEAMMATE_PINNED_SNAPSHOT_DIR";

        // ---------------------------------------------------------------- tuning constants
        public const double DefaultHeadlessTimeScale = 8.0;
        public const double MinTimeScale = 1.0;
        public const double MaxTimeScale = 20.0;
        public const double FastWaitCapSeconds = 0.01;
        public const double DefaultStallTimeoutSec = 90.0;
        public const double QuitGraceSeconds = 3.0;
        public const double StallRecoverGraceSeconds = 45.0;

        /// <summary>Any wait longer than this is clamped down to <see cref="FastWaitCapSeconds"/>.</summary>
        public const double FastWaitThresholdSeconds = 0.05;

        public const string ResultWin = "win";
        public const string ResultLose = "lose";
        public const string ResultStall = "stall";
        public const string ResultFloorCap = "floorcap";

        private static readonly object _lock = new object();

        private static bool _headlessResolved;
        private static bool _headlessValue;
        private static bool _quitInvoked;

        private static int _completedRuns;
        private static int _runIndex;
        private static bool _runActive;
        private static double _runStartSec;
        private static double _lastProgressSec;
        private static string _lastProgressReason = "boot";
        private static int _battlesThisRun;
        private static int _turnsThisRun;
        private static double _hpLossThisRun;
        private static int _combatStartTeamHp = -1;
        private static int _lastAct;
        private static int _lastFloor;
        private static string _p1Char = "?";
        private static string _p2Char = "?";
        private static bool _stallRecovering;
        private static bool _stallAbortActive;
        private static double _stallRecoverDeadlineSec;

        public static bool IsStallAbortActive
        {
            get
            {
                lock (_lock)
                {
                    return _stallRecovering || _stallAbortActive;
                }
            }
        }

        public static void ClearStallAbortFlag()
        {
            lock (_lock)
            {
                _stallAbortActive = false;
            }
        }
        private static double _quitDeadlineSec;
        private static bool _pendingQuit;
        private static System.Threading.Timer _exitTimer;
        private static string _lastWrittenResult;

        private static int _maxRunsCache = -1;
        private static int _maxFloorsCache = -1;
        private static int _maxBattlesCache = -1;
        private static double _stallTimeoutCache = -1.0;

        /// <summary>Optional live context (room / screen / floor) used by the stall log line.</summary>
        public static Func<string> ContextProvider;

        // ================================================================ headless detection

        public static bool IsHeadlessActive
        {
            get
            {
                if (_headlessResolved) return _headlessValue;
                _headlessValue = ComputeHeadlessActive();
                _headlessResolved = true;
                return _headlessValue;
            }
        }

        private static bool ComputeHeadlessActive()
        {
            string raw = ReadEnv(EnvHeadless);
            if (!string.IsNullOrEmpty(raw))
            {
                string v = raw.Trim().ToLowerInvariant();
                if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
                // An explicit 0/false WINS over everything else so a rendered run can never be
                // mistaken for headless (and a CI batch can never silently fall back to a window).
                if (v == "0" || v == "false" || v == "no" || v == "off") return false;
            }
            return HasHeadlessCommandLine();
        }

        /// <summary>
        /// Godot selects the "headless" DisplayServer when launched with --headless (or an explicit
        /// --display-driver headless). Reading the process command line is pure .NET and cannot
        /// fault, whereas DisplayServer.GetName() performs a native call that HARD-CRASHES with an
        /// access violation outside a live engine (verified: 0xC0000005 in the offline unit host),
        /// which try/catch cannot intercept. The live game path logs the real DisplayServer name
        /// once at mod init (see AiTeammateMod) so the headless assertion stays observable.
        /// </summary>
        public static bool HasHeadlessCommandLine()
        {
            try
            {
                string[] argv = Environment.GetCommandLineArgs();
                if (argv == null) return false;
                for (int i = 0; i < argv.Length; i++)
                {
                    string a = argv[i] == null ? "" : argv[i].Trim();
                    if (a.Length == 0) continue;
                    if (string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase)) return true;
                    if (string.Equals(a, "--display-driver", StringComparison.OrdinalIgnoreCase)
                        && i + 1 < argv.Length && ContainsHeadless(argv[i + 1])) return true;
                    if (a.StartsWith("--display-driver=", StringComparison.OrdinalIgnoreCase)
                        && ContainsHeadless(a.Substring("--display-driver=".Length))) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool ContainsHeadless(string s)
        {
            return !string.IsNullOrEmpty(s) && s.IndexOf("headless", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Safe only from inside a live engine (that is where it is called from — mod init logs it
        /// once so the headless assertion is observable in godot.log). Never call this from an
        /// offline host: the native call faults uncatchably.
        /// </summary>
        public static string DescribeDisplayServer()
        {
            try { return DisplayServer.GetName(); } catch { return "unavailable"; }
        }

        /// <summary>Test hook: forget cached env / DisplayServer resolution.</summary>
        public static void ResetForTests()
        {
            lock (_lock)
            {
                _headlessResolved = false;
                _headlessValue = false;
                _quitInvoked = false;
                _completedRuns = 0;
                _runIndex = 0;
                _runActive = false;
                _runStartSec = 0.0;
                _lastProgressSec = 0.0;
                _lastProgressReason = "boot";
                _battlesThisRun = 0;
                _turnsThisRun = 0;
                _hpLossThisRun = 0.0;
                _combatStartTeamHp = -1;
                _lastAct = 0;
                _lastFloor = 0;
                _p1Char = "?";
                _p2Char = "?";
                _stallRecovering = false;
                _stallAbortActive = false;
                _stallRecoverDeadlineSec = 0.0;
                _quitDeadlineSec = 0.0;
                _pendingQuit = false;
                _lastWrittenResult = null;
                _maxRunsCache = -1;
                _maxFloorsCache = -1;
                _maxBattlesCache = -1;
                _stallTimeoutCache = -1.0;
            }
        }

        // ================================================================ pure helpers

        public static double ClampTimeScale(double ts)
        {
            if (double.IsNaN(ts)) return MinTimeScale;
            if (ts < MinTimeScale) return MinTimeScale;
            if (ts > MaxTimeScale) return MaxTimeScale;
            return ts;
        }

        /// <summary>Parses AITEAMMATE_TIMESCALE; returns <paramref name="fallback"/> (already clamped) when absent/garbage.</summary>
        public static double ParseTimeScale(string raw, double fallback)
        {
            double fb = ClampTimeScale(fallback);
            if (string.IsNullOrEmpty(raw)) return fb;
            double ts;
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out ts)) return fb;
            if (double.IsNaN(ts) || double.IsInfinity(ts)) return fb;
            return ClampTimeScale(ts);
        }

        public static int ParseIntBounded(string raw, int fallback, int min, int max)
        {
            int fb = fallback;
            if (fb < min) fb = min;
            if (fb > max) fb = max;
            if (string.IsNullOrEmpty(raw)) return fb;
            int v;
            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return fb;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        public static double ParseDoubleBounded(string raw, double fallback, double min, double max)
        {
            double fb = fallback;
            if (fb < min) fb = min;
            if (fb > max) fb = max;
            if (string.IsNullOrEmpty(raw)) return fb;
            double v;
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return fb;
            if (double.IsNaN(v) || double.IsInfinity(v)) return fb;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        /// <summary>Stall math kept pure so the watchdog can be unit-tested without a clock.</summary>
        public static bool ShouldTriggerStall(double lastProgressSec, double nowSec, double timeoutSec)
        {
            if (timeoutSec <= 0.0) return false;
            if (nowSec < lastProgressSec) return false;
            return (nowSec - lastProgressSec) >= timeoutSec;
        }

        public static bool ShouldQuitAfterRun(int completedRuns, int maxRuns)
        {
            if (maxRuns <= 0) return false;
            return completedRuns >= maxRuns;
        }

        /// <summary>True when a wait of <paramref name="seconds"/> should be clamped in headless mode.</summary>
        public static bool ShouldClampWait(double seconds)
        {
            return seconds > FastWaitThresholdSeconds;
        }

        public static double ClampWaitDuration(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 0.0) return 0.0;
            if (seconds <= FastWaitThresholdSeconds) return seconds;
            return FastWaitCapSeconds;
        }

        // ================================================================ summary JSONL

        public static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        public static string UtcStamp()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Builds exactly one line of headless_runs.jsonl. Field order is stable so the Python
        /// supervisor and the RL trainer can both parse it without a real JSON dependency.
        /// </summary>
        public static string BuildRunRecordJson(
            string ts,
            int runIdx,
            string p1Char,
            string p2Char,
            string result,
            int act,
            int floor,
            int battles,
            double avgHpLoss,
            double durationSec,
            string reason,
            int partySize = 2,
            string p3Char = null,
            string p4Char = null)
        {
            return BuildRunRecordJson(ts, runIdx, p1Char, p2Char, result, act, floor, battles, avgHpLoss, durationSec, reason, partySize, p3Char, p4Char, 0, null);
        }

        public static string BuildRunRecordJson(
            string ts,
            int runIdx,
            string p1Char,
            string p2Char,
            string result,
            int act,
            int floor,
            int battles,
            double avgHpLoss,
            double durationSec,
            string reason,
            int partySize,
            string p3Char,
            string p4Char,
            int turns,
            string snapshotId)
        {
            if (string.IsNullOrEmpty(ts)) ts = UtcStamp();
            if (string.IsNullOrEmpty(result)) result = ResultStall;
            if (string.IsNullOrEmpty(p1Char)) p1Char = "?";
            if (string.IsNullOrEmpty(p2Char)) p2Char = "?";
            if (battles < 0) battles = 0;
            if (turns < 0) turns = 0;
            if (avgHpLoss < 0.0) avgHpLoss = 0.0;
            if (durationSec < 0.0) durationSec = 0.0;
            if (partySize < 2) partySize = 2;

            StringBuilder sb = new StringBuilder(384);
            sb.Append("{\"ts\":\"").Append(EscapeJson(ts)).Append("\"");
            sb.Append(",\"run_idx\":").Append(runIdx.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"party_size\":").Append(partySize.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"p1_char\":\"").Append(EscapeJson(p1Char)).Append("\"");
            sb.Append(",\"p2_char\":\"").Append(EscapeJson(p2Char)).Append("\"");
            if (!string.IsNullOrEmpty(p3Char)) sb.Append(",\"p3_char\":\"").Append(EscapeJson(p3Char)).Append("\"");
            if (!string.IsNullOrEmpty(p4Char)) sb.Append(",\"p4_char\":\"").Append(EscapeJson(p4Char)).Append("\"");
            sb.Append(",\"result\":\"").Append(EscapeJson(result)).Append("\"");
            sb.Append(",\"act\":").Append(act.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"floor\":").Append(floor.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"battles\":").Append(battles.ToString(CultureInfo.InvariantCulture));
            if (turns > 0) sb.Append(",\"turns\":").Append(turns.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"avg_hp_loss\":").Append(avgHpLoss.ToString("0.0", CultureInfo.InvariantCulture));
            sb.Append(",\"duration_sec\":").Append(durationSec.ToString("0.0", CultureInfo.InvariantCulture));
            sb.Append(",\"reason\":\"").Append(EscapeJson(reason)).Append("\"");
            if (!string.IsNullOrEmpty(snapshotId)) sb.Append(",\"snapshot_id\":\"").Append(EscapeJson(snapshotId)).Append("\"");
            sb.Append("}");
            return sb.ToString();
        }

        public static string ResolveSummaryPath()
        {
            string custom = ReadEnv(EnvSummaryPath);
            if (!string.IsNullOrEmpty(custom))
            {
                try
                {
                    string dir = Path.GetDirectoryName(custom);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                catch { }
                return custom;
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string fallbackDir = Path.Combine(Path.Combine(appData, "SlayTheSpire2"), "logs");
            try
            {
                if (!Directory.Exists(fallbackDir)) Directory.CreateDirectory(fallbackDir);
            }
            catch { }
            return Path.Combine(fallbackDir, "headless_runs.jsonl");
        }

        private static void AppendSummaryLine(string line)
        {
            try
            {
                string path = ResolveSummaryPath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                // #5.187: Encoding.UTF8 emits a BOM on file creation, which makes the FIRST line of
                // headless_runs.jsonl unparseable for a strict json.loads() consumer. Always write
                // UTF-8 without preamble so every line is independently valid JSON.
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log("[AiTeammate][Headless] summary-write-failed: " + ex.Message);
            }
        }

        // ================================================================ env-backed settings

        public static double ResolveHeadlessTimeScale()
        {
            return ParseTimeScale(ReadEnv(EnvTimeScale), DefaultHeadlessTimeScale);
        }

        public static int MaxRuns
        {
            get
            {
                int cached = _maxRunsCache;
                if (cached >= 0) return cached;
                int v = ParseIntBounded(ReadEnv(EnvMaxRuns), 0, 0, 1000000);
                _maxRunsCache = v;
                return v;
            }
        }

        public static int MaxFloors
        {
            get
            {
                int cached = _maxFloorsCache;
                if (cached >= 0) return cached;
                int v = ParseIntBounded(ReadEnv(EnvMaxFloors), 0, 0, 1000000);
                _maxFloorsCache = v;
                return v;
            }
        }

        public static int MaxBattles
        {
            get
            {
                int cached = _maxBattlesCache;
                if (cached >= 0) return cached;
                int v = ParseIntBounded(ReadEnv(EnvMaxBattles), 0, 0, 1000000);
                _maxBattlesCache = v;
                return v;
            }
        }

        public static string ResolveCurrentSnapshotId()
        {
            string sid = ReadEnv(EnvSnapshotId);
            if (!string.IsNullOrEmpty(sid)) return sid.Trim();
            string pinnedDir = ReadEnv(EnvPinnedSnapshotDir);
            if (!string.IsNullOrEmpty(pinnedDir))
            {
                try { return Path.GetFileName(pinnedDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
                catch { }
            }
            return null;
        }

        public static double StallTimeoutSec
        {
            get
            {
                double cached = _stallTimeoutCache;
                if (cached > 0.0) return cached;
                double v = ParseDoubleBounded(ReadEnv(EnvStallTimeout), DefaultStallTimeoutSec, 5.0, 3600.0);
                _stallTimeoutCache = v;
                return v;
            }
        }

        public static int CompletedRuns { get { return _completedRuns; } }
        public static bool PendingQuit { get { return _pendingQuit; } }
        public static bool IsRunActive { get { return _runActive; } }
        public static double LastProgressSec { get { return _lastProgressSec; } }

        /// <summary>
        /// #5.244: When AITEAMMATE_SEED_BASE is set to an integer B, returns (B + CompletedRuns)
        /// for deterministic same-seed A/B evaluation across draft modes; otherwise null.
        /// </summary>
        public static string ResolveSeedForRun(out int numericSeed)
        {
            numericSeed = 0;
            string raw = ReadEnv(EnvSeedBase);
            if (string.IsNullOrEmpty(raw)) return null;
            int baseSeed;
            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out baseSeed))
            {
                return null;
            }
            numericSeed = unchecked(baseSeed + _completedRuns);
            return numericSeed.ToString(CultureInfo.InvariantCulture);
        }

        // ================================================================ run lifecycle

        public static void OnRunEntered(string p1Char, string p2Char)
        {
            if (!IsHeadlessActive) return;
            lock (_lock)
            {
                Act2Snapshot5_200.ResetForNewRun();
                Act1BossSnapshot5_228.ResetForNewRun();
                Act2BossSnapshot5_233.ResetForNewRun();
                Act3Snapshot5_233.ResetForNewRun();
                _runIndex = _completedRuns + 1;
                _runActive = true;
                _runStartSec = NowSec();
                _lastProgressSec = _runStartSec;
                _lastProgressReason = "run_start";
                _battlesThisRun = 0;
                _turnsThisRun = 0;
                _hpLossThisRun = 0.0;
                _combatStartTeamHp = -1;
                _lastAct = 0;
                _lastFloor = 0;
                _p1Char = string.IsNullOrEmpty(p1Char) ? "?" : p1Char;
                _p2Char = string.IsNullOrEmpty(p2Char) ? "?" : p2Char;
                _stallRecovering = false;
                _stallAbortActive = false;
                _stallRecoverDeadlineSec = 0.0;
                _lastWrittenResult = null;
            }
            Log(string.Format(
                "[AiTeammate][Headless] run_start idx={0} p1={1} p2={2} timescale={3:F1} max_runs={4} max_floors={5} summary={6}",
                _runIndex, _p1Char, _p2Char, ResolveHeadlessTimeScale(), MaxRuns, MaxFloors, ResolveSummaryPath()));
        }

        public static void NotifyProgress(string reason)
        {
            if (!IsHeadlessActive) return;
            lock (_lock)
            {
                if (!_runActive) return;
                _lastProgressSec = NowSec();
                _lastProgressReason = string.IsNullOrEmpty(reason) ? "progress" : reason;
            }
        }

        public static void OnFloorProgress(int act, int floor)
        {
            if (!IsHeadlessActive) return;
            bool floorChanged = false;
            lock (_lock)
            {
                if (!_runActive) return;
                if (act != _lastAct || floor != _lastFloor)
                {
                    _lastAct = act;
                    _lastFloor = floor;
                    _lastProgressSec = NowSec();
                    _lastProgressReason = "floor=" + floor;
                    floorChanged = true;
                }
            }
            if (!floorChanged) return;

            int cap = MaxFloors;
            if (act >= 1 && Act1BossSnapshot5_228.IsAct1BossCurriculumActive())
            {
                // #5.233 Task 2.2: feed winning Act 1 Boss decks back into Act2Snapshots before early-stop.
                if (act == 1)
                {
                    string feedSnapDir;
                    if (Act2Snapshot5_200.TryCaptureAct2Snapshot(act, floor, _p1Char, _p2Char, null, null, out feedSnapDir))
                    {
                        Log("[AiTeammate][Headless] act2-snapshot-saved dir=" + feedSnapDir);
                    }
                }
                Log(string.Format("[AiTeammate][Headless] act1-boss-curriculum cleared act={0} floor={1} -> ending run as win", act, floor));
                OnRunFinished(ResultWin, "act1_boss_cleared", act, floor);
                return;
            }
            if (act >= 2)
            {
                // #5.233 Task 2.1: capture Act 3 opening snapshot BEFORE Act 2 Boss early-stop.
                string act3SnapDir;
                if (Act3Snapshot5_233.TryCaptureAct3Snapshot(act, floor, _p1Char, _p2Char, null, null, out act3SnapDir))
                {
                    Log("[AiTeammate][Act3Snap] captured dir=" + act3SnapDir);
                }
                if (Act2BossSnapshot5_233.IsAct2BossCurriculumActive())
                {
                    Log(string.Format("[AiTeammate][Headless] act2-boss-curriculum cleared act={0} floor={1} -> ending run as win", act, floor));
                    OnRunFinished(ResultWin, "act2_boss_cleared", act, floor);
                    return;
                }
            }
            if (act == 0 && floor >= 14 && floor <= 16)
            {
                string bossSnapDir;
                if (Act1BossSnapshot5_228.TryCaptureAct1BossSnapshot(act, floor, _p1Char, _p2Char, null, null, out bossSnapDir))
                {
                    Log("[AiTeammate][Headless] act1-boss-snapshot-saved dir=" + bossSnapDir);
                }
            }
            if (act == 1)
            {
                string snapDir;
                if (Act2Snapshot5_200.TryCaptureAct2Snapshot(act, floor, _p1Char, _p2Char, null, null, out snapDir))
                {
                    Log("[AiTeammate][Headless] act2-snapshot-saved dir=" + snapDir);
                }
                if (floor >= 29 && floor <= 31)
                {
                    string act2BossSnapDir;
                    if (Act2BossSnapshot5_233.TryCaptureAct2BossSnapshot(act, floor, _p1Char, _p2Char, null, null, out act2BossSnapDir))
                    {
                        Log("[AiTeammate][Act2BossSnap] captured dir=" + act2BossSnapDir);
                    }
                }
            }
            if (cap > 0 && floor >= cap)
            {
                Log(string.Format("[AiTeammate][Headless] floor cap reached floor={0} cap={1} -> ending run", floor, cap));
                OnRunFinished(ResultFloorCap, "max_floors_cap", act, floor);
            }
        }

        public static void OnCombatStarted(int teamHp)
        {
            if (!IsHeadlessActive) return;
            lock (_lock)
            {
                if (!_runActive) return;
                _stallAbortActive = false;
                _combatStartTeamHp = teamHp;
                _lastProgressSec = NowSec();
                _lastProgressReason = "combat_start";
            }
        }

        public static void OnCombatEnded(int teamHp)
        {
            OnCombatEnded(teamHp, 0, true);
        }

        public static void OnCombatEnded(int teamHp, int combatTurns, bool combatWon)
        {
            if (!IsHeadlessActive) return;
            bool hitBattleCap = false;
            int actOut = 0;
            int floorOut = 0;
            lock (_lock)
            {
                if (!_runActive) return;
                _battlesThisRun++;
                if (combatTurns > 0) _turnsThisRun += combatTurns;
                if (_combatStartTeamHp >= 0 && teamHp >= 0)
                {
                    int loss = _combatStartTeamHp - teamHp;
                    if (loss < 0) loss = 0;
                    _hpLossThisRun += loss;
                }
                _combatStartTeamHp = -1;
                _lastProgressSec = NowSec();
                _lastProgressReason = "combat_end";
                int battleCap = MaxBattles;
                if (combatWon && battleCap > 0 && _battlesThisRun >= battleCap)
                {
                    hitBattleCap = true;
                    actOut = _lastAct;
                    floorOut = _lastFloor;
                }
            }
            if (hitBattleCap)
            {
                try
                {
                    if (actOut <= 0 || floorOut <= 0)
                    {
                        var rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                        if (rs != null)
                        {
                            if (actOut <= 0) actOut = rs.CurrentActIndex;
                            if (floorOut <= 0) floorOut = rs.TotalFloor;
                        }
                    }
                }
                catch { }
                Log(string.Format("[AiTeammate][Headless] battle cap reached battles={0} cap={1} -> ending run as win", _battlesThisRun, MaxBattles));
                OnRunFinished(ResultWin, "max_battles_reached", actOut, floorOut);
            }
        }

        /// <summary>
        /// Finalises the current run: one JSONL line, run counter, and (when the budget is spent at
        /// the floor cap) a pending clean quit. Safe to call more than once per run.
        /// </summary>
        public static void OnRunFinished(string result, string reason, int act, int floor)
        {
            if (!IsHeadlessActive) return;
            string line;
            int idx;
            string p1;
            string p2;
            int battles;
            int turns;
            double avgHp;
            double duration;
            lock (_lock)
            {
                if (!_runActive) return;
                _runActive = false;
                _completedRuns++;
                idx = _runIndex;
                p1 = _p1Char;
                p2 = _p2Char;
                battles = _battlesThisRun;
                turns = _turnsThisRun;
                avgHp = _battlesThisRun > 0 ? (_hpLossThisRun / _battlesThisRun) : 0.0;
                duration = NowSec() - _runStartSec;
                if (duration < 0.0) duration = 0.0;
                if (act <= 0 && _lastAct > 0) act = _lastAct;
                if (floor <= 0 && _lastFloor > 0) floor = _lastFloor;
                try
                {
                    if (act <= 0 || floor <= 0)
                    {
                        var rsPos = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                        if (rsPos != null)
                        {
                            if (act <= 0) act = rsPos.CurrentActIndex;
                            if (floor <= 0) floor = rsPos.TotalFloor;
                        }
                    }
                }
                catch { }
                _lastWrittenResult = result;
                int partySize = LocalSquadManager5_209.ResolveActivePartySize();
                string p3 = null, p4 = null;
                try
                {
                    var rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                    if (rs != null && rs.Players != null)
                    {
                        if (rs.Players.Count >= 3 && rs.Players[2] != null && rs.Players[2].Character != null && rs.Players[2].Character.Id != null)
                            p3 = rs.Players[2].Character.Id.Entry;
                        if (rs.Players.Count >= 4 && rs.Players[3] != null && rs.Players[3].Character != null && rs.Players[3].Character.Id != null)
                            p4 = rs.Players[3].Character.Id.Entry;
                    }
                }
                catch { }
                string snapId = ResolveCurrentSnapshotId();
                line = BuildRunRecordJson(UtcStamp(), idx, p1, p2, result, act, floor, battles, avgHp, duration, reason, partySize, p3, p4, turns, snapId);
                AppendSummaryLine(line);
            }
            Log("[AiTeammate][Headless] run_end " + line);
            PairwiseReranker5_315.LogHeadlessRunSummaryIfEnabled();

            bool wantQuit = string.Equals(result, ResultFloorCap, StringComparison.Ordinal)
                || ShouldQuitAfterRun(_completedRuns, MaxRuns);
            if (wantQuit) RequestQuit(reason);
        }

        // ================================================================ stall watchdog + quit

        public static void Tick(double nowSec)
        {
            if (!IsHeadlessActive) return;

            if (_pendingQuit)
            {
                if (nowSec >= _quitDeadlineSec && _quitDeadlineSec > 0.0) PerformQuit();
                return;
            }

            if (!_runActive) return;

            if (_stallRecovering)
            {
                if (_stallRecoverDeadlineSec > 0.0 && nowSec >= _stallRecoverDeadlineSec)
                {
                    Log(string.Format("[AiTeammate][Headless] STALL_ABORT recovery-timeout elapsed -> quitting for supervisor restart (floor={0})", _lastFloor));
                    RequestQuit("stall_recovery_timeout");
                }
                return;
            }

            double timeout = StallTimeoutSec;
            double last;
            string lastReason;
            lock (_lock)
            {
                last = _lastProgressSec;
                lastReason = _lastProgressReason;
            }
            if (ShouldTriggerStall(last, nowSec, timeout))
            {
                HandleStall(nowSec, timeout, lastReason);
            }
        }

        public static string ClassifyRunOutcome(bool isVictory, bool isStallAbort)
        {
            if (isVictory) return ResultWin;
            if (isStallAbort) return ResultStall;
            return ResultLose;
        }

        private static bool IsRunVictoryDetected()
        {
            try
            {
                var rm = MegaCrit.Sts2.Core.Runs.RunManager.Instance;
                if (rm != null)
                {
                    if (rm.WinTime > 0) return true;
                    if (rm.History != null && rm.History.Win) return true;
                }
            }
            catch { }
            return false;
        }

        private static void HandleStall(double nowSec, double timeout, string lastReason)
        {
            if (IsRunVictoryDetected())
            {
                Log(string.Format(
                    "[AiTeammate][Headless] STALL_GUARD_VICTORY floor={0} act={1} -> recording win instead of stall",
                    _lastFloor, _lastAct));
                try
                {
                    var csWin = MegaCrit.Sts2.Core.Combat.CombatManager.Instance != null
                        ? MegaCrit.Sts2.Core.Combat.CombatManager.Instance.DebugOnlyGetState()
                        : null;
                    BattleTraceRecorder.EndBattle("win", csWin);
                }
                catch { }
                FlushTraces("win");
                OnRunFinished(ResultWin, "victory", _lastAct, _lastFloor);
                if (_pendingQuit) return;
                lock (_lock)
                {
                    _stallRecovering = true;
                    _stallRecoverDeadlineSec = nowSec + StallRecoverGraceSeconds;
                }
                try
                {
                    NGame g = NGame.Instance;
                    if (g != null && GodotObject.IsInstanceValid(g))
                    {
                        g.ReturnToMainMenu();
                    }
                }
                catch { }
                return;
            }

            string ctx = "";
            try { if (ContextProvider != null) ctx = ContextProvider(); } catch { }
            Log(string.Format(
                "[AiTeammate][Headless] STALL_ABORT floor={0} act={1} elapsed={2:F1}s timeout={3:F0}s last_progress={4} ctx={5}",
                _lastFloor, _lastAct, nowSec - _lastProgressSec, timeout, lastReason, ctx));

            lock (_lock)
            {
                _stallAbortActive = true;
            }
            try
            {
                var csStall = MegaCrit.Sts2.Core.Combat.CombatManager.Instance != null
                    ? MegaCrit.Sts2.Core.Combat.CombatManager.Instance.DebugOnlyGetState()
                    : null;
                BattleTraceRecorder.EndBattle("abandoned", csStall);
            }
            catch { }
            FlushTraces("stall");
            OnRunFinished(ResultStall, "no_progress_" + ((int)timeout).ToString(CultureInfo.InvariantCulture) + "s", _lastAct, _lastFloor);

            if (_pendingQuit) return;

            // Not out of budget yet: hand the process back to the main menu so the next run starts
            // from a clean state. If that never happens within the grace window Tick() quits.
            lock (_lock)
            {
                _stallRecovering = true;
                _stallRecoverDeadlineSec = nowSec + StallRecoverGraceSeconds;
            }
            try
            {
                NGame g = NGame.Instance;
                if (g != null && GodotObject.IsInstanceValid(g))
                {
                    g.ReturnToMainMenu();
                    Log("[AiTeammate][Headless] STALL_ABORT -> NGame.ReturnToMainMenu requested");
                }
            }
            catch (Exception ex)
            {
                Log("[AiTeammate][Headless] STALL_ABORT return-to-menu failed: " + ex.Message);
                RequestQuit("stall_return_failed");
            }
        }

        public static void RequestQuit(string reason)
        {
            if (!IsHeadlessActive) return;
            lock (_lock)
            {
                if (_pendingQuit) return;
                _pendingQuit = true;
                _quitDeadlineSec = NowSec() + QuitGraceSeconds;
            }
            Log(string.Format("[AiTeammate][Headless] quit requested reason={0} completed={1}/{2}",
                reason, _completedRuns, MaxRuns));
            // Do not block the current frame: Tick() performs the quit once the grace window ends,
            // and PerformQuit() arms a hard Environment.Exit(0) fallback.
            PerformQuit();
        }

        private static void PerformQuit()
        {
            if (_quitInvoked) return;
            _quitInvoked = true;
            Log(string.Format("[AiTeammate][Headless] Batch complete ({0}/{1} runs) -> quitting cleanly", _completedRuns, MaxRuns));
            FlushTraces("batch_complete");
            NGame g = null;
            try { g = NGame.Instance; } catch { g = null; }
            bool live = false;
            try { live = g != null && GodotObject.IsInstanceValid(g); } catch { live = false; }
            if (!live)
            {
                // No live NGame => we are not inside a running engine (offline unit suite or a
                // half-torn-down process). Hard-exiting here would only mask the real exit path;
                // the Python supervisor's --max-wall-sec is the backstop for that case.
                Log("[AiTeammate][Headless] quit deferred: no live NGame instance");
                return;
            }
            try
            {
                g.Quit();
            }
            catch (Exception ex)
            {
                Log("[AiTeammate][Headless] NGame.Quit failed: " + ex.Message);
                try { Environment.Exit(0); } catch { }
                return;
            }
            try
            {
                _exitTimer = new System.Threading.Timer(
                    new System.Threading.TimerCallback(delegate(object state) { try { Environment.Exit(0); } catch { } }),
                    null, 3000, System.Threading.Timeout.Infinite);
            }
            catch { }
        }

        public static void FlushTraces(string reason)
        {
            try { BattleTraceRecorder.FlushInProgress(reason); } catch { }
            try { MacroTraceRecorder.FlushPending(); } catch { }
            try { AiTeammate.AlphaDefect.AlphaDefectMacroEngine.FlushOovSummary(); } catch { }
            try { AiTeammate.SpireNetBrainAdapter.FlushStats(); } catch { }
        }

        // ================================================================ misc

        public static string StatusLine()
        {
            return string.Format("headless={0} idx={1} completed={2}/{3} active={4} floor={5} act={6} battles={7}",
                IsHeadlessActive ? 1 : 0, _runIndex, _completedRuns, MaxRuns, _runActive ? 1 : 0, _lastFloor, _lastAct, _battlesThisRun);
        }

        private static string ReadEnv(string key)
        {
            try { return Environment.GetEnvironmentVariable(key); } catch { return null; }
        }

        private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>
        /// Monotonic seconds since the runtime was loaded. Deliberately NOT Godot's Time.GetTicksMsec:
        /// that is a native call which faults uncatchably in the offline unit host, and the batch
        /// bookkeeping only needs a monotonic clock (LocalDuoHost feeds the same source into Tick).
        /// </summary>
        public static double NowSeconds()
        {
            try { return _clock.Elapsed.TotalSeconds; } catch { return 0.0; }
        }

        private static double NowSec()
        {
            return NowSeconds();
        }

        /// <summary>
        /// Set once from AiTeammateMod init (i.e. only ever inside a live engine). GD.Print is a
        /// native call that faults uncatchably when Godot is not bound, so the offline unit host
        /// must never reach it - it falls through to Console instead.
        /// </summary>
        public static bool UseGodotLogging;

        /// <summary>
        /// True only once the mod has initialised inside a live engine. Godot native entry points
        /// (GD.Print, Engine.GetMainLoop, DisplayServer) fault with an uncatchable 0xC0000005 when
        /// the runtime is bound to no engine, so every new code path that reaches into the scene
        /// tree checks this first instead of relying on try/catch.
        /// </summary>
        public static bool EngineLive;

        public static void Log(string msg)
        {
            if (UseGodotLogging)
            {
                try { GD.Print(msg); return; } catch { }
            }
            try { Console.WriteLine(msg); } catch { }
        }

        // ================================================================ Harmony (headless only)

        /// <summary>
        /// Installs the ONLY behavioural patch this directive adds: clamping the duration argument of
        /// the pure pacing helpers Cmd.Wait / Cmd.TryWait / Cmd.CustomScaledWait. The argument is
        /// rewritten in the async stub BEFORE the state machine copies it into its field, so the
        /// original body (cancellation, combat-end gating, the frame yield itself) still runs in
        /// full — we only shorten the timer. Nothing is skipped, so no state mutation is lost.
        /// RunManager.FadeOut/FadeIn are deliberately NOT patched: their bodies mutate
        /// IsChangingRooms and drive the room load, and Godot tweens already honour Engine.TimeScale,
        /// so they are accelerated by the time-scale knob without any risk to game logic.
        /// </summary>
        public static void InstallPatches(HarmonyLib.Harmony harmony)
        {
            if (!IsHeadlessActive || harmony == null) return;
            int installed = 0;
            try
            {
                Type cmd = typeof(MegaCrit.Sts2.Core.Commands.Cmd);
                System.Reflection.MethodInfo waitPrefix = typeof(HeadlessClimbRuntime).GetMethod(
                    "WaitDurationPrefix", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                System.Reflection.MethodInfo scaledPrefix = typeof(HeadlessClimbRuntime).GetMethod(
                    "ScaledWaitDurationPrefix", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

                System.Reflection.MethodInfo[] waits = cmd.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                for (int i = 0; i < waits.Length; i++)
                {
                    System.Reflection.MethodInfo mi = waits[i];
                    if (mi == null) continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 0 || ps[0].ParameterType != typeof(float)) continue;

                    if (mi.Name == "Wait" || mi.Name == "TryWait")
                    {
                        harmony.Patch(mi, new HarmonyLib.HarmonyMethod(waitPrefix), null, null, null);
                        installed++;
                    }
                    else if (mi.Name == "CustomScaledWait" && ps.Length >= 2 && ps[1].ParameterType == typeof(float))
                    {
                        harmony.Patch(mi, new HarmonyLib.HarmonyMethod(scaledPrefix), null, null, null);
                        installed++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[AiTeammate][Headless] wait-clamp patch install failed (fail-open): " + ex.Message);
            }
            Log(string.Format("[AiTeammate][Headless] wait-clamp patches installed={0} threshold={1:F2}s cap={2:F2}s",
                installed, FastWaitThresholdSeconds, FastWaitCapSeconds));

            InstallVisualMutePatches(harmony);
        }

        /// <summary>
        /// Live-probe finding (#5.187 Task 1 E2E): with no rendering device bound, NCombatRoom's card
        /// trail VFX (NCardTrail._Process -> CreatePoint) fails its native realloc every frame and
        /// writes a multi-hundred-megabyte error spam (measured: 531 MB in ~2 minutes), which stalls
        /// the whole batch on log I/O. These nodes are pure visuals, so their per-frame update is
        /// muted in headless mode only. Everything that mutates game state is untouched.
        /// </summary>
        public static void InstallVisualMutePatches(HarmonyLib.Harmony harmony)
        {
            if (!IsHeadlessActive || harmony == null) return;
            MethodInfo skip = typeof(HeadlessClimbRuntime).GetMethod(
                "SkipOriginalPrefix", BindingFlags.Public | BindingFlags.Static);
            string[,] targets = new string[,]
            {
                { "MegaCrit.Sts2.Core.Nodes.Vfx.NCardTrail", "_Process" },
                { "MegaCrit.Sts2.Core.Nodes.Vfx.NCardTrail", "CreatePoint" },
            };
            int muted = 0;
            for (int i = 0; i < targets.GetLength(0); i++)
            {
                try
                {
                    Type t = HarmonyLib.AccessTools.TypeByName(targets[i, 0]);
                    if (t == null) continue;
                    MethodInfo mi = null;
                    MethodInfo[] all = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int m = 0; m < all.Length; m++)
                    {
                        if (all[m].Name == targets[i, 1] && !all[m].IsAbstract) { mi = all[m]; break; }
                    }
                    if (mi == null) continue;
                    harmony.Patch(mi, new HarmonyLib.HarmonyMethod(skip), null, null, null);
                    muted++;
                }
                catch (Exception ex)
                {
                    Log("[AiTeammate][Headless] visual mute failed for " + targets[i, 0] + "." + targets[i, 1] + ": " + ex.Message);
                }
            }
            Log(string.Format("[AiTeammate][Headless] headless visual mute patches applied={0}", muted));
        }

        /// <summary>Harmony prefix: skip a purely visual method entirely.</summary>
        public static bool SkipOriginalPrefix()
        {
            return false;
        }

        /// <summary>Harmony prefix: shorten the leading float duration argument in place.</summary>
        public static void WaitDurationPrefix(ref float __0)
        {
            if (!IsHeadlessActive) return;
            __0 = (float)ClampWaitDuration(__0);
        }

        /// <summary>Harmony prefix for Cmd.CustomScaledWait(fastSeconds, standardSeconds, ...).</summary>
        public static void ScaledWaitDurationPrefix(ref float __0, ref float __1)
        {
            if (!IsHeadlessActive) return;
            __0 = (float)ClampWaitDuration(__0);
            __1 = (float)ClampWaitDuration(__1);
        }
    }
}
