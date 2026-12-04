#!/usr/bin/env python3
"""Directive #5.240 verification suite:
1. Slither enchantment cost-aware target scoring (cost>=3 +60, cost==2 +25, cost<=1 -80):
   - Given 1-cost ORBIT+ and 4-cost KINGLY_KICK, must choose 4-cost card and forbid 1-cost.
   - Falls back cleanly when no candidate has cost >= 2.
2. Regent Star Economy Gate & universal non-basic defense floor:
   - regGen=1, regSpend=2 penalizes starCost>=2 / Star-X (-35.0), starCost==1 (-18.0),
     and boosts IsStarGenerator (+22.0 / +30.0 when regSpend >= regGen + 2).
   - Non-basic defense deficit at floor=10, nonBasicDefCount=0 grants +24.0 (+16.0 at 2),
     while starter DEFEND_* cards never count toward or receive the bonus.
3. Transformation Upgrade priority & High-HP Heal cap:
   - CardUpgradeDiffEvaluator.GetDiff succeeds (Valid=true, BattleTrance Cards 3->4).
   - ScoreCardUpgrade ranks BATTLE_TRANCE decisively above THUNDERCLAP & MOLTEN_FIST.
   - RestSiteDecisionEvaluator caps Heal <= 35.0 at 86% HP before Boss and selects Smith.
4. Multi-worker save dir alignment:
   - WorkerIsolation5_231.FindSavesDirUnderSts2Root resolves OS.GetUserDataDir() layout.
"""

import json
import os
import re
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_python_worker_user_data_alignment():
    runner_path = os.path.join(SCRIPTS_DIR, "headless_climb_runner.py")
    with open(runner_path, "r", encoding="utf-8") as fh:
        src = fh.read()
    assert_true(
        re.search(r"target_saves_dir\s*=\s*w_saves_dir\s+or\s+real_saves_dir", src) is not None,
        "headless_climb_runner must prefer w_saves_dir (inside worker APPDATA / OS.GetUserDataDir) over real_saves_dir",
    )
    print("[PASS] headless_climb_runner aligns multi-worker target_saves_dir with worker OS.GetUserDataDir()")


CS_TEST = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;

public class Test5240Runner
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

    private static CardModel MakeDetachedCard(Assembly stsAsm, string typeName)
    {
        Type t = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards." + typeName);
        if (t == null) return null;
        return (CardModel)Activator.CreateInstance(t, true);
    }

    private static int RunTests()
    {
        Assembly stsAsm = Assembly.LoadFrom(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll");

        // 1. Slither enchantment: 4-cost KINGLY_KICK vs 1-cost ORBIT+
        string slitherKey = FlowPatches.CardSelectFromDeckForEnchantmentPatch.MapEnchantmentToCoreKey(Activator.CreateInstance(typeof(Slither), true));
        Check(slitherKey == "SLITHER", "MapEnchantmentToCoreKey recognizes Slither -> SLITHER");

        double adjCost4 = FlowPatches.CardSelectFromDeckForEnchantmentPatch.ScoreEnchantmentAdjustmentForSpecs(
            "SLITHER", 4, true, true, false, false, false, 1);
        double adjCost2 = FlowPatches.CardSelectFromDeckForEnchantmentPatch.ScoreEnchantmentAdjustmentForSpecs(
            "SLITHER", 2, true, true, false, false, false, 1);
        double adjCost1 = FlowPatches.CardSelectFromDeckForEnchantmentPatch.ScoreEnchantmentAdjustmentForSpecs(
            "SLITHER", 1, true, false, false, true, false, 1);
        double adjCost1OnlyPool = FlowPatches.CardSelectFromDeckForEnchantmentPatch.ScoreEnchantmentAdjustmentForSpecs(
            "SLITHER", 1, false, false, false, true, false, 1);

        Check(Math.Abs(adjCost4 - 60.0) < 1e-6, string.Format("SLITHER cost>=3 bonus == +60.0 (got {0:F1})", adjCost4));
        Check(Math.Abs(adjCost2 - 25.0) < 1e-6, string.Format("SLITHER cost==2 bonus == +25.0 (got {0:F1})", adjCost2));
        Check(Math.Abs(adjCost1 - (-80.0)) < 1e-6, string.Format("SLITHER cost<=1 penalty == -80.0 when cost>=2 exists (got {0:F1})", adjCost1));
        Check(adjCost1OnlyPool >= 0.0, "SLITHER skips penalty when pool has no cost>=2 card");

        double orbitPlusScore = 95.0 + adjCost1;   // high static score 1-cost Orbit+
        double kinglyKickScore = 65.0 + adjCost4;  // 4-cost Kingly Kick
        Check(kinglyKickScore > orbitPlusScore && kinglyKickScore - orbitPlusScore >= 100.0,
            string.Format("4-cost KINGLY_KICK ({0:F1}) crushes 1-cost ORBIT+ ({1:F1}) for SLITHER", kinglyKickScore, orbitPlusScore));

        // Check real CardModel cost/type scoring for Orbit (upgraded to 1 cost) vs KinglyKick (4 cost)
        CardModel kinglyKick = MakeDetachedCard(stsAsm, "KinglyKick");
        CardModel orbit = MakeDetachedCard(stsAsm, "Orbit");
        if (kinglyKick != null && orbit != null)
        {
            double kkAdj = FlowPatches.CardSelectFromDeckForEnchantmentPatch.ScoreEnchantmentCandidateAdjustment(kinglyKick, "SLITHER", true);
            Check(kkAdj >= 60.0, string.Format("Real KinglyKick Model gets SLITHER +{0:F1} bonus", kkAdj));
        }

        // 2. Regent Star Economy Gate
        double pStardust = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, -1, true);
        double pGamma = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, 3, false);
        double pGuiding = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, 1, false);
        double bGenModest = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 1, true, 0, false);
        double bGenStarved = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 3, true, 0, false);
        Check(Math.Abs(pStardust - (-35.0)) < 1e-6 && Math.Abs(pGamma - (-35.0)) < 1e-6,
            string.Format("regGen=1,regSpend=2 taxes Stardust ({0:F1}) & GammaBlast ({1:F1}) by -35", pStardust, pGamma));
        Check(Math.Abs(pGuiding - (-18.0)) < 1e-6,
            string.Format("regGen=1,regSpend=2 taxes cost-1 spender by -18 (got {0:F1})", pGuiding));
        Check(Math.Abs(bGenModest - 22.0) < 1e-6 && Math.Abs(bGenStarved - 30.0) < 1e-6,
            string.Format("Star generators boosted +22.0 (spend==gen) / +30.0 (spend>=gen+2): got {0:F1}/{1:F1}", bGenModest, bGenStarved));

        // 3. Universal non-basic defense floor (#5.245 strengthened to +28 / +22 / +20)
        double defZeroFloor10 = DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 10, 0, true);
        double defTwoFloor10 = DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 10, 2, true);
        double defThreeFloor10 = DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 10, 3, true);
        double defThreeAct2 = DeckSynergyEvaluator.EvaluateDefenseFloorBonus(1, 20, 3, true);
        double nonDefFloor10 = DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 10, 0, false);
        Check(Math.Abs(defZeroFloor10 - 28.0) < 1e-6, string.Format("floor=10,def=0 grants +28.0 (got {0:F1})", defZeroFloor10));
        Check(Math.Abs(defTwoFloor10 - 22.0) < 1e-6, string.Format("floor=10,def=2 grants +22.0 (got {0:F1})", defTwoFloor10));
        Check(Math.Abs(defThreeFloor10) < 1e-6, "floor=10,def=3 needs no floor bonus");
        Check(Math.Abs(defThreeAct2 - 20.0) < 1e-6, string.Format("act=1(Act2),def=3 still grants +20.0 (got {0:F1})", defThreeAct2));
        Check(Math.Abs(nonDefFloor10) < 1e-6, "non-defense candidate gets 0 floor bonus");

        CardModel basicDefend = MakeDetachedCard(stsAsm, "DefendRegent") ?? MakeDetachedCard(stsAsm, "DefendIronclad");
        CardModel blockSkill = MakeDetachedCard(stsAsm, "ShrugItOff") ?? MakeDetachedCard(stsAsm, "CloakOfStars");
        CardModel weakAtk = MakeDetachedCard(stsAsm, "Uppercut") ?? MakeDetachedCard(stsAsm, "Neutralize");
        Check(basicDefend != null && !DeckSynergyEvaluator.IsNonBasicDefenseCard(basicDefend), "Starter Defend excluded from IsNonBasicDefenseCard");
        Check(blockSkill != null && DeckSynergyEvaluator.IsNonBasicDefenseCard(blockSkill), "Block Skill counts as IsNonBasicDefenseCard");
        Check(weakAtk != null && DeckSynergyEvaluator.IsNonBasicDefenseCard(weakAtk), "Weak applier counts as IsNonBasicDefenseCard");

        // 4. CardUpgradeDiff + Transformation Upgrade Priority + High-HP Boss-door Heal Cap
        CardModel bt = MakeDetachedCard(stsAsm, "BattleTrance");
        CardModel tc = MakeDetachedCard(stsAsm, "Thunderclap");
        CardModel mf = MakeDetachedCard(stsAsm, "MoltenFist");
        var diffBt = CardUpgradeDiffEvaluator.GetDiff(bt);
        Check(diffBt.Valid && diffBt.VarDelta("Cards") >= 1m,
            string.Format("CardUpgradeDiffEvaluator.GetDiff(BattleTrance) Valid={0} CardsDelta={1}", diffBt.Valid, diffBt.VarDelta("Cards")));
        double uqBt = CardUpgradeDiffEvaluator.UpgradeQualityScore(diffBt, bt, null, null);
        double uqTc = CardUpgradeDiffEvaluator.ScoreUpgrade(tc, null, null);
        double uqMf = CardUpgradeDiffEvaluator.ScoreUpgrade(mf, null, null);
        Check(uqBt > uqTc && uqBt > uqMf,
            string.Format("UpgradeQualityScore: BattleTrance ({0:F1}) > Thunderclap ({1:F1}) & MoltenFist ({2:F1})", uqBt, uqTc, uqMf));

        double scBt = DeckSynergyEvaluator.ScoreCardUpgrade(bt, null, null);
        double scTc = DeckSynergyEvaluator.ScoreCardUpgrade(tc, null, null);
        double scMf = DeckSynergyEvaluator.ScoreCardUpgrade(mf, null, null);
        Check(scBt > scTc && scBt > scMf,
            string.Format("ScoreCardUpgrade: BattleTrance ({0:F1}) > Thunderclap ({1:F1}) & MoltenFist ({2:F1})", scBt, scTc, scMf));

        // P2 Ironclad 69/80 (86%) right before Boss MUST pick Smith, NEVER Heal
        var rst = RestSiteState.Empty();
        rst.TeammateExists = true;
        rst.DeckSize = 22;
        double hp86Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", rst, 0.8625, 0.90, 4, 15.0, true, 69, 1);
        double hp86Smith = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", rst, 0.8625, 0.90, 4, 15.0, true, 69, 1);
        Check(hp86Heal <= 35.0 && hp86Smith > hp86Heal,
            string.Format("86%% HP Boss-door Heal capped ({0:F1} <= 35.0) & beaten by Smith ({1:F1})", hp86Heal, hp86Smith));

        // 5. WorkerIsolation5_231 FindSavesDirUnderSts2Root matches OS.GetUserDataDir() layout
        string tmpUserDir = Path.Combine(Path.GetTempPath(), "test5240_ud_" + Guid.NewGuid().ToString("N"), "w1", "SlayTheSpire2");
        string expectedSaves = Path.Combine(tmpUserDir, "steam", "76561199137958001", "modded", "profile1", "saves");
        Directory.CreateDirectory(expectedSaves);
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", "w1");
        File.WriteAllText(Path.Combine(expectedSaves, "current_run_mp_w1.save"), "{}");
        string resolved = WorkerIsolation5_231.FindSavesDirUnderSts2Root(tmpUserDir);
        Check(string.Equals(resolved, expectedSaves, StringComparison.OrdinalIgnoreCase),
            string.Format("FindSavesDirUnderSts2Root finds {0}", resolved ?? "null"));
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", null);
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(tmpUserDir)), true); } catch { }

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5240Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5240Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5240Runner.runtimeconfig.json")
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
    test_python_worker_user_data_alignment()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_240.py")
