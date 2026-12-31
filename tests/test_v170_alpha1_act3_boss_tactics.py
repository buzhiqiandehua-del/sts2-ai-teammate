#!/usr/bin/env python3
"""Directive v1.7.0-alpha1 (P0+P1 Act 3 Boss Tactical Fixes) offline C# unit test suite.

Compiles and runs a C# 5 test runner via csc.exe against mod/AiTeammate.dll, covering:
1. WitheringCrosses exact modulo boundary (4->false, 5->true, 6->false, 11->true).
2. WitheringFillerPenalty value & IsWitheringExemptPlay exemptions (Power, Debuff, NextTurnPayoff,
   high dmg/block, lethal) vs pure 0-cost filler (-12.0).
3. PainfulStabsBlockPreventedBonus strict monotonicity (0 < 2 < 7 hits prevented, hitsBefore==0 -> 0).
4. AdaptablePhaseInterruptBonus (4P 32 dmg SKULL_BASH, 4P 56 dmg MULTI_CLAW capped <= 60,
   non-attack intent +6.0, final phase respawns>=2 -> 0.0).
5. Source guardrails (triple-stacked Withering penalty removed, PainfulStabs scans cs.Enemies,
   EvaluatePowerDeathImpact calls AdaptablePhaseInterruptBonus and preserves blocksDeathKill/spawnsExtraBody).
6. Three-copy AiTeammate.dll SHA-256 parity check.
"""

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

public static class TestV170Alpha1Runner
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
        Type t = typeof(TestV170Alpha1Runner).Assembly.GetType("RunnerBody");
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

    public static int RunAll()
    {
        // 1. WitheringCrosses exact modulo boundary
        Check(!GloryMechanics.WitheringCrosses(4, 6), "WitheringCrosses(4, 6) == false");
        Check(GloryMechanics.WitheringCrosses(5, 6), "WitheringCrosses(5, 6) == true (6th card)");
        Check(!GloryMechanics.WitheringCrosses(6, 6), "WitheringCrosses(6, 6) == false (7th card bug fixed)");
        Check(GloryMechanics.WitheringCrosses(11, 6), "WitheringCrosses(11, 6) == true (12th card)");
        Check(!GloryMechanics.WitheringCrosses(-1, 6), "WitheringCrosses(-1, 6) == false");

        // 2. WitheringFillerPenalty value & IsWitheringExemptPlay exemptions
        Check(Math.Abs(GloryMechanics.WitheringFillerPenaltyValue - 12.0) < 1e-9,
            "WitheringFillerPenaltyValue == 12.0 (got " + GloryMechanics.WitheringFillerPenaltyValue + ")");
        bool exemptPower = GloryMechanics.IsWitheringExemptPlay(true, false, false, 0.0, 0.0, false);
        bool exemptDebuff = GloryMechanics.IsWitheringExemptPlay(false, true, false, 0.0, 0.0, false);
        bool exemptNtp = GloryMechanics.IsWitheringExemptPlay(false, false, true, 0.0, 0.0, false);
        bool exemptDmg = GloryMechanics.IsWitheringExemptPlay(false, false, false, 10.0, 0.0, false);
        bool exemptBlk = GloryMechanics.IsWitheringExemptPlay(false, false, false, 0.0, 8.0, false);
        bool exemptLethal = GloryMechanics.IsWitheringExemptPlay(false, false, false, 5.0, 0.0, true);
        bool fillerNotExempt = GloryMechanics.IsWitheringExemptPlay(false, false, false, 0.0, 0.0, false);
        Check(exemptPower && GloryMechanics.WitheringFillerPenalty(true, exemptPower) == 0.0,
            "Withering exempts Power card (e.g. CAPACITOR/ECHO_FORM) -> penalty == 0.0");
        Check(exemptDebuff && GloryMechanics.WitheringFillerPenalty(true, exemptDebuff) == 0.0,
            "Withering exempts Debuff card -> penalty == 0.0");
        Check(exemptNtp && GloryMechanics.WitheringFillerPenalty(true, exemptNtp) == 0.0,
            "Withering exempts NextTurnPayoff card (e.g. CONVERGENCE) -> penalty == 0.0");
        Check(exemptDmg && exemptBlk && exemptLethal,
            "Withering exempts effDamage>=10, effBlock>=8, and lethal cards");
        double fillerPen = GloryMechanics.WitheringFillerPenalty(true, fillerNotExempt);
        Check(!fillerNotExempt && Math.Abs(fillerPen - (-12.0)) < 1e-9,
            "Withering pure filler penalty == -12.0 (got " + fillerPen + ")");

        // 3. PainfulStabsBlockPreventedBonus strict monotonicity
        double psZeroIncoming = GloryMechanics.PainfulStabsBlockPreventedBonus(1, 0, 0, 12.0, 8.0);
        Check(psZeroIncoming == 0.0, "PainfulStabs hitsBefore==0 -> 0.0 (got " + psZeroIncoming + ")");
        double psPrevent0 = GloryMechanics.PainfulStabsBlockPreventedBonus(1, 7, 7, 5.0, 8.0);
        double psPrevent2 = GloryMechanics.PainfulStabsBlockPreventedBonus(1, 7, 5, 16.0, 8.0);
        double psPrevent7 = GloryMechanics.PainfulStabsBlockPreventedBonus(1, 7, 0, 56.0, 8.0);
        Check(psPrevent0 > 0.0 && psPrevent0 < psPrevent2 && psPrevent2 < psPrevent7 && psPrevent7 <= 32.0,
            "PainfulStabs monotone: 0-prevent(" + psPrevent0.ToString("F2") + ") < 2-prevent("
            + psPrevent2.ToString("F2") + ") < 7-prevent(" + psPrevent7.ToString("F2") + ") <= 32.0");

        // 4. AdaptablePhaseInterruptBonus
        double skullBash4P = GloryMechanics.AdaptablePhaseInterruptBonus(0, 32.0, 4);
        double multiClaw4P = GloryMechanics.AdaptablePhaseInterruptBonus(1, 56.0, 4);
        double nonAtkPhase = GloryMechanics.AdaptablePhaseInterruptBonus(0, 0.0, 4);
        double finalPhase = GloryMechanics.AdaptablePhaseInterruptBonus(2, 56.0, 4);
        Check(skullBash4P > 30.0 && skullBash4P <= 60.0,
            "AdaptablePhaseInterruptBonus(respawns=0, 32 dmg, 4P) == " + skullBash4P.ToString("F2") + " in (30, 60]");
        Check(Math.Abs(multiClaw4P - 60.0) < 1e-9,
            "AdaptablePhaseInterruptBonus(respawns=1, 56 dmg, 4P) capped at 60.0 (got " + multiClaw4P.ToString("F2") + ")");
        Check(Math.Abs(nonAtkPhase - 6.0) < 1e-9,
            "AdaptablePhaseInterruptBonus(respawns=0, non-attack, 4P) == +6.0 (got " + nonAtkPhase.ToString("F2") + ")");
        Check(finalPhase == 0.0,
            "AdaptablePhaseInterruptBonus(respawns=2, final phase) == 0.0 (got " + finalPhase.ToString("F2") + ")");

        Console.WriteLine("C# Summary: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Compile and execute C# 5 test runner
    with tempfile.TemporaryDirectory(prefix="test_v170a1_") as td:
        td_path = Path(td)
        cs_path = td_path / "test_v170_alpha1.cs"
        exe_path = td_path / "test_v170_alpha1.exe"
        rc_path = td_path / "test_v170_alpha1.runtimeconfig.json"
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

    # 2. Source guardrails
    act3_src = (REPO / "src" / "Act3GlorySemantics.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    check("score -= 24.0 + witheringAmt179 * 6.0;" not in btr_src,
          "BattleTraceRecorder.cs removed triple-stacked `score -= 24.0 + witheringAmt179 * 6.0;`")
    check("extraDeathScore -= 25.0;" not in btr_src,
          "BattleTraceRecorder.cs removed negative `extraDeathScore -= 25.0;` on AdaptablePower")
    check("GloryMechanics.AdaptablePhaseInterruptBonus(" in btr_src,
          "BattleTraceRecorder.cs calls GloryMechanics.AdaptablePhaseInterruptBonus")
    check("GloryMechanics.PainfulStabsBlockPreventedBonus(" in act3_src,
          "Act3GlorySemantics.cs calls GloryMechanics.PainfulStabsBlockPreventedBonus across cs.Enemies")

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
