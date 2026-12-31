#!/usr/bin/env python3
"""Directive v1.7.0-alpha5a (M2 4P symmetric potion rescue + AnyPlayer full-party targeting,
M3 Act 2/3 elite guard + REGENT low-sustain lock + FOOL focus logit bias,
M4 shop relic logit bonus + card anti-siphon penalty)
offline C# 5 unit test & static guardrail suite."""

from __future__ import annotations

import hashlib
import json
import re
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
using AiTeammate.AlphaDefect;

public static class TestV170Alpha5aRunner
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
        Type t = typeof(TestV170Alpha5aRunner).Assembly.GetType("RunnerBody");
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
        // ============================================================
        // 1. M2: P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure
        // ============================================================
        // Non-headless: non-human target always false even on lethal
        Check(!P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            false, false, 10, 70, 0, 25, true, false),
            "ShouldAllowEmergencyRescueForTargetPure non-headless non-human lethal -> false");
        // Non-headless: human target lethal -> true
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            false, true, 15, 70, 5, 20, false, false),
            "ShouldAllowEmergencyRescueForTargetPure non-headless human exact lethal (20 >= 15+5) -> true");
        // Non-headless: human target non-lethal heavy elite chunk -> true (delegates to IsP1InEmergencyCrisis)
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            false, true, 40, 80, 0, 30, true, false),
            "ShouldAllowEmergencyRescueForTargetPure non-headless human elite heavy chunk (net=30>=28, post=10<=20) -> true");
        // Non-headless: human target non-lethal elite chunk on Act 3 Boss 1 -> false (do not burn Boss 2 rescue potion)
        Check(!P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            false, true, 40, 80, 0, 30, true, true),
            "ShouldAllowEmergencyRescueForTargetPure Act3 Boss 1 non-lethal heavy chunk -> false");
        // Act 3 Boss 1 lethal -> true (both human and headless non-human)
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, true, 25, 80, 5, 30, true, true),
            "ShouldAllowEmergencyRescueForTargetPure Act3 Boss 1 human lethal -> true");
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, false, 25, 80, 5, 30, true, true),
            "ShouldAllowEmergencyRescueForTargetPure Act3 Boss 1 headless bot lethal -> true");
        // Headless 4P: non-human target lethal -> true, non-lethal elite chunk -> false
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, false, 20, 70, 10, 30, false, false),
            "ShouldAllowEmergencyRescueForTargetPure headless 4P bot exact lethal (30 >= 20+10) -> true");
        Check(!P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, false, 40, 80, 0, 30, true, false),
            "ShouldAllowEmergencyRescueForTargetPure headless 4P bot non-lethal elite chunk -> false");
        // Headless 4P: human (P1) target non-lethal elite chunk (not Act 3 Boss 1) -> true
        Check(P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, true, 40, 80, 0, 30, true, false),
            "ShouldAllowEmergencyRescueForTargetPure headless 4P human non-lethal elite chunk -> true");
        // Edge guards: dead target or 0 incoming damage -> false
        Check(!P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, true, 0, 80, 0, 20, true, false),
            "ShouldAllowEmergencyRescueForTargetPure dead target -> false");
        Check(!P1EmergencyPotionRescue.ShouldAllowEmergencyRescueForTargetPure(
            true, true, 10, 80, 0, 0, true, false),
            "ShouldAllowEmergencyRescueForTargetPure zero incoming -> false");

        // ============================================================
        // 2. M3.1: AlphaDefectMacroEngine.ShouldVetoEliteRoutePure
        // ============================================================
        // Solo (partySize < 2) -> always false
        Check(!AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(0, 0.20, 0.20, 1),
            "ShouldVetoEliteRoutePure solo Act1 -> false");
        Check(!AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(1, 0.20, 0.20, 1),
            "ShouldVetoEliteRoutePure solo Act2 -> false");
        // Act 1 (actIndex == 0): avg < 0.58 only
        Check(AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(0, 0.579, 0.50, 4),
            "ShouldVetoEliteRoutePure Act1 avg=0.579 -> true");
        Check(!AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(0, 0.58, 0.30, 4),
            "ShouldVetoEliteRoutePure Act1 avg=0.58 min=0.30 -> false (preserves Act 1 rule)");
        // Act 2 (actIndex == 1): avg < 0.62 || min < 0.42
        Check(AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(1, 0.619, 0.55, 4),
            "ShouldVetoEliteRoutePure Act2 avg=0.619 -> true");
        Check(AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(1, 0.75, 0.419, 4),
            "ShouldVetoEliteRoutePure Act2 healthy avg=0.75 but squishy min=0.419 -> true");
        Check(!AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(1, 0.62, 0.42, 4),
            "ShouldVetoEliteRoutePure Act2 exact boundary avg=0.62 min=0.42 -> false");
        // Act 3 (actIndex >= 2): avg < 0.58 || min < 0.35
        Check(AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(2, 0.579, 0.50, 4),
            "ShouldVetoEliteRoutePure Act3 avg=0.579 -> true");
        Check(AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(2, 0.75, 0.349, 4),
            "ShouldVetoEliteRoutePure Act3 min=0.349 -> true");
        Check(!AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(2, 0.58, 0.35, 4),
            "ShouldVetoEliteRoutePure Act3 exact boundary avg=0.58 min=0.35 -> false");

        // ============================================================
        // 3. M3.3: AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure
        // ============================================================
        Check(Near(AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(0.0, 1.0), 0.0),
            "ComputeCoopFoolFocusLogitBiasPure score=0 -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(14.0, 0.0), 0.0),
            "ComputeCoopFoolFocusLogitBiasPure scale=0 -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(14.0, -0.5), 0.0),
            "ComputeCoopFoolFocusLogitBiasPure negative scale -> 0.0");
        double ff11 = AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(11.0, 1.0);
        Check(Near(ff11, 0.5),
            "ComputeCoopFoolFocusLogitBiasPure score=11 scale=1.0 -> 0.5 (got " + ff11 + ")");
        double ffNeg8 = AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(-8.0, 1.5);
        Check(Near(ffNeg8, (-8.0 / 22.0) * 1.5),
            "ComputeCoopFoolFocusLogitBiasPure score=-8 scale=1.5 linear (got " + ffNeg8 + ")");
        // Hard clamp +/- 1.20 * draftScale
        double ffPosCap = AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(40.0, 1.5);
        Check(Near(ffPosCap, 1.20 * 1.5),
            "ComputeCoopFoolFocusLogitBiasPure score=+40 clamped to +1.20*scale (got " + ffPosCap + ")");
        double ffNegCap = AlphaDefectMacroEngine.ComputeCoopFoolFocusLogitBiasPure(-35.0, 1.5);
        Check(Near(ffNegCap, -1.20 * 1.5),
            "ComputeCoopFoolFocusLogitBiasPure score=-35 clamped to -1.20*scale (got " + ffNegCap + ")");

        // ============================================================
        // 4. M4: AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure
        // ============================================================
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(200, 199, 0, 1.0), 0.0),
            "ComputeCoopShopRelicLogitBonusPure unaffordable -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(0, 250, 0, 1.0), 0.0),
            "ComputeCoopShopRelicLogitBonusPure cost<=0 -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(150, 250, 0, 0.0), 0.0),
            "ComputeCoopShopRelicLogitBonusPure scale<=0 -> 0.0");
        double rAct1Exp = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(220, 300, 0, 1.0);
        Check(Near(rAct1Exp, 0.95),
            "ComputeCoopShopRelicLogitBonusPure Act1 cost=220 -> 0.95 (got " + rAct1Exp + ")");
        double rAct1Cheap = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(180, 300, 0, 1.0);
        Check(Near(rAct1Cheap, 1.20),
            "ComputeCoopShopRelicLogitBonusPure Act1 cost=180 (+0.25 discount) -> 1.20 (got " + rAct1Cheap + ")");
        double rAct2Exp = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(240, 300, 1, 1.0);
        Check(Near(rAct2Exp, 1.15),
            "ComputeCoopShopRelicLogitBonusPure Act2 cost=240 -> 1.15 (got " + rAct2Exp + ")");
        double rAct2Cheap = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(150, 300, 1, 1.2);
        Check(Near(rAct2Cheap, 1.40 * 1.2),
            "ComputeCoopShopRelicLogitBonusPure Act2 cost=150 hits 1.40*scale cap (got " + rAct2Cheap + ")");
        double rAct3Exp = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(250, 300, 2, 1.0);
        Check(Near(rAct3Exp, 0.85),
            "ComputeCoopShopRelicLogitBonusPure Act3 cost=250 -> 0.85 (got " + rAct3Exp + ")");
        double rAct3Cheap = AlphaDefectMacroEngine.ComputeCoopShopRelicLogitBonusPure(160, 300, 2, 1.0);
        Check(Near(rAct3Cheap, 1.10),
            "ComputeCoopShopRelicLogitBonusPure Act3 cost=160 -> 1.10 (got " + rAct3Cheap + ")");

        // ============================================================
        // 5. M4: AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure
        // ============================================================
        double asHit = AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure(
            true, false, 200, 60, 160, 1.5);
        Check(Near(asHit, -0.55 * 1.5),
            "ComputeCoopShopCardAntiSiphonPenaltyPure siphons relic (200-60=140<160) -> -0.55*scale (got " + asHit + ")");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure(
            true, false, 220, 60, 160, 1.5), 0.0),
            "ComputeCoopShopCardAntiSiphonPenaltyPure exact remaining (220-60=160>=160) -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure(
            false, false, 200, 60, 160, 1.5), 0.0),
            "ComputeCoopShopCardAntiSiphonPenaltyPure no affordable relic -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure(
            true, true, 200, 60, 160, 1.5), 0.0),
            "ComputeCoopShopCardAntiSiphonPenaltyPure card has coop/profile bonus -> 0.0");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopShopCardAntiSiphonPenaltyPure(
            true, false, 200, 60, 160, 0.0), 0.0),
            "ComputeCoopShopCardAntiSiphonPenaltyPure scale<=0 -> 0.0");

        Console.WriteLine("C# Summary: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Compile and execute C# 5 test runner
    with tempfile.TemporaryDirectory(prefix="test_v170a5a_") as td:
        td_path = Path(td)
        cs_path = td_path / "test_v170_alpha5a.cs"
        exe_path = td_path / "test_v170_alpha5a.exe"
        rc_path = td_path / "test_v170_alpha5a.runtimeconfig.json"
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

    # 2. Static scope & freeze guardrails
    diff_all = subprocess.run(
        ["git", "diff", "--name-only"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    changed_files = [ln.strip() for ln in (diff_all.stdout or "").splitlines() if ln.strip()]
    allowed_tracked = {
        "src/P1EmergencyPotionRescue.cs",
        "src/BattleTraceRecorder.cs",
        "src/AlphaDefect/AlphaDefectMacroEngine.cs",
        "src/LocalDuoHost.cs",
        "mod/AiTeammate.dll",
    }
    forbidden_touched = [f for f in changed_files if f not in allowed_tracked]
    check(len(forbidden_touched) == 0,
          f"Only allowed tracked files modified (unexpected={forbidden_touched})")
    check("src/CoopPhaseScheduler5_232.cs" not in changed_files,
          "src/CoopPhaseScheduler5_232.cs untouched (M1 deferred to alpha5b)")

    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "--", "mod/*.json"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    check(diff_json.returncode == 0 and diff_json.stdout.strip() == "",
          "Zero diff on mod/*.json (frozen weights untouched)")

    # 3. Source wiring & REGENT low-sustain lock
    rescue_src = (REPO / "src" / "P1EmergencyPotionRescue.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    macro_src = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs").read_text(encoding="utf-8")
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")

    check("AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(" in duo_src,
          "LocalDuoHost.cs wires AlphaDefectMacroEngine.ShouldVetoEliteRoutePure into AutoClimb map routing")
    check("[AiTeammate][AutoClimb] low-hp-elite-veto" in duo_src,
          "LocalDuoHost.cs logs [AiTeammate][AutoClimb] low-hp-elite-veto when skipping elite branches")
    check("0.5 * (p1HpRatio + p2HpRatio)" not in duo_src,
          "LocalDuoHost.cs removed 2P-only hardcoded `0.5 * (p1HpRatio + p2HpRatio)` HP average")

    check("ShouldAllowEmergencyRescueForTargetPure(" in rescue_src,
          "P1EmergencyPotionRescue.cs defines and wires ShouldAllowEmergencyRescueForTargetPure")
    check("IsCurrentRoomAct3FirstOfDoubleBoss()" in rescue_src,
          "P1EmergencyPotionRescue.cs wires Act 3 double-boss first-fight check")
    check("bot.NetId == endangeredHuman.NetId" in rescue_src,
          "P1EmergencyPotionRescue.cs enforces non-self directed rescue edges")
    check("pot.TargetType == TargetType.Self" in rescue_src,
          "P1EmergencyPotionRescue.cs skips TargetType.Self potions during ally rescue")

    check("bestDrawMate" in btr_src and "bestDefMate" in btr_src,
          "BattleTraceRecorder.cs scans all living teammates for AnyPlayer draw & defense cards")

    check('cid.Contains("REGENT")' in macro_src,
          "AlphaDefectMacroEngine.cs locks REGENT inside IsLowSustainCharacter")
    check("ShouldVetoEliteRoutePure(" in macro_src,
          "AlphaDefectMacroEngine.cs wires ShouldVetoEliteRoutePure into ConsensusMapVote")
    check("act{0}_low_hp_elite_guard(avg={1:F2},min={2:F2})" in macro_src,
          "AlphaDefectMacroEngine.cs logs act{N}_low_hp_elite_guard(avg=...,min=...)")
    check("ComputeCoopFoolFocusLogitBiasPure(" in macro_src and "FoolDraftPolicy5_199.EvaluateLive(" in macro_src,
          "AlphaDefectMacroEngine.cs wires FoolDraftPolicy5_199.EvaluateLive + ComputeCoopFoolFocusLogitBiasPure")
    check("foolFocus={10:+0.00;-0.00;0.00}" in macro_src,
          "AlphaDefectMacroEngine.cs logs foolFocus in coop-draft-bonus")
    check("ComputeCoopShopRelicLogitBonusPure(" in macro_src and "ComputeCoopShopCardAntiSiphonPenaltyPure(" in macro_src,
          "AlphaDefectMacroEngine.cs wires shop relic logit bonus and anti-siphon penalty")

    # 4. Strict C# 5 syntax check on diff hunks of modified .cs files
    cs_diff = subprocess.run(
        ["git", "diff", "-U0", "--",
         "src/P1EmergencyPotionRescue.cs",
         "src/BattleTraceRecorder.cs",
         "src/AlphaDefect/AlphaDefectMacroEngine.cs",
         "src/LocalDuoHost.cs"],
        cwd=str(REPO), capture_output=True, text=True, encoding="utf-8", errors="replace",
    )
    added_lines = [
        ln[1:] for ln in (cs_diff.stdout or "").splitlines()
        if ln.startswith("+") and not ln.startswith("+++")
    ]
    cs6_violations = []
    cs6_patterns = [
        ("null-conditional ?.", re.compile(r"\?\.|\?\[")),
        ("null-coalesce-assign ??=", re.compile(r"\?\?=")),
        ("string-interpolation $\"", re.compile(r'\$"')),
        ("out-var", re.compile(r"\bout\s+var\b")),
        ("target-typed new()", re.compile(r"\bnew\s*\(")),
    ]
    for ln in added_lines:
        code_part = ln.split("//", 1)[0]
        for label, pat in cs6_patterns:
            if pat.search(code_part):
                cs6_violations.append(f"{label}: {ln.strip()}")
    check(len(cs6_violations) == 0,
          f"Zero C# 6+ syntax in added lines (violations={cs6_violations})")

    # 5. Three-way DLL SHA-256 parity
    check(REPO_DLL.exists() and SCRATCH_DLL.exists() and GAME_DLL.exists(),
          "All 3 AiTeammate.dll artifacts exist")
    if REPO_DLL.exists() and SCRATCH_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_scratch == h_game,
              f"3-way DLL SHA-256 parity OK ({h_repo[:16]}...)")

    print(f"\n=== Summary: {_pass} passed, {_fail} failed ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
