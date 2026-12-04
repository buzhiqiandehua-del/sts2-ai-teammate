using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AiTeammate;

// ============================================================================
// Directive #5.187 acceptance suite — headless AutoClimb batch runtime.
//
//   T1  headless detection (env wins over DisplayServer, cached resolution)
//   T2  Engine.TimeScale resolution + clamping ([1,20] headless, legacy rendered band)
//   T3  pure-visual wait clamping math
//   T4  stall watchdog trigger math
//   T5  run-budget exit condition
//   T6  headless_runs.jsonl record shape / JSON validity / escaping
//   T7  run lifecycle -> exactly one JSONL line per run
//   T8  --max-floors smoke cap
//   T9  stall abort records a stall run and stays idempotent
//   T10 zero intrusion when headless is NOT active (#5.184 / #5.185 preserved)
// ============================================================================
public static class Test5187Unit
{
    static int Passed = 0;
    static int Failed = 0;

    static string _summaryPath;
    static string _prevHeadless;
    static string _prevTimeScale;
    static string _prevMaxRuns;
    static string _prevMaxFloors;
    static string _prevStall;
    static string _prevSummary;
    static string _prevFast;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\dev\AiTeammate\scratch\bin",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };

        _prevHeadless = Environment.GetEnvironmentVariable("AITEAMMATE_HEADLESS");
        _prevTimeScale = Environment.GetEnvironmentVariable("AITEAMMATE_TIMESCALE");
        _prevMaxRuns = Environment.GetEnvironmentVariable("AITEAMMATE_MAX_RUNS");
        _prevMaxFloors = Environment.GetEnvironmentVariable("AITEAMMATE_MAX_FLOORS");
        _prevStall = Environment.GetEnvironmentVariable("AITEAMMATE_STALL_TIMEOUT_SEC");
        _prevSummary = Environment.GetEnvironmentVariable("AITEAMMATE_SUMMARY_PATH");
        _prevFast = Environment.GetEnvironmentVariable("AITEAMMATE_FAST_CLIMB");
        _summaryPath = Path.Combine(Path.GetTempPath(), "aiteammate_5_187_tests.jsonl");

        try
        {
            RunAll();
        }
        finally
        {
            RestoreEnv();
        }

        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- harness

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertEq(double a, double b, string name)
    {
        Assert(Math.Abs(a - b) < 1e-9, string.Format("{0} (got={1:F4} want={2:F4})", name, a, b));
    }

    static void AssertEq(string a, string b, string name)
    {
        Assert(string.Equals(a, b, StringComparison.Ordinal), string.Format("{0} (got='{1}' want='{2}')", name, a, b));
    }

    static void AssertEq(int a, int b, string name)
    {
        Assert(a == b, string.Format("{0} (got={1} want={2})", name, a, b));
    }

    static void RestoreEnv()
    {
        SetEnv("AITEAMMATE_HEADLESS", _prevHeadless);
        SetEnv("AITEAMMATE_TIMESCALE", _prevTimeScale);
        SetEnv("AITEAMMATE_MAX_RUNS", _prevMaxRuns);
        SetEnv("AITEAMMATE_MAX_FLOORS", _prevMaxFloors);
        SetEnv("AITEAMMATE_STALL_TIMEOUT_SEC", _prevStall);
        SetEnv("AITEAMMATE_SUMMARY_PATH", _prevSummary);
        SetEnv("AITEAMMATE_FAST_CLIMB", _prevFast);
        HeadlessClimbRuntime.ResetForTests();
    }

    static void SetEnv(string key, string val)
    {
        Environment.SetEnvironmentVariable(key, val);
    }

    /// <summary>Clears every knob this directive reads, then clears the runtime's cached state.</summary>
    static void ResetAll()
    {
        SetEnv("AITEAMMATE_HEADLESS", null);
        SetEnv("AITEAMMATE_TIMESCALE", null);
        SetEnv("AITEAMMATE_MAX_RUNS", null);
        SetEnv("AITEAMMATE_MAX_FLOORS", null);
        SetEnv("AITEAMMATE_STALL_TIMEOUT_SEC", null);
        SetEnv("AITEAMMATE_FAST_CLIMB", null);
        SetEnv("AITEAMMATE_SUMMARY_PATH", _summaryPath);
        DeleteSummary();
        HeadlessClimbRuntime.ResetForTests();
    }

    static void DeleteSummary()
    {
        try { if (File.Exists(_summaryPath)) File.Delete(_summaryPath); } catch { }
    }

    static List<string> ReadSummaryLines()
    {
        List<string> lines = new List<string>();
        try
        {
            if (!File.Exists(_summaryPath)) return lines;
            byte[] raw = File.ReadAllBytes(_summaryPath);
            string text = System.Text.Encoding.UTF8.GetString(raw).TrimStart('\uFEFF');
            foreach (string ln in text.Split('\n'))
            {
                string t = ln.Trim();
                if (t.Length > 0) lines.Add(t);
            }
        }
        catch { }
        return lines;
    }

    static JsonElement ParseJson(string line, out bool ok)
    {
        ok = false;
        try
        {
            using (JsonDocument doc = JsonDocument.Parse(line))
            {
                JsonElement root = doc.RootElement.Clone();
                ok = root.ValueKind == JsonValueKind.Object;
                return root;
            }
        }
        catch { }
        return default(JsonElement);
    }

    // ---------------------------------------------------------------- tests

    static void RunAll()
    {
        T1_HeadlessDetection();
        T2_TimeScale();
        T3_WaitClamp();
        T4_StallMath();
        T5_RunBudget();
        T6_JsonRecord();
        T7_RunLifecycle();
        T8_FloorCap();
        T9_StallAbort();
        T10_ZeroIntrusion();
    }

    static void T1_HeadlessDetection()
    {
        Console.WriteLine("--- T1 headless detection");
        ResetAll();
        Assert(!HeadlessClimbRuntime.IsHeadlessActive,
            "T1.1 offline/rendered process with no env var reports IsHeadlessActive == false");

        SetEnv("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        Assert(HeadlessClimbRuntime.IsHeadlessActive, "T1.2 AITEAMMATE_HEADLESS=1 activates headless mode");

        SetEnv("AITEAMMATE_HEADLESS", "true");
        HeadlessClimbRuntime.ResetForTests();
        Assert(HeadlessClimbRuntime.IsHeadlessActive, "T1.3 AITEAMMATE_HEADLESS=true activates headless mode");

        // Explicit "0" must win even if the engine were to report a headless display server.
        SetEnv("AITEAMMATE_HEADLESS", "0");
        HeadlessClimbRuntime.ResetForTests();
        Assert(!HeadlessClimbRuntime.IsHeadlessActive, "T1.4 AITEAMMATE_HEADLESS=0 forces headless OFF");

        SetEnv("AITEAMMATE_HEADLESS", "garbage");
        HeadlessClimbRuntime.ResetForTests();
        Assert(!HeadlessClimbRuntime.IsHeadlessActive, "T1.5 unrecognised env value falls through to DisplayServer (false offline)");

        SetEnv("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        bool first = HeadlessClimbRuntime.IsHeadlessActive;
        SetEnv("AITEAMMATE_HEADLESS", "0");
        bool cached = HeadlessClimbRuntime.IsHeadlessActive;   // must still be the cached value
        HeadlessClimbRuntime.ResetForTests();
        bool afterReset = HeadlessClimbRuntime.IsHeadlessActive;
        Assert(first && cached && !afterReset,
            "T1.6 headless resolution is cached until ResetForTests (no per-frame DisplayServer probe)");
    }

    static void T2_TimeScale()
    {
        Console.WriteLine("--- T2 timescale");
        ResetAll();
        AssertEq(HeadlessClimbRuntime.ClampTimeScale(0.5), 1.0, "T2.1 ClampTimeScale(0.5) -> 1.0");
        AssertEq(HeadlessClimbRuntime.ClampTimeScale(25.0), 20.0, "T2.2 ClampTimeScale(25) -> 20.0");
        AssertEq(HeadlessClimbRuntime.ClampTimeScale(7.5), 7.5, "T2.3 ClampTimeScale(7.5) -> 7.5");
        AssertEq(HeadlessClimbRuntime.ClampTimeScale(double.NaN), 1.0, "T2.4 ClampTimeScale(NaN) -> 1.0 (fail-safe)");

        AssertEq(HeadlessClimbRuntime.ParseTimeScale(null, 8.0), 8.0, "T2.5 absent env -> headless default 8.0");
        AssertEq(HeadlessClimbRuntime.ParseTimeScale("12", 8.0), 12.0, "T2.6 AITEAMMATE_TIMESCALE=12 honoured");
        AssertEq(HeadlessClimbRuntime.ParseTimeScale("50", 8.0), 20.0, "T2.7 AITEAMMATE_TIMESCALE=50 clamps to 20");
        AssertEq(HeadlessClimbRuntime.ParseTimeScale("0.2", 8.0), 1.0, "T2.8 AITEAMMATE_TIMESCALE=0.2 clamps to 1");
        AssertEq(HeadlessClimbRuntime.ParseTimeScale("abc", 8.0), 8.0, "T2.9 garbage env falls back to default");

        SetEnv("AITEAMMATE_HEADLESS", "1");
        SetEnv("AITEAMMATE_TIMESCALE", null);
        HeadlessClimbRuntime.ResetForTests();
        AssertEq(HeadlessClimbRuntime.ResolveHeadlessTimeScale(), 8.0, "T2.10 headless default timescale is 8.0");

        SetEnv("AITEAMMATE_TIMESCALE", "16");
        AssertEq(HeadlessClimbRuntime.ResolveHeadlessTimeScale(), 16.0, "T2.11 headless timescale reads env at runtime");

        SetEnv("AITEAMMATE_TIMESCALE", "999");
        AssertEq(HeadlessClimbRuntime.ResolveHeadlessTimeScale(), 20.0, "T2.12 headless timescale hard ceiling is 20.0");

        // Rendered path must keep the historical band so #5.117/#5.106 stay green.
        ResetAll();
        SetEnv("AITEAMMATE_FAST_CLIMB", "1");
        HeadlessClimbRuntime.ResetForTests();
        AssertEq(LocalDuoHost.ResolveTargetTimeScale(), 3.0, "T2.13 rendered FAST_CLIMB still resolves to 3.0");

        SetEnv("AITEAMMATE_TIMESCALE", "9");
        HeadlessClimbRuntime.ResetForTests();
        AssertEq(LocalDuoHost.ResolveTargetTimeScale(), 5.0, "T2.14 rendered timescale still clamps at 5.0");
    }

    static void T3_WaitClamp()
    {
        Console.WriteLine("--- T3 wait clamp");
        Assert(!HeadlessClimbRuntime.ShouldClampWait(0.05), "T3.1 0.05s wait is left untouched (== threshold)");
        Assert(!HeadlessClimbRuntime.ShouldClampWait(0.02), "T3.2 0.02s wait is left untouched");
        Assert(HeadlessClimbRuntime.ShouldClampWait(0.06), "T3.3 0.06s wait is clamped");
        Assert(HeadlessClimbRuntime.ShouldClampWait(3.0), "T3.4 3.0s pacing wait is clamped");
        AssertEq(HeadlessClimbRuntime.ClampWaitDuration(3.0), 0.01, "T3.5 clamp target is 0.01s");
        AssertEq(HeadlessClimbRuntime.ClampWaitDuration(0.02), 0.02, "T3.6 short waits pass through unchanged");
        AssertEq(HeadlessClimbRuntime.ClampWaitDuration(-1.0), 0.0, "T3.7 negative duration -> 0");
        AssertEq(HeadlessClimbRuntime.ClampWaitDuration(double.NaN), 0.0, "T3.8 NaN duration -> 0");
    }

    static void T4_StallMath()
    {
        Console.WriteLine("--- T4 stall math");
        Assert(!HeadlessClimbRuntime.ShouldTriggerStall(0.0, 89.9, 90.0), "T4.1 89.9s idle with 90s timeout does not trigger");
        Assert(HeadlessClimbRuntime.ShouldTriggerStall(0.0, 90.0, 90.0), "T4.2 exactly 90.0s idle triggers the watchdog");
        Assert(HeadlessClimbRuntime.ShouldTriggerStall(0.0, 240.0, 90.0), "T4.3 240s idle triggers the watchdog");
        Assert(!HeadlessClimbRuntime.ShouldTriggerStall(100.0, 50.0, 90.0), "T4.4 backwards clock never triggers");
        Assert(!HeadlessClimbRuntime.ShouldTriggerStall(0.0, 1000.0, 0.0), "T4.5 timeout <= 0 disables the watchdog");
    }

    static void T5_RunBudget()
    {
        Console.WriteLine("--- T5 run budget");
        Assert(!HeadlessClimbRuntime.ShouldQuitAfterRun(10, 0), "T5.1 AITEAMMATE_MAX_RUNS=0 means unlimited");
        Assert(!HeadlessClimbRuntime.ShouldQuitAfterRun(0, 5), "T5.2 0 of 5 runs -> keep climbing");
        Assert(!HeadlessClimbRuntime.ShouldQuitAfterRun(4, 5), "T5.3 4 of 5 runs -> keep climbing");
        Assert(HeadlessClimbRuntime.ShouldQuitAfterRun(5, 5), "T5.4 5 of 5 runs -> quit");
        Assert(HeadlessClimbRuntime.ShouldQuitAfterRun(6, 5), "T5.5 overshoot still quits (idempotent)");

        ResetAll();
        SetEnv("AITEAMMATE_MAX_RUNS", "7");
        AssertEq(HeadlessClimbRuntime.MaxRuns, 7, "T5.6 AITEAMMATE_MAX_RUNS parsed");
        ResetAll();
        SetEnv("AITEAMMATE_MAX_RUNS", "-3");
        AssertEq(HeadlessClimbRuntime.MaxRuns, 0, "T5.7 negative MAX_RUNS clamps to 0 (unlimited)");
        ResetAll();
        SetEnv("AITEAMMATE_MAX_FLOORS", "5");
        AssertEq(HeadlessClimbRuntime.MaxFloors, 5, "T5.8 AITEAMMATE_MAX_FLOORS parsed");
        ResetAll();
        SetEnv("AITEAMMATE_STALL_TIMEOUT_SEC", "45");
        AssertEq(HeadlessClimbRuntime.StallTimeoutSec, 45.0, "T5.9 AITEAMMATE_STALL_TIMEOUT_SEC parsed");
        ResetAll();
        AssertEq(HeadlessClimbRuntime.StallTimeoutSec, 90.0, "T5.10 stall timeout defaults to 90s");
    }

    static void T6_JsonRecord()
    {
        Console.WriteLine("--- T6 run record JSON");
        string line = HeadlessClimbRuntime.BuildRunRecordJson(
            "2026-11-21T16:00:00.000Z", 3, "IRONCLAD", "SILENT", "win", 1, 12, 8, 14.25, 42.5, "victory");
        bool ok;
        JsonElement root = ParseJson(line, out ok);
        Assert(ok, "T6.1 run record is valid JSON");
        if (!ok) return;

        AssertEq(root.GetProperty("run_idx").GetInt32(), 3, "T6.2 run_idx is an int");
        AssertEq(root.GetProperty("p1_char").GetString(), "IRONCLAD", "T6.3 p1_char present");
        AssertEq(root.GetProperty("p2_char").GetString(), "SILENT", "T6.4 p2_char present");
        AssertEq(root.GetProperty("result").GetString(), "win", "T6.5 result present");
        AssertEq(root.GetProperty("act").GetInt32(), 1, "T6.6 act is an int");
        AssertEq(root.GetProperty("floor").GetInt32(), 12, "T6.7 floor is an int");
        AssertEq(root.GetProperty("battles").GetInt32(), 8, "T6.8 battles is an int");
        AssertEq(root.GetProperty("reason").GetString(), "victory", "T6.9 reason present");
        Assert(root.GetProperty("avg_hp_loss").GetDouble() >= 14.1 && root.GetProperty("avg_hp_loss").GetDouble() <= 14.4,
            "T6.10 avg_hp_loss is numeric, rounded to one decimal");
        Assert(root.GetProperty("duration_sec").GetDouble() > 42.4 && root.GetProperty("duration_sec").GetDouble() < 42.6,
            "T6.11 duration_sec is numeric");
        Assert(root.GetProperty("ts").GetString().StartsWith("2026-11-21T"), "T6.12 ts echoed verbatim (ISO8601 UTC)");

        string weird = HeadlessClimbRuntime.BuildRunRecordJson(null, 1, "A\"B\\C", "P\nQ", "stall", 0, 0, 0, 0.0, 0.0, "quote\"in\nreason");
        bool ok2;
        JsonElement root2 = ParseJson(weird, out ok2);
        Assert(ok2, "T6.13 quotes / backslashes / newlines are escaped into valid JSON");
        if (ok2)
        {
            AssertEq(root2.GetProperty("p1_char").GetString(), "A\"B\\C", "T6.14 p1_char survives escaping");
            AssertEq(root2.GetProperty("reason").GetString(), "quote\"in\nreason", "T6.15 reason survives escaping");
        }

        string clamped = HeadlessClimbRuntime.BuildRunRecordJson(null, 0, null, null, null, -4, -9, -2, -5.0, -1.0, null);
        bool ok3;
        JsonElement root3 = ParseJson(clamped, out ok3);
        Assert(ok3, "T6.16 null/negative inputs still produce valid JSON");
        if (ok3)
        {
            AssertEq(root3.GetProperty("battles").GetInt32(), 0, "T6.17 negative battles clamp to 0");
            Assert(root3.GetProperty("avg_hp_loss").GetDouble() >= 0.0, "T6.18 negative hp loss clamps to 0");
            AssertEq(root3.GetProperty("p1_char").GetString(), "?", "T6.19 missing char id becomes '?'");
        }

        AssertEq(HeadlessClimbRuntime.EscapeJson("a\tb"), "a\\tb", "T6.20 EscapeJson tab");
        AssertEq(HeadlessClimbRuntime.EscapeJson(null), "", "T6.21 EscapeJson null -> empty");
    }

    static void T7_RunLifecycle()
    {
        Console.WriteLine("--- T7 run lifecycle");
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", "1");
        SetEnv("AITEAMMATE_MAX_RUNS", "1");
        HeadlessClimbRuntime.ResetForTests();

        HeadlessClimbRuntime.OnRunEntered("IRONCLAD", "SILENT");
        Assert(HeadlessClimbRuntime.IsRunActive, "T7.1 run is active after OnRunEntered");
        AssertEq(HeadlessClimbRuntime.CompletedRuns, 0, "T7.2 no run counted yet");

        HeadlessClimbRuntime.OnCombatStarted(80);
        HeadlessClimbRuntime.OnCombatEnded(60);
        HeadlessClimbRuntime.OnFloorProgress(0, 4);
        AssertEq(ReadSummaryLines().Count, 0, "T7.3 no record before the run ends");

        HeadlessClimbRuntime.OnRunFinished("win", "victory", 0, 12);
        List<string> lines = ReadSummaryLines();
        AssertEq(lines.Count, 1, "T7.4 exactly one JSONL line per run");
        AssertEq(HeadlessClimbRuntime.CompletedRuns, 1, "T7.5 completed run counted");
        Assert(!HeadlessClimbRuntime.IsRunActive, "T7.6 run is no longer active");

        bool ok;
        JsonElement rec = ParseJson(lines[0], out ok);
        Assert(ok, "T7.7 emitted line parses as JSON");
        if (ok)
        {
            AssertEq(rec.GetProperty("run_idx").GetInt32(), 1, "T7.8 run_idx starts at 1");
            AssertEq(rec.GetProperty("result").GetString(), "win", "T7.9 result recorded");
            AssertEq(rec.GetProperty("battles").GetInt32(), 1, "T7.10 battle counted");
            AssertEq(rec.GetProperty("floor").GetInt32(), 12, "T7.11 floor recorded");
            double avg = rec.GetProperty("avg_hp_loss").GetDouble();
            Assert(avg > 19.9 && avg < 20.1, string.Format("T7.12 avg_hp_loss=20.0 measured from team HP (got {0:F1})", avg));
            AssertEq(rec.GetProperty("p1_char").GetString(), "IRONCLAD", "T7.13 p1 char recorded");
            AssertEq(rec.GetProperty("p2_char").GetString(), "SILENT", "T7.14 p2 char recorded");
        }
        Assert(HeadlessClimbRuntime.PendingQuit, "T7.15 MAX_RUNS=1 -> batch requests a clean quit");

        // Second call must not double-count.
        HeadlessClimbRuntime.OnRunFinished("lose", "defeat", 0, 12);
        AssertEq(ReadSummaryLines().Count, 1, "T7.16 repeated OnRunFinished is idempotent");
        AssertEq(HeadlessClimbRuntime.CompletedRuns, 1, "T7.17 repeated OnRunFinished does not double-count");

        string raw = File.Exists(_summaryPath) ? File.ReadAllText(_summaryPath) : "";
        Assert(raw.Length == 0 || (int)raw[0] != 0xFEFF, "T7.18 summary file is written without a UTF-8 BOM");
    }

    static void T8_FloorCap()
    {
        Console.WriteLine("--- T8 floor cap");
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", "1");
        SetEnv("AITEAMMATE_MAX_RUNS", "5");
        SetEnv("AITEAMMATE_MAX_FLOORS", "3");
        HeadlessClimbRuntime.ResetForTests();

        HeadlessClimbRuntime.OnRunEntered("DEFECT", "REGENT");
        HeadlessClimbRuntime.OnFloorProgress(0, 2);
        AssertEq(ReadSummaryLines().Count, 0, "T8.1 below the cap -> no record");
        Assert(HeadlessClimbRuntime.IsRunActive, "T8.2 run still active below the cap");

        HeadlessClimbRuntime.OnFloorProgress(0, 3);
        List<string> lines = ReadSummaryLines();
        AssertEq(lines.Count, 1, "T8.3 reaching the cap ends the run");
        bool ok;
        JsonElement rec = ParseJson(lines[0], out ok);
        Assert(ok && rec.GetProperty("result").GetString() == "floorcap",
            "T8.4 cap ending is recorded as result=floorcap (distinct from a real stall)");
        Assert(HeadlessClimbRuntime.PendingQuit, "T8.5 a floor cap always ends the process (smoke-test path)");
    }

    static void T9_StallAbort()
    {
        Console.WriteLine("--- T9 stall abort");
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", "1");
        SetEnv("AITEAMMATE_MAX_RUNS", "5");
        SetEnv("AITEAMMATE_STALL_TIMEOUT_SEC", "90");
        HeadlessClimbRuntime.ResetForTests();

        HeadlessClimbRuntime.OnRunEntered("FOOL", "NECROBINDER");
        HeadlessClimbRuntime.OnFloorProgress(1, 9);
        AssertEq(ReadSummaryLines().Count, 0, "T9.1 no record while progressing");

        // NowSec() is 0 offline (no Godot clock), so Tick(180) is 180s of silence.
        HeadlessClimbRuntime.Tick(60.0);
        AssertEq(ReadSummaryLines().Count, 0, "T9.2 60s of silence under a 90s timeout does not abort");

        HeadlessClimbRuntime.Tick(180.0);
        List<string> lines = ReadSummaryLines();
        AssertEq(lines.Count, 1, "T9.3 180s of silence aborts the run");
        bool ok;
        JsonElement rec = ParseJson(lines[0], out ok);
        Assert(ok, "T9.4 stall record is valid JSON");
        if (ok)
        {
            AssertEq(rec.GetProperty("result").GetString(), "stall", "T9.5 result=stall");
            AssertEq(rec.GetProperty("floor").GetInt32(), 9, "T9.6 stall records the last floor reached");
            Assert(rec.GetProperty("reason").GetString().StartsWith("no_progress_"),
                "T9.7 stall reason names the timeout");
        }
        AssertEq(HeadlessClimbRuntime.CompletedRuns, 1, "T9.8 a stall counts as a completed run");
        Assert(!HeadlessClimbRuntime.IsRunActive, "T9.9 run is closed after the stall");

        HeadlessClimbRuntime.Tick(400.0);
        AssertEq(ReadSummaryLines().Count, 1, "T9.10 later ticks never emit a duplicate stall record");

        // Progress must reset the watchdog.
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        HeadlessClimbRuntime.OnRunEntered("FOOL", "FOOL");
        HeadlessClimbRuntime.NotifyProgress("card:STRIKE");
        HeadlessClimbRuntime.Tick(89.0);
        AssertEq(ReadSummaryLines().Count, 0, "T9.11 progress heartbeat keeps a healthy run alive");
    }

    static void T10_ZeroIntrusion()
    {
        Console.WriteLine("--- T10 zero intrusion when not headless");
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", null);
        HeadlessClimbRuntime.ResetForTests();

        Assert(!HeadlessClimbRuntime.IsHeadlessActive, "T10.1 rendered session is not headless");
        Assert(!ObserverMode.IsObserverOnlyActive(), "T10.2 ObserverMode default state untouched (#5.184)");

        HeadlessClimbRuntime.OnRunEntered("IRONCLAD", "SILENT");
        HeadlessClimbRuntime.OnCombatStarted(80);
        HeadlessClimbRuntime.OnCombatEnded(70);
        HeadlessClimbRuntime.OnFloorProgress(0, 10);
        HeadlessClimbRuntime.OnRunFinished("win", "victory", 0, 50);
        HeadlessClimbRuntime.Tick(100000.0);

        AssertEq(HeadlessClimbRuntime.CompletedRuns, 0, "T10.3 no run accounting happens outside headless mode");
        Assert(!HeadlessClimbRuntime.IsRunActive, "T10.4 OnRunEntered is a no-op outside headless mode");
        Assert(!HeadlessClimbRuntime.PendingQuit, "T10.5 nothing can request a quit outside headless mode");
        AssertEq(ReadSummaryLines().Count, 0, "T10.6 headless_runs.jsonl is never touched outside headless mode");

        bool threw = false;
        try { HeadlessClimbRuntime.InstallPatches(null); }
        catch { threw = true; }
        Assert(!threw, "T10.7 InstallPatches(null) is fail-safe when not headless");

        SetEnv("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        threw = false;
        try { HeadlessClimbRuntime.InstallPatches(null); }
        catch { threw = true; }
        Assert(!threw, "T10.8 InstallPatches(null) is fail-safe even in headless mode");

        // The wait-clamp prefix must be inert while headless is off.
        ResetAll();
        SetEnv("AITEAMMATE_HEADLESS", null);
        HeadlessClimbRuntime.ResetForTests();
        float len = 3.0f;
        HeadlessClimbRuntime.WaitDurationPrefix(ref len);
        AssertEq(len, 3.0, "T10.9 wait prefix leaves durations untouched outside headless mode");
        float fast = 1.0f;
        float standard = 2.0f;
        HeadlessClimbRuntime.ScaledWaitDurationPrefix(ref fast, ref standard);
        AssertEq(fast, 1.0, "T10.10 scaled-wait prefix inert outside headless mode (fast)");
        AssertEq(standard, 2.0, "T10.11 scaled-wait prefix inert outside headless mode (standard)");

        SetEnv("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        float len2 = 3.0f;
        HeadlessClimbRuntime.WaitDurationPrefix(ref len2);
        AssertEq(len2, 0.01, "T10.12 wait prefix clamps to 0.01s once headless is active");
    }
}
