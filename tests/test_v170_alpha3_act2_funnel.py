#!/usr/bin/env python3
"""Directive v1.7.0-alpha3 (Act 2 Funnel Breakthrough) offline C# unit test & guardrail suite."""

from __future__ import annotations

import hashlib
import json
import subprocess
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

public static class TestV170Alpha3Runner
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
        Type t = typeof(TestV170Alpha3Runner).Assembly.GetType("RunnerBody");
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
        // 1. EvaluateDecimillipedeTargetPure (10-arg, 9-arg compat, 1P compat)
        double decRevKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            20, 240, 180, 0.75, 0, false, true, false, 4, true);
        double decRevHit = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            80, 240, 180, 0.75, 0, false, false, false, 4, true);
        double decEmergKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            20, 240, 180, 0.75, 0, true, true, false, 4, false);
        double decTrim40 = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            20, 240, 120, 0.40, 0, false, true, false, 4, false);
        double decTrim50 = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            20, 240, 120, 0.50, 0, false, true, false, 4, false);
        double dec9ArgCompat = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            20, 240, 120, 0.50, 0, false, true, false, 4);
        double dec1pCompat = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            10, 60, 50, 0.80, 0, false, true, false, 1, true);

        Check(Near(decRevKill, 45.0), "Decimillipede anySegmentReviving=true isKill=true == +45.0 (got " + decRevKill + ")");
        Check(Near(decRevHit, 12.0), "Decimillipede anySegmentReviving=true isKill=false == +12.0 (got " + decRevHit + ")");
        Check(Near(decEmergKill, 55.0), "Decimillipede emergencySurvival=true isKill=true == +55.0 (got " + decEmergKill + ")");
        Check(Near(decTrim40, 0.0), "Decimillipede 4P normal otherMaxHpRatio=0.40 does NOT trigger -120 (got " + decTrim40 + ")");
        Check(Near(decTrim50, -120.0), "Decimillipede 4P normal otherMaxHpRatio=0.50 triggers -120 (got " + decTrim50 + ")");
        Check(Near(dec9ArgCompat, -120.0), "Decimillipede 9-arg overload forwards anySegmentReviving=false (got " + dec9ArgCompat + ")");
        Check(Near(dec1pCompat, -120.0), "Decimillipede 1P (partySize=1, maxHp=60) compat overload zero regression (got " + dec1pCompat + ")");

        // 2. AreReattachSurvivorsHighHpPure
        Check(!Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.40, 252, 720, 4),
            "AreReattachSurvivorsHighHpPure 4P maxRatio=0.40 sumRatio=0.35 -> false");
        Check(Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.48, 252, 720, 4),
            "AreReattachSurvivorsHighHpPure 4P maxRatio=0.48 -> true");
        Check(Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.42, 300, 720, 4),
            "AreReattachSurvivorsHighHpPure 4P sumRatio=0.417 > 0.40 -> true");
        Check(!Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.25, 45, 150, 1),
            "AreReattachSurvivorsHighHpPure 1P maxRatio=0.25 sumHp=45 -> false");
        Check(Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.25, 46, 150, 1),
            "AreReattachSurvivorsHighHpPure 1P sumHp=46 > 45 -> true");
        Check(Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(0.31, 30, 150, 1),
            "AreReattachSurvivorsHighHpPure 1P maxRatio=0.31 > 0.30 -> true");

        // 3. EvaluateReattachIsolatedKillTerminalPure
        double termRev = Act2BossTactics5_200.EvaluateReattachIsolatedKillTerminalPure(1, 1, false, true, 0.80);
        double termFatal = Act2BossTactics5_200.EvaluateReattachIsolatedKillTerminalPure(1, 0, true, true, 0.45);
        double termHigh = Act2BossTactics5_200.EvaluateReattachIsolatedKillTerminalPure(1, 0, false, true, 0.50);
        double termMild = Act2BossTactics5_200.EvaluateReattachIsolatedKillTerminalPure(1, 0, false, false, 0.30);

        Check(Near(termRev, 35.0), "EvaluateReattachIsolatedKillTerminalPure revSegs=1 -> +35.0 (got " + termRev + ")");
        Check(Near(termFatal, 0.0), "EvaluateReattachIsolatedKillTerminalPure actorFacingFatal=true highHp=true -> 0.0 (got " + termFatal + ")");
        Check(Near(termHigh, -300.0), "EvaluateReattachIsolatedKillTerminalPure normal highHp (0.50) -> -300.0 (got " + termHigh + ")");
        Check(Near(termMild, -65.0), "EvaluateReattachIsolatedKillTerminalPure normal mild -> -65.0 (got " + termMild + ")");

        // 4. ScoreFranticEscapeEx (Insatiable 4P kill window & sandpit=2 energy optimization)
        double feSp1C0 = Act2BossTactics5_200.ScoreFranticEscapeEx(1, 0, 4, 350, 1636, false, false);
        double feSp1C2 = Act2BossTactics5_200.ScoreFranticEscapeEx(1, 2, 4, 350, 1636, false, false);
        double feSp2KwC1 = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 1, 4, 350, 1636, false, false);
        double feSp2KwC0 = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 0, 4, 350, 1636, false, false);
        double feSp2NormC1 = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 1, 4, 1200, 1636, false, false);
        double feSp2NormC0 = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 0, 4, 1200, 1636, false, false);

        Check(Near(feSp1C0, 5000.0), "ScoreFranticEscapeEx 4P sandpit=1 c=0 == 5000.0 (got " + feSp1C0 + ")");
        Check(Near(feSp1C2, 4980.0), "ScoreFranticEscapeEx 4P sandpit=1 c=2 == 4980.0 (got " + feSp1C2 + ")");
        Check(Near(feSp2KwC1, -12.0), "ScoreFranticEscapeEx 4P sandpit=2 boss=350/1636 c=1 == -12.0 (got " + feSp2KwC1 + ")");
        Check(Near(feSp2KwC0, 4.0), "ScoreFranticEscapeEx 4P sandpit=2 boss=350/1636 c=0 == 4.0 (got " + feSp2KwC0 + ")");
        Check(Near(feSp2NormC1, 12.0), "ScoreFranticEscapeEx 4P sandpit=2 boss=1200/1636 c=1 == 12.0 (got " + feSp2NormC1 + ")");
        Check(Near(feSp2NormC0, 20.0), "ScoreFranticEscapeEx 4P sandpit=2 boss=1200/1636 c=0 == 20.0 (got " + feSp2NormC0 + ")");

        // 5. RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState (Act 2 pre-boss raise & zero regressions)
        RestSiteState st = RestSiteState.Empty();
        double a2Boss63 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.63, 0.80, 3, 85.0, true, 50, 1, 30, 24, true);
        double a2Boss80 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.80, 0.80, 3, 85.0, true, 64, 1, 16, 24, true);
        double a2Boss82 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.82, 0.80, 3, 85.0, true, 66, 1, 14, 24, true);
        double a1Boss75 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.75, 0.80, 3, 85.0, true, 60, 0, 20, 24, true);
        double a2Mid70 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.70, 0.80, 3, 85.0, false, 56, 1, 24, 24, true);
        double a3Boss84 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.84, 0.80, 3, 85.0, true, 67, 2, 13, 24, true);
        double a3Boss89 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
            "heal", st, 0.89, 0.80, 3, 85.0, true, 71, 2, 9, 24, true);

        Check(a2Boss63 >= 109.2 - 1e-6, "Act2 isBeforeBoss selfHp=0.63 >= 109.2 (got " + a2Boss63.ToString("F2") + ")");
        Check(a2Boss80 > 35.0, "Act2 isBeforeBoss selfHp=0.80 NOT suppressed (> 35.0) (got " + a2Boss80.ToString("F2") + ")");
        Check(a2Boss82 <= 35.0, "Act2 isBeforeBoss selfHp=0.82 triggers suppression (<= 35.0) (got " + a2Boss82.ToString("F2") + ")");
        Check(a1Boss75 <= 35.0, "Act1 isBeforeBoss selfHp=0.75 still suppressed (<= 35.0) (got " + a1Boss75.ToString("F2") + ")");
        Check(a2Mid70 <= 35.0, "Act2 !isBeforeBoss selfHp=0.70 still suppressed (<= 35.0) (got " + a2Mid70.ToString("F2") + ")");
        Check(a3Boss84 > 35.0, "Act3 isBeforeBoss selfHp=0.84 NOT suppressed (> 35.0) (got " + a3Boss84.ToString("F2") + ")");
        Check(a3Boss89 <= 35.0, "Act3 isBeforeBoss selfHp=0.89 still suppressed (<= 35.0) (got " + a3Boss89.ToString("F2") + ")");

        // 6. IsReattachSegmentPostDeadPure (v1.7.0-alpha3.1: Reattach + DoT/Doom resolution order)
        Check(!Act2BossTactics5_200.IsReattachSegmentPostDeadPure(10, 40, true),
            "IsReattachSegmentPostDeadPure(postHp=10, dot=40, anyReviving=true) == false");
        Check(Act2BossTactics5_200.IsReattachSegmentPostDeadPure(0, 0, true),
            "IsReattachSegmentPostDeadPure(postHp=0, dot=0, anyReviving=true) == true");
        Check(Act2BossTactics5_200.IsReattachSegmentPostDeadPure(10, 40, false),
            "IsReattachSegmentPostDeadPure(postHp=10, dot=40, anyReviving=false) == true");

        Console.WriteLine("C# Summary: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Compile and execute C# 5 test runner
    with tempfile.TemporaryDirectory(prefix="test_v170a3_") as td:
        td_path = Path(td)
        cs_path = td_path / "test_v170_alpha3.cs"
        exe_path = td_path / "test_v170_alpha3.exe"
        rc_path = td_path / "test_v170_alpha3.runtimeconfig.json"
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
    act2_src = (REPO / "src" / "Act2BossTactics5_200.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    check("!emergency && !anyRevivingSeg" in act2_src,
          "Act2BossTactics5_200.cs guards kill penalty with `!emergency && !anyRevivingSeg`")
    check("skipDotHoldForReattachRevive" in btr_src,
          "BattleTraceRecorder.cs contains `skipDotHoldForReattachRevive`")
    check("if (!anyReattachReviving)" in btr_src,
          "BattleTraceRecorder.cs guards Reattach lethal clearing with `if (!anyReattachReviving)`")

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
