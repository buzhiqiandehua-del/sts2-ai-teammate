#!/usr/bin/env python3
"""Directive v1.7.0-alpha4 (Route A: Real Rest Site Entry + Act 3 Boss 1 Stratified Potions + Aeonglass 0-Incoming Rush)
offline C# 5 unit test & guardrail suite."""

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
using AiTeammate.AlphaDefect;

public static class TestV170Alpha4Runner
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
        Type t = typeof(TestV170Alpha4Runner).Assembly.GetType("RunnerBody");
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
        // 1. P0: ShouldForceCoopRestHealPure (Act 1/2/3 before-boss & non-before-boss, low-sustain +0.05)
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.59, 0, true, false),
            "ShouldForceCoopRestHealPure Act1 beforeBoss 0.59 < 0.60 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.60, 0, true, false),
            "ShouldForceCoopRestHealPure Act1 beforeBoss 0.60 >= 0.60 -> false");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.64, 0, true, true),
            "ShouldForceCoopRestHealPure Act1 beforeBoss lowSustain 0.64 < 0.65 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.65, 0, true, true),
            "ShouldForceCoopRestHealPure Act1 beforeBoss lowSustain 0.65 >= 0.65 -> false");

        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.65, 1, true, false),
            "ShouldForceCoopRestHealPure Act2 beforeBoss 0.65 < 0.66 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.66, 1, true, false),
            "ShouldForceCoopRestHealPure Act2 beforeBoss 0.66 >= 0.66 -> false");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.709, 1, true, true),
            "ShouldForceCoopRestHealPure Act2 beforeBoss lowSustain 0.709 < 0.71 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.711, 1, true, true),
            "ShouldForceCoopRestHealPure Act2 beforeBoss lowSustain 0.711 >= 0.71 -> false");

        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.71, 2, true, false),
            "ShouldForceCoopRestHealPure Act3 beforeBoss 0.71 < 0.72 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.72, 2, true, false),
            "ShouldForceCoopRestHealPure Act3 beforeBoss 0.72 >= 0.72 -> false");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.76, 2, true, true),
            "ShouldForceCoopRestHealPure Act3 beforeBoss lowSustain 0.76 < 0.77 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.77, 2, true, true),
            "ShouldForceCoopRestHealPure Act3 beforeBoss lowSustain 0.77 >= 0.77 -> false");

        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.44, 2, false, false),
            "ShouldForceCoopRestHealPure Act3 non-beforeBoss 0.44 < 0.45 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.45, 2, false, false),
            "ShouldForceCoopRestHealPure Act3 non-beforeBoss 0.45 >= 0.45 -> false");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.49, 1, false, true),
            "ShouldForceCoopRestHealPure Act2 non-beforeBoss lowSustain 0.49 < 0.50 -> true");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.50, 1, false, true),
            "ShouldForceCoopRestHealPure Act2 non-beforeBoss lowSustain 0.50 >= 0.50 -> false");

        // 2. P0: ShouldBlockRestHealForSmith (Act 1 0.75 / Act 2 0.82 / Act 3 0.88, lowSustain 0.90 cap, solo 0 regression)
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.74, true, 24, 24, 0, 20, 0, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act1 beforeBoss 0.74 < 0.75 -> false");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.75, true, 24, 24, 0, 20, 0, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act1 beforeBoss 0.75 >= 0.75 -> true");
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.81, true, 24, 24, 0, 15, 1, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act2 beforeBoss 0.81 < 0.82 -> false");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.82, true, 24, 24, 0, 15, 1, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act2 beforeBoss 0.82 >= 0.82 -> true");
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.84, true, 24, 24, 0, 12, 1, true, true, true),
            "ShouldBlockRestHealForSmith Coop Act2 beforeBoss lowSustain 0.84 < 0.85 (capped) -> false");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.85, true, 24, 24, 0, 12, 1, true, true, true),
            "ShouldBlockRestHealForSmith Coop Act2 beforeBoss lowSustain 0.85 >= 0.85 (capped) -> true");
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.87, true, 24, 24, 0, 10, 2, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act3 beforeBoss 0.87 < 0.88 -> false");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.88, true, 24, 24, 0, 10, 2, true, true, false),
            "ShouldBlockRestHealForSmith Coop Act3 beforeBoss 0.88 >= 0.88 -> true");
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.89, true, 24, 24, 0, 9, 2, true, true, true),
            "ShouldBlockRestHealForSmith Coop Act3 beforeBoss lowSustain 0.89 < 0.90 cap -> false");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.90, true, 24, 24, 0, 8, 2, true, true, true),
            "ShouldBlockRestHealForSmith Coop Act3 beforeBoss lowSustain 0.90 >= 0.90 cap -> true");
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.70, true, 24, 24, 0, 20, 2, false, true, false),
            "ShouldBlockRestHealForSmith Coop Act3 non-beforeBoss 0.70 >= 0.70 -> true");
        // Solo mode zero regression (0.75 regardless of Act 3 beforeBoss)
        Check(AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.75, true, 24, 24, 0, 20, 2, true, false, true),
            "ShouldBlockRestHealForSmith Solo Act3 beforeBoss 0.75 -> true (zero regression)");
        Check(!AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.74, true, 24, 24, 0, 20, 2, true, false, false),
            "ShouldBlockRestHealForSmith Solo Act3 beforeBoss 0.74 -> false (zero regression)");

        // 3. P0: ApplyCoopRestLogitBias 7-arg overload (Act 3 beforeBoss exempts -0.25)
        double biasA3Boss = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(1.0, true, true, 0.85, 0.80, 2, true);
        double biasA2Boss = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(1.0, true, true, 0.85, 0.80, 1, true);
        double biasA3Mid = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(1.0, true, true, 0.85, 0.80, 2, false);
        double bias5Arg = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(1.0, true, true, 0.85, 0.80);
        Check(Near(biasA3Boss, 1.0), "ApplyCoopRestLogitBias 7-arg Act3 beforeBoss exempts -0.25 (got " + biasA3Boss + ")");
        Check(Near(biasA2Boss, 0.75), "ApplyCoopRestLogitBias 7-arg Act2 beforeBoss retains -0.25 (got " + biasA2Boss + ")");
        Check(Near(biasA3Mid, 0.75), "ApplyCoopRestLogitBias 7-arg Act3 non-beforeBoss retains -0.25 (got " + biasA3Mid + ")");
        Check(Near(bias5Arg, 0.75), "ApplyCoopRestLogitBias 5-arg compat retains -0.25 (got " + bias5Arg + ")");

        // 4. P1: IsTrueCombatScalingPotionToken + 2-arg OpportunityCostMultiplierForBoss
        Check(PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("STRENGTH_POTION"), "STRENGTH_POTION is true scaling");
        Check(PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("CULTIST_POTION"), "CULTIST_POTION is true scaling");
        Check(PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("FOCUS_POTION"), "FOCUS_POTION is true scaling");
        Check(PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("REGEN_POTION"), "REGEN_POTION is true scaling");
        Check(PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("ESSENCE_OF_DARKNESS"), "ESSENCE_OF_DARKNESS is true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("SPEED_POTION"), "SPEED_POTION is NOT true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("ENERGY_POTION"), "ENERGY_POTION is NOT true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("SWIFT_POTION"), "SWIFT_POTION is NOT true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("DUPLICATION_POTION"), "DUPLICATION_POTION is NOT true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken("FIRE_POTION"), "FIRE_POTION is NOT true scaling");
        Check(!PotionRoomPolicy5_190.IsTrueCombatScalingPotionToken(""), "empty token is NOT true scaling");

        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, true), 0.20),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=true) == 0.20");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, false), 0.75),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=false) == 0.75");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(false, true), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=false, trueScaling=true) == 0.0");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(false, false), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=false, trueScaling=false) == 0.0");

        // 4b. v1.7.0-alpha4.1: IsAct3Boss1PotionUrgentPure + 3-arg OpportunityCostMultiplierForBoss
        Check(!PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(1, 0.80, 0.90, 0.80),
            "IsAct3Boss1PotionUrgentPure T1 safe -> false");
        Check(!PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(4, 0.65, 0.35, 0.50),
            "IsAct3Boss1PotionUrgentPure T4 exact boundary (0.65/0.35/0.50) -> false");
        Check(PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(5, 0.90, 0.90, 0.90),
            "IsAct3Boss1PotionUrgentPure round>=5 -> true");
        Check(PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(2, 0.649, 0.90, 0.90),
            "IsAct3Boss1PotionUrgentPure teamAvgHp<0.65 -> true");
        Check(PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(2, 0.90, 0.349, 0.90),
            "IsAct3Boss1PotionUrgentPure bossHp<0.35 -> true");
        Check(PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(2, 0.90, 0.90, 0.499),
            "IsAct3Boss1PotionUrgentPure actorHp<0.50 -> true");

        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, false, true), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=false, urgent=true) == 0.0");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, true, true), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=true, urgent=true) == 0.0");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, false, false), 0.75),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=false, urgent=false) == 0.75");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(true, true, false), 0.20),
            "OpportunityCostMultiplierForBoss(Boss1=true, trueScaling=true, urgent=false) == 0.20");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(false, false, false), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=false, trueScaling=false, urgent=false) == 0.0");
        Check(Near(PotionRoomPolicy5_190.OpportunityCostMultiplierForBoss(false, false, true), 0.0),
            "OpportunityCostMultiplierForBoss(Boss1=false, trueScaling=false, urgent=true) == 0.0");

        // 5. P1: ComputeBossPotionScoreBoostPure + ComputeBossPotionTerminalBonusPure
        // Non-urgent Boss 1: true scaling T1-T3 gets 28.0, burst/utility (SPEED/ENERGY/FIRE) gets 0.0
        double b1TrueScaleT2 = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "STRENGTH_POTION", 0.80, 0.80, 10, true);
        double b1SpeedT2 = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "SPEED_POTION", 0.80, 0.80, 27, true);
        double b1EnergyT2UrgUnblk = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "ENERGY_POTION", 0.80, 0.80, 28, true);
        double b1FireT5Urg = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 5, "FIRE_POTION", 0.80, 0.80, 0, true);
        double b1FireLowHpUrg = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "FIRE_POTION", 0.64, 0.80, 0, true);
        double b2SpeedT2 = PotionRoomPolicy5_190.ComputeBossPotionScoreBoostPure(
            4, false, true, 2, 2, "SPEED_POTION", 0.85, 0.80, 0, false);

        Check(Near(b1TrueScaleT2, 28.0), "Boss1 T2 non-urgent STRENGTH_POTION == 28.0 (got " + b1TrueScaleT2 + ")");
        Check(Near(b1SpeedT2, 0.0), "Boss1 T2 non-urgent (unblk=27) SPEED_POTION == 0.0 (got " + b1SpeedT2 + ")");
        Check(Near(b1EnergyT2UrgUnblk, 30.0), "Boss1 T2 urgent (unblk=28) ENERGY_POTION == 30.0 (got " + b1EnergyT2UrgUnblk + ")");
        Check(Near(b1FireT5Urg, 30.0), "Boss1 T5 urgent FIRE_POTION == 30.0 (got " + b1FireT5Urg + ")");
        Check(Near(b1FireLowHpUrg, 30.0), "Boss1 T2 urgent (teamHp=0.64) FIRE_POTION == 30.0 (got " + b1FireLowHpUrg + ")");
        Check(Near(b2SpeedT2, 55.0), "Boss2 T2 SPEED_POTION == 55.0 (zero regression, got " + b2SpeedT2 + ")");

        double tbNonUrg = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 3, 0.70, 0.80, 19.0, 80.0, 0.0, true);
        double tbUrgNetLoss = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 1, 0.80, 0.80, 20.0, 80.0, 0.0, true);
        double tbUrgT5 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 5, 2, 0.80, 0.80, 0.0, 80.0, 0.0, true);
        double tbBoss2 = PotionRoomPolicy5_190.ComputeBossPotionTerminalBonusPure(
            4, false, true, 2, 2, 2, 0.85, 0.80, 0.0, 80.0, 0.0, false);

        Check(Near(tbNonUrg, 0.0), "Boss1 terminal non-urgent (hp=0.70, netLoss=19) == 0.0 (got " + tbNonUrg + ")");
        Check(Near(tbUrgNetLoss, 9.0), "Boss1 terminal urgent (netLoss=20) 1 pot == 9.0 (got " + tbUrgNetLoss + ")");
        Check(Near(tbUrgT5, 16.0), "Boss1 terminal urgent (T5) 2 pots capped == 16.0 (got " + tbUrgT5 + ")");
        Check(Near(tbBoss2, 22.0), "Boss2 terminal T2 2 pots == 22.0 (zero regression, got " + tbBoss2 + ")");

        // 6. P2: EvaluateAeonglassZeroIncomingRushPure
        double off1, pen1;
        CrossTurnBossPredictor5_325.EvaluateAeonglassZeroIncomingRushPure(
            4, false, true, 0.0, 24, 0, 50, false, false, out off1, out pen1);
        Check(Near(off1, 7.0), "Aeonglass incoming==0 dmg=50 -> extraOffBonus == 7.0 (got " + off1 + ")");
        Check(Near(pen1, 11.0), "Aeonglass incoming==0 gainedBlk=24 -> extraOverblockPen == 11.0 (got " + pen1 + ")");

        double offCap, penCap;
        CrossTurnBossPredictor5_325.EvaluateAeonglassZeroIncomingRushPure(
            4, false, true, 0.0, 60, 0, 200, false, false, out offCap, out penCap);
        Check(Near(offCap, 12.0), "Aeonglass incoming==0 dmg=200 capped at 12.0 (got " + offCap + ")");
        Check(Near(penCap, 14.0), "Aeonglass incoming==0 gainedBlk=60 capped at 14.0 (got " + penCap + ")");

        double offRet, penRet;
        CrossTurnBossPredictor5_325.EvaluateAeonglassZeroIncomingRushPure(
            4, false, true, 0.0, 40, 0, 30, true, false, out offRet, out penRet);
        Check(Near(offRet, 4.2), "Aeonglass incoming==0 with BlockRetention still grants damage bonus 4.2 (got " + offRet + ")");
        Check(Near(penRet, 0.0), "Aeonglass incoming==0 with BlockRetention exempts overblock penalty == 0.0 (got " + penRet + ")");

        double offInc, penInc;
        CrossTurnBossPredictor5_325.EvaluateAeonglassZeroIncomingRushPure(
            4, false, true, 12.0, 40, 0, 50, false, false, out offInc, out penInc);
        Check(Near(offInc, 0.0) && Near(penInc, 0.0),
            "Aeonglass incoming>0 zero trigger (off=" + offInc + ", pen=" + penInc + ")");

        double offNonAeon, penNonAeon;
        CrossTurnBossPredictor5_325.EvaluateAeonglassZeroIncomingRushPure(
            4, false, false, 0.0, 40, 0, 50, false, false, out offNonAeon, out penNonAeon);
        Check(Near(offNonAeon, 0.0) && Near(penNonAeon, 0.0),
            "Non-Aeonglass incoming==0 zero trigger (off=" + offNonAeon + ", pen=" + penNonAeon + ")");

        Console.WriteLine("C# Summary: " + _pass + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Compile and execute C# 5 test runner
    with tempfile.TemporaryDirectory(prefix="test_v170a4_") as td:
        td_path = Path(td)
        cs_path = td_path / "test_v170_alpha4.cs"
        exe_path = td_path / "test_v170_alpha4.exe"
        rc_path = td_path / "test_v170_alpha4.runtimeconfig.json"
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

    # 2. Static guardrails
    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "--", "mod/*.json"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    check(diff_json.returncode == 0 and diff_json.stdout.strip() == "",
          "Zero diff on mod/*.json (frozen weights untouched)")

    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")
    check("queenEnragePenalty = 48.0;" in p2_src,
          "src/P2DecisionEngine.cs preserves `queenEnragePenalty = 48.0;`")
    check("potActIdx >= 2 && !isAct3FirstOfDoubleBoss" in p2_src,
          "src/P2DecisionEngine.cs preserves alpha2 double-boss potion guard untouched")
    check("PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure(" in p2_src,
          "src/P2DecisionEngine.cs wires PotionRoomPolicy5_190.IsAct3Boss1PotionUrgentPure")

    macro_src = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    ctp_src = (REPO / "src" / "CrossTurnBossPredictor5_325.cs").read_text(encoding="utf-8")
    check("effectiveMinAllyRatio, selfHpRatio, actIndex, isBeforeBoss);" in macro_src,
          "AlphaDefectMacroEngine.cs calls 7-arg ApplyCoopRestLogitBias")
    check("OpportunityCostMultiplierForBoss(isAct3FirstOfDoubleBoss, isTrueScalingPot, isBoss1Urgent)" in btr_src,
          "BattleTraceRecorder.cs calls 3-arg OpportunityCostMultiplierForBoss")
    check("EvaluateAeonglassZeroIncomingRushPure(" in ctp_src,
          "CrossTurnBossPredictor5_325.cs wires EvaluateAeonglassZeroIncomingRushPure")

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
