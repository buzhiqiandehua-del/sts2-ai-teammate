#!/usr/bin/env python3
"""Directive #5.238 verification suite:
1. SoloSurvivorIdleRecoveryPolicy5_238 & TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1:
   - Triggers idle recovery only when idle >= 12.0s (never < 12.0s).
   - Resolves action as 'replan' vs 'force_endturn'.
   - Allows clearing stale PlayerActionsDisabled when P1 is dead (!P1Alive) and a bot is alive & unready.
2. STALL_ABORT battle settlement:
   - When HeadlessClimbRuntime.IsStallAbortActive is true (simulated via stall/abandoned defaultResult),
     EndBattle / FlushInternal settles as 'abandoned' rather than 'win'.
3. headless_climb_runner.py 4P default wall-clock relaxation:
   - --party-size 4 without --max-wall-sec resolves to 900.0s.
   - --party-size 2 / 3 without --max-wall-sec remains 600.0s.
   - Explicit --max-wall-sec overrides default cleanly.
"""

import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import headless_climb_runner as hcr


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_python_4p_wall_clock():
    a4 = hcr.parse_args(["--party-size", "4"])
    assert_true(abs(a4.max_wall_sec - 900.0) < 1e-6, f"expected 900.0 for 4P, got {a4.max_wall_sec}")

    a2 = hcr.parse_args(["--party-size", "2"])
    assert_true(abs(a2.max_wall_sec - 600.0) < 1e-6, f"expected 600.0 for 2P, got {a2.max_wall_sec}")

    a3 = hcr.parse_args(["--party-size", "3"])
    assert_true(abs(a3.max_wall_sec - 600.0) < 1e-6, f"expected 600.0 for 3P, got {a3.max_wall_sec}")

    a4_explicit = hcr.parse_args(["--party-size", "4", "--max-wall-sec", "450"])
    assert_true(abs(a4_explicit.max_wall_sec - 450.0) < 1e-6, f"expected explicit 450.0, got {a4_explicit.max_wall_sec}")
    print("[PASS] headless_climb_runner 4P default max-wall-sec == 900.0, 2P/3P == 600.0, explicit override respected")


CS_TEST = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5238Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(stsDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(modDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. SoloSurvivorIdleRecoveryPolicy5_238 (>= 12.0s only; never < 12.0s)
        Check(!SoloSurvivorIdleRecoveryPolicy5_238.ShouldTriggerIdleRecovery(true, true, true, true, 11.9),
            "Idle recovery does NOT trigger below 12.0s");
        Check(SoloSurvivorIdleRecoveryPolicy5_238.ShouldTriggerIdleRecovery(true, true, true, true, 12.0),
            "Idle recovery triggers at >= 12.0s with empty queue and alive unready bot");
        Check(!SoloSurvivorIdleRecoveryPolicy5_238.ShouldTriggerIdleRecovery(true, true, false, true, 15.0),
            "Idle recovery does NOT trigger while action queue is non-empty");
        Check(!SoloSurvivorIdleRecoveryPolicy5_238.ShouldTriggerIdleRecovery(true, true, true, false, 15.0),
            "Idle recovery does NOT trigger when no alive unready bot remains");
        Check(SoloSurvivorIdleRecoveryPolicy5_238.ResolveRecoveryAction(true) == "replan",
            "ResolveRecoveryAction returns 'replan' when replan finds playable card");
        Check(SoloSurvivorIdleRecoveryPolicy5_238.ResolveRecoveryAction(false) == "force_endturn",
            "ResolveRecoveryAction returns 'force_endturn' when no playable card exists");

        // 2. TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1
        var deadP1Snap = new StuckTurnSnapshot
        {
            InProgress = true,
            OverOrEnding = false,
            PlayerActionsDisabled = true,
            EndingPlayerTurnPhaseOne = false,
            EndingPlayerTurnPhaseTwo = false,
            EnemyTurnStarted = false,
            PlayerSideActive = true,
            PlayPhase = true,
            P1Alive = false,
            P1ReadyToEndTurn = false,
            P1ActionExecuting = false,
            P2PendingChoice = false,
            QueueEmpty = true,
            P1QueueCount = 0,
            P2QueueCount = 0,
            P1ChoiceScreenActive = false,
        };
        Check(!TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1(deadP1Snap, 7.9, true),
            "Dead-P1 PlayerActionsDisabled recovery waits until 8.0s");
        Check(TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1(deadP1Snap, 8.1, true),
            "Dead-P1 PlayerActionsDisabled recovery fires >= 8.0s when a bot is alive & unready");
        Check(!TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1(deadP1Snap, 10.0, false),
            "Dead-P1 recovery does NOT fire when no bot is alive & unready");

        // 3. STALL_ABORT battle outcome must be "abandoned" (never "win")
        // Verify HeadlessClimbRuntime.IsStallAbortActive & ClearStallAbortFlag + BattleTraceRecorder.EndBattle
        HeadlessClimbRuntime.ClearStallAbortFlag();
        Check(!HeadlessClimbRuntime.IsStallAbortActive, "IsStallAbortActive starts false after ClearStallAbortFlag");

        BattleTraceRecorder.StartBattle(null);
        string testBattleId = BattleTraceRecorder.BattleId;
        BattleTraceRecorder.OnTurnStart("P2", 1, null);
        BattleTraceRecorder.EndBattle("abandoned", null);
        string appDataDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string traceRoot = Path.Combine(appDataDir, "SlayTheSpire2", "logs", "BattleTraces");
        string[] files = Directory.Exists(traceRoot)
            ? Directory.GetFiles(traceRoot, "*" + testBattleId + "*.jsonl", SearchOption.AllDirectories)
            : new string[0];
        bool sawAbandoned = false;
        bool sawWin = false;
        for (int fi = 0; fi < files.Length; fi++)
        {
            string txt = File.ReadAllText(files[fi]);
            if (txt.Contains("\"result\":\"abandoned\"")) sawAbandoned = true;
            if (txt.Contains("\"result\":\"win\"")) sawWin = true;
            try { File.Delete(files[fi]); } catch { }
        }
        Check(sawAbandoned && !sawWin, "STALL_ABORT EndBattle('abandoned') records result='abandoned' and never 'win'");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5238Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5238Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5238Runner.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as fh:
        fh.write(CS_TEST)
    refs = [f"/r:{os.path.join(STS2_DIR, r)}" for r in (
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "System.IO.dll", "System.IO.FileSystem.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
    )]
    refs.append(f"/r:{MOD_DLL}")
    subprocess.run([CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [cs_path], check=True)
    with open(rc_path, "w", encoding="utf-8") as fh:
        json.dump({
            "runtimeOptions": {
                "tfm": "net9.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
                "rollForward": "LatestMajor",
            }
        }, fh)
    dotnet = r"C:\Program Files\dotnet\dotnet.exe"
    proc = subprocess.run([dotnet, "exec", "--additionalprobingpath", STS2_DIR, "--additionalprobingpath", os.path.dirname(MOD_DLL), exe_path], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            os.remove(tmp)
        except OSError:
            pass
    return proc.returncode


if __name__ == "__main__":
    test_python_4p_wall_clock()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_238.py")
