#!/usr/bin/env python3
"""Directive v1.7.0-alpha2 (P2 A10 Double-Boss Sustain) offline C# unit test & guardrail suite."""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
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


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class TestV170Alpha2Runner
{
    public static int Main(string[] args)
    {
        string modDir = args[0];
        string stsDir = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(modDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(stsDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        Type t = typeof(TestV170Alpha2Runner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunAll", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, null);
    }
}

public static class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static bool Near(double a, double b)
    {
        return Math.Abs(a - b) < 1e-6;
    }

    public static int RunAll()
    {
        // 1. IsAct3FirstOfDoubleBossPure + null fail-closed
        Check(PotionRoomPolicy5_190.IsAct3FirstOfDoubleBossPure(2, 10, 1, true),
            "IsAct3FirstOfDoubleBossPure(act=2, asc=10, children=1, hasBoss=true) == true");
        Check(!PotionRoomPolicy5_190.IsAct3FirstOfDoubleBossPure(2, 10, 0, false),
            "IsAct3FirstOfDoubleBossPure(act=2, asc=10, children=0, hasBoss=false) [Boss 2] == false");
        Check(!PotionRoomPolicy5_190.IsAct3FirstOfDoubleBossPure(2, 9, 1, true),
            "IsAct3FirstOfDoubleBossPure(act=2, asc=9, children=1, hasBoss=true) [non-A10] == false");
        Check(!PotionRoomPolicy5_190.IsAct3FirstOfDoubleBossPure(1, 10, 1, true),
            "IsAct3FirstOfDoubleBossPure(act=1, asc=10, children=1, hasBoss=true) [Act 2] == false");
        Check(PotionRoomPolicy5_190.IsAct3FirstOfDoubleBossPure(2, -1, 1, true),
            "IsAct3FirstOfDoubleBossPure(act=2, asc=-1, children=1, hasBoss=true) [asc fallback] == true");
        Check(!PotionRoomPolicy5_190.IsAct3FirstOfDoubleBoss(null),
            "IsAct3FirstOfDoubleBoss(null) fail-closed == false");

        // 2. OpportunityCostMultiplierForBoss
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true), 0.30),
            "OpportunityCostMultiplierForBoss(true) == 0.30");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(false), 0.0),
            "OpportunityCostMultiplierForBoss(false) == 0.0");

        // 3. ComputeBossPotionScoreBoostPure: Act 3 Boss 1 vs Boss 2 (v1.7.0-alpha4 stratified thresholds)
        double b1NonUrgNonScale = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "FIRE_POTION", 0.85, 0.80, 0, true);
        double b1NonUrgScale = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "STRENGTH_POTION", 0.85, 0.80, 0, true);
        double b1UrgHp = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "FIRE_POTION", 0.60, 0.80, 0, true);
        double b1UrgUnblk = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "STRENGTH_POTION", 0.85, 0.80, 28, true);
        Check(Near(b1NonUrgNonScale, 0.0), "Act3 Boss1 T2 non-urgent non-scaling == 0.0 (got " + b1NonUrgNonScale + ")");
        Check(Near(b1NonUrgScale, 28.0), "Act3 Boss1 T2 non-urgent true-scaling == 28.0 (got " + b1NonUrgScale + ")");
        Check(Near(b1UrgHp, 30.0), "Act3 Boss1 T2 urgent (teamAvgHp=0.60) non-scaling == 30.0 (got " + b1UrgHp + ")");
        Check(Near(b1UrgUnblk, 58.0), "Act3 Boss1 T2 urgent (unblocked=28) true-scaling == 58.0 (got " + b1UrgUnblk + ")");

        double b2Scale = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "STRENGTH_POTION", 0.85, 0.80, 0, false);
        double b2NonScaleSafe = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "FIRE_POTION", 0.85, 0.80, 0, false);
        double b2NonScaleDmg = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "FIRE_POTION", 0.85, 0.80, 10, false);
        Check(Near(b2Scale, 55.0), "Act3 Boss2 T2 scaling == 55.0 (got " + b2Scale + ")");
        Check(Near(b2NonScaleSafe, 35.0), "Act3 Boss2 T2 non-scaling safe == 35.0 (got " + b2NonScaleSafe + ")");
        Check(Near(b2NonScaleDmg, 50.0), "Act3 Boss2 T2 non-scaling unblocked>0 == 50.0 (got " + b2NonScaleDmg + ")");

        // 4. ComputeBossPotionTerminalBonusPure: Act 3 Boss 1 vs Boss 2 (v1.7.0-alpha4 thresholds)
        double tb1NonUrg2 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 2, 0.85, 0.80, 0.0, 80.0, 0.0, true);
        double tb1NonUrg4 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 4, 0.85, 0.80, 0.0, 80.0, 0.0, true);
        double tb1Urg2 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 2, 0.60, 0.80, 0.0, 80.0, 0.0, true);
        double tb2T2 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 2, 0.85, 0.80, 0.0, 80.0, 0.0, false);
        double tb2T5 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 5, 2, 0.85, 0.80, 0.0, 80.0, 0.0, false);
        Check(Near(tb1NonUrg2, 0.0), "Act3 Boss1 terminal non-urgent 2 pots == 0.0 (got " + tb1NonUrg2 + ")");
        Check(Near(tb1NonUrg4, 0.0), "Act3 Boss1 terminal non-urgent 4 pots == 0.0 (got " + tb1NonUrg4 + ")");
        Check(Near(tb1Urg2, 16.0), "Act3 Boss1 terminal urgent (teamAvgHp=0.60) 2 pots capped == 16.0 (got " + tb1Urg2 + ")");
        Check(Near(tb2T2, 22.0), "Act3 Boss2 terminal T2 2 pots == 22.0 (got " + tb2T2 + ")");
        Check(Near(tb2T5, 16.0), "Act3 Boss2 terminal T5 2 pots == 16.0 (got " + tb2T5 + ")");

        // 5. RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState (Act 3 pre-boss & regressions)
        RestSiteState st = RestSiteState.Empty();
        double a3Boss62 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.62, 0.80, 3, 85.0, true, 50, 2, 30, 24, true);
        double a3Boss70 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.70, 0.80, 3, 85.0, true, 56, 2, 24, 24, true);
        double a3Boss84 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.84, 0.80, 3, 85.0, true, 67, 2, 13, 24, true);
        double a3Boss89 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.89, 0.80, 3, 85.0, true, 71, 2, 9, 24, true);
        double a2Boss82 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.82, 0.80, 3, 85.0, true, 66, 1, 14, 24, true);
        double a3Mid72 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.72, 0.80, 3, 85.0, false, 58, 2, 22, 24, true);

        Check(a3Boss62 >= 112.0, "Act3 isBeforeBoss selfHp=0.62 >= 112.0 (got " + a3Boss62.ToString("F2") + ")");
        Check(a3Boss70 >= 96.7 - 1e-6, "Act3 isBeforeBoss selfHp=0.70 >= 96.7 (got " + a3Boss70.ToString("F2") + ")");
        Check(a3Boss84 > 35.0, "Act3 isBeforeBoss selfHp=0.84 NOT suppressed <= 35.0 (got " + a3Boss84.ToString("F2") + ")");
        Check(a3Boss89 <= 35.0, "Act3 isBeforeBoss selfHp=0.89 triggers suppression <= 35.0 (got " + a3Boss89.ToString("F2") + ")");
        Check(a2Boss82 <= 35.0, "Act2 isBeforeBoss selfHp=0.82 still suppressed <= 35.0 (got " + a2Boss82.ToString("F2") + ")");
        Check(a3Mid72 <= 35.0, "Act3 !isBeforeBoss selfHp=0.72 still suppressed <= 35.0 (got " + a3Mid72.ToString("F2") + ")");

        Console.WriteLine("C# Summary: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Compile and execute C# 5 test runner
    with tempfile.TemporaryDirectory(prefix="test_v170a2_") as td:
        td_path = Path(td)
        cs_path = td_path / "test_v170_alpha2.cs"
        exe_path = td_path / "test_v170_alpha2.exe"
        rc_path = td_path / "test_v170_alpha2.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")
        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}",
            f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))
        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        comp_out = ((comp.stdout or "").strip() + " " + (comp.stderr or "").strip()).strip()
        check(comp.returncode == 0, f"csc.exe compiled C# 5 test runner cleanly ({comp_out})".strip())
        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                    "additionalProbingPaths": [str(STS2_DIR)],
                }
            }), encoding="utf-8")
            run = subprocess.run(
                [DOTNET, "exec", str(exe_path), str(REPO_DLL.parent), str(STS2_DIR)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            print((run.stdout or "").rstrip())
            if (run.stderr or "").strip():
                print((run.stderr or "").rstrip())
            check(run.returncode == 0, "C# pure formula unit test runner exited 0")

    # 2. Source static guardrails
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    check("potActIdx >= 2 && !isAct3FirstOfDoubleBoss" in p2_src,
          "P2DecisionEngine.cs guards `potActIdx >= 2 && !isAct3FirstOfDoubleBoss`")
    check("queenEnragePenalty = 48.0;" in p2_src,
          "P2DecisionEngine.cs preserves `queenEnragePenalty = 48.0;` untouched")
    check("OpportunityCostMultiplierForBoss(" in btr_src,
          "BattleTraceRecorder.cs calls OpportunityCostMultiplierForBoss")

    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "--", "mod/*.json"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    check(diff_json.returncode == 0 and diff_json.stdout.strip() == "",
          "Zero diff on mod/*.json (frozen weights untouched)")

    # 3. Three-copy DLL SHA-256 parity
    hashes = {}
    for label, p in (("mod/AiTeammate.dll", REPO_DLL), ("scratch/bin/AiTeammate.dll", SCRATCH_DLL), ("game_mods/AiTeammate.dll", GAME_DLL)):
        exists = p.is_file()
        check(exists, f"DLL exists: {p}")
        if exists:
            h = sha256_file(p)
            hashes[label] = h
            print(f"  SHA256 {label:28s}: {h}")
    check(len(hashes) == 3 and len(set(hashes.values())) == 1, "All 3 AiTeammate.dll copies have identical SHA-256")

    print(f"\nPython Suite Summary: {_pass} passed, {_fail} failed")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
