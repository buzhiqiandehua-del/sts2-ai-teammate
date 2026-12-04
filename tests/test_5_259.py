#!/usr/bin/env python3
"""Directive #5.259 verification suite:
1. HeadlessClimbRuntime.ClassifyRunOutcome records "win" when isVictory is true (never "stall" or "lose").
2. BattleTraceRecorder.ResolveBattleEndResult flushes "win" when final boss dies to end-of-turn
   DOOM_POWER / victory transition (even if defaultResult="abandoned" or !inCombat).
3. LocalDuoHost.cs handles NGameOverScreen(victory=true), NAncientEventLayout (TheArchitect dialogue),
   and NCreditsScreen cleanly.
"""

from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


CS_HARNESS = r"""
using System;
using System.Reflection;
using AiTeammate;

public static class Test5259Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = System.IO.Path.Combine(searchDirs[i], dllName);
                if (System.IO.File.Exists(p)) return System.Reflection.Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // 1. Victory state classification records "win" (never "stall" or "lose")
        string v1 = HeadlessClimbRuntime.ClassifyRunOutcome(true, false);
        string v2 = HeadlessClimbRuntime.ClassifyRunOutcome(true, true);
        string s1 = HeadlessClimbRuntime.ClassifyRunOutcome(false, true);
        string l1 = HeadlessClimbRuntime.ClassifyRunOutcome(false, false);
        Check(v1 == HeadlessClimbRuntime.ResultWin && v2 == HeadlessClimbRuntime.ResultWin,
            "ClassifyRunOutcome returns 'win' when isVictory=true even if isStallAbort=true");
        Check(s1 == HeadlessClimbRuntime.ResultStall && l1 == HeadlessClimbRuntime.ResultLose,
            "ClassifyRunOutcome preserves 'stall' (" + s1 + ") and 'lose' (" + l1 + ")");

        // 2. BattleTraceRecorder.ResolveBattleEndResult flushes "win" on end-of-turn DOOM_POWER / victory
        string bDoomKill = BattleTraceRecorder.ResolveBattleEndResult("abandoned", false, true, false, false);
        string bRunWon = BattleTraceRecorder.ResolveBattleEndResult("abandoned", false, false, false, true);
        string bAllDead = BattleTraceRecorder.ResolveBattleEndResult("win", true, true, false, true);
        string bTrueStall = BattleTraceRecorder.ResolveBattleEndResult("abandoned", false, false, false, false);
        Check(bDoomKill == "win",
            "ResolveBattleEndResult flushes 'win' when final boss dies (allEnemiesDead=true) even if defaultResult='abandoned'");
        Check(bRunWon == "win",
            "ResolveBattleEndResult flushes 'win' when runWon=true");
        Check(bAllDead == "lose",
            "ResolveBattleEndResult returns 'lose' when allPlayersDead=true");
        Check(bTrueStall == "abandoned",
            "ResolveBattleEndResult returns 'abandoned' on genuine mid-fight stall");

        // 3. Verify LocalDuoHost has HandlePostAct3VictoryAndCredits & ReadRunHistoryWin
        var mPost = typeof(LocalDuoHost).GetMethod("HandlePostAct3VictoryAndCredits", BindingFlags.NonPublic | BindingFlags.Static);
        var mWin = typeof(LocalDuoHost).GetMethod("ReadRunHistoryWin", BindingFlags.NonPublic | BindingFlags.Static);
        var mGo = typeof(LocalDuoHost).GetMethod("HandleGameOverScreen", BindingFlags.NonPublic | BindingFlags.Static);
        Check(mPost != null && mWin != null && mGo != null,
            "LocalDuoHost exposes HandlePostAct3VictoryAndCredits, ReadRunHistoryWin, and HandleGameOverScreen");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    ldh = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")
    hcr = (REPO / "src" / "HeadlessClimbRuntime.cs").read_text(encoding="utf-8", errors="replace")
    btr = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8", errors="replace")

    check("NAncientEventLayout" in ldh and "OnDialogueHitboxClicked" in ldh,
          "LocalDuoHost.cs advances NAncientEventLayout dialogue (TheArchitect)")
    check("NCreditsScreen" in ldh and "CloseScreenDebug" in ldh,
          "LocalDuoHost.cs dismisses NCreditsScreen")
    check("IsRunVictoryDetected" in hcr and "STALL_GUARD_VICTORY" in hcr,
          "HeadlessClimbRuntime.cs guards HandleStall against recording stall on Victory")
    check("ResolveBattleEndResult" in btr and "rm.WinTime > 0" in btr,
          "BattleTraceRecorder.cs resolves Victory/allEnemiesDead to 'win'")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5259Runner.cs"
    exe_path = scratch_bin / "Test5259Runner.exe"
    rc_path = scratch_bin / "Test5259Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5259Runner exited rc={proc.returncode}")

    print(f"\n[test_5_259] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
