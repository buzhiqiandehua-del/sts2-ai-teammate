#!/usr/bin/env python3
"""Directive #5.242 verification suite:
1. ShouldBotUndoEndTurn (AI Teammates P2/P3/P4 auto UndoEndTurn on human support):
   - Triggers when botReadyToEnd && otherAliveNotReady && hasPlayableCard && undoCount < 2
     and Energy / Hand / Stars increased since EndTurn.
   - Respects undoCountThisRound >= 2 cap and otherAliveNotReady == false guard.
   - Requires hasPlayableCard == true and actual resource gain.
2. EvaluateXCostEnergyEconomy:
   - HEAVENLY_DRILL: -32.0 (3 energy, 0 gen), -14.0 (3 energy, 1 gen), +16.0 (4+ energy or 2+ gen).
   - WHIRLWIND / SKEWER: -18.0 (3 energy, 0 gen), +10.0 (4+ energy or 2+ gen).
3. EvaluateLateActTransitionDecay & Act 2+ SOLAR_STRIKE cap:
   - SOLAR_STRIKE gets -14.0 decay in Act 2+ when deckSize >= 14; 0.0 in Act 1.
   - EvaluateRegentStarEconomyGate(..., "SOLAR_STRIKE", actIndex=1) caps generator bonus (-18.0),
     while GENESIS keeps full Act 2 Star-generator boost.
4. EvaluateScalingFinisherFloorBonus & ScoreCrossClassDraftAdjustment:
   - Grants +18.0 at floor>=10 with 0 finishers, +24.0 in Act 2+ with <=1 finisher, 0.0 at >=2.
   - Cross-class orphan guard penalizes off-class IGNITION (Defect) & PERFECTED_STRIKE (Ironclad)
     by -28.0 on Silent when lacking synergy.
"""

import json
import os
import subprocess

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

CS_TEST = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public class Test5242Runner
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
        // 1. ShouldBotUndoEndTurn
        Check(LocalDuoHost.ShouldBotUndoEndTurn(true, true, 0, 2, 0, 1, 1, 0, 0, true),
            "ShouldBotUndoEndTurn triggers on energy gain while bot ended turn & teammate active");
        Check(LocalDuoHost.ShouldBotUndoEndTurn(true, true, 0, 0, 0, 3, 1, 0, 0, true),
            "ShouldBotUndoEndTurn triggers on hand draw gain");
        Check(LocalDuoHost.ShouldBotUndoEndTurn(true, true, 1, 0, 0, 1, 1, 3, 0, true),
            "ShouldBotUndoEndTurn triggers on Stars gain with undoCount=1 (<2)");
        Check(!LocalDuoHost.ShouldBotUndoEndTurn(true, true, 2, 2, 0, 3, 1, 2, 0, true),
            "ShouldBotUndoEndTurn enforces undoCountThisRound >= 2 hard cap");
        Check(!LocalDuoHost.ShouldBotUndoEndTurn(true, false, 0, 2, 0, 3, 1, 2, 0, true),
            "ShouldBotUndoEndTurn stays false when no other alive player is active");
        Check(!LocalDuoHost.ShouldBotUndoEndTurn(true, true, 0, 2, 0, 3, 1, 2, 0, false),
            "ShouldBotUndoEndTurn stays false when bot has no playable card");
        Check(!LocalDuoHost.ShouldBotUndoEndTurn(true, true, 0, 1, 1, 2, 2, 0, 0, true),
            "ShouldBotUndoEndTurn stays false when resources did not increase");
        Check(!LocalDuoHost.ShouldBotUndoEndTurn(false, true, 0, 2, 0, 2, 2, 0, 0, true),
            "ShouldBotUndoEndTurn stays false when bot has not ended turn yet");

        // 2. EvaluateXCostEnergyEconomy
        double hd30 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("HEAVENLY_DRILL", true, 3, 0);
        double hd31 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("HEAVENLY_DRILL", true, 3, 1);
        double hd40 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("HEAVENLY_DRILL", true, 4, 0);
        double ww30 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("WHIRLWIND", true, 3, 0);
        double sk30 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("SKEWER", true, 3, 0);
        double ww40 = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("WHIRLWIND", true, 4, 0);
        double nonX = DeckSynergyEvaluator.EvaluateXCostEnergyEconomy("STRIKE_IRONCLAD", false, 3, 0);
        Check(Math.Abs(hd30 - (-32.0)) < 1e-6, string.Format("HEAVENLY_DRILL (3E,0gen) == -32.0 (got {0:F1})", hd30));
        Check(Math.Abs(hd31 - (-14.0)) < 1e-6, string.Format("HEAVENLY_DRILL (3E,1gen) == -14.0 (got {0:F1})", hd31));
        Check(Math.Abs(hd40 - 16.0) < 1e-6, string.Format("HEAVENLY_DRILL (4E,0gen) == +16.0 (got {0:F1})", hd40));
        Check(Math.Abs(ww30 - (-18.0)) < 1e-6 && Math.Abs(sk30 - (-18.0)) < 1e-6,
            string.Format("WHIRLWIND/SKEWER (3E,0gen) == -18.0 (got {0:F1}/{1:F1})", ww30, sk30));
        Check(Math.Abs(ww40 - 10.0) < 1e-6, string.Format("WHIRLWIND (4E,0gen) == +10.0 (got {0:F1})", ww40));
        Check(Math.Abs(nonX) < 1e-6, "Non-X card receives 0.0 X-cost penalty");

        // 3. EvaluateLateActTransitionDecay & SOLAR_STRIKE Act 2+ cap
        double ssAct2 = DeckSynergyEvaluator.EvaluateLateActTransitionDecay("SOLAR_STRIKE", 1, 18);
        double ssAct1 = DeckSynergyEvaluator.EvaluateLateActTransitionDecay("SOLAR_STRIKE", 0, 18);
        double ssThin = DeckSynergyEvaluator.EvaluateLateActTransitionDecay("SOLAR_STRIKE", 1, 12);
        Check(Math.Abs(ssAct2 - (-14.0)) < 1e-6, string.Format("SOLAR_STRIKE Act2 bloated == -14.0 (got {0:F1})", ssAct2));
        Check(Math.Abs(ssAct1) < 1e-6 && Math.Abs(ssThin) < 1e-6, "SOLAR_STRIKE unpenalized in Act 1 or thin deck");

        double ssGenAct1 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, true, 0, false, "SOLAR_STRIKE", 0);
        double ssGenAct2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, true, 0, false, "SOLAR_STRIKE", 1);
        double genesisAct2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, true, 0, false, "GENESIS", 1);
        Check(ssGenAct2 <= ssGenAct1 - 18.0 + 1e-6 && Math.Abs(genesisAct2 - 22.0) < 1e-6,
            string.Format("SOLAR_STRIKE Act2 generator boost capped ({0:F1} vs Act1 {1:F1}); GENESIS kept ({2:F1})", ssGenAct2, ssGenAct1, genesisAct2));

        // 4. EvaluateScalingFinisherFloorBonus & ScoreCrossClassDraftAdjustment
        double scF10 = DeckSynergyEvaluator.EvaluateScalingFinisherFloorBonus(0, 10, 0, true);
        double scAct2 = DeckSynergyEvaluator.EvaluateScalingFinisherFloorBonus(1, 20, 1, true);
        double scSat = DeckSynergyEvaluator.EvaluateScalingFinisherFloorBonus(1, 20, 2, true);
        double scNon = DeckSynergyEvaluator.EvaluateScalingFinisherFloorBonus(1, 20, 0, false);
        Check(Math.Abs(scF10 - 18.0) < 1e-6, string.Format("Floor 10 0-finisher grants +18.0 (got {0:F1})", scF10));
        Check(Math.Abs(scAct2 - 24.0) < 1e-6, string.Format("Act 2 <=1-finisher grants +24.0 (got {0:F1})", scAct2));
        Check(Math.Abs(scSat) < 1e-6 && Math.Abs(scNon) < 1e-6, "2+ finishers or non-finisher receives 0.0 bonus");

        // Cross-class orphan test with detached Silent actor + Ignition / PerfectedStrike
        Assembly stsAsm = Assembly.LoadFrom(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll");
        Type tSilent = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Characters.Silent");
        CharacterModel silentChar = tSilent != null ? (CharacterModel)Activator.CreateInstance(tSilent, true) : null;
        Player silentActor = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        FieldInfo fChar = typeof(Player).GetField("_character", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Player).GetField("<Character>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fChar != null && silentChar != null) fChar.SetValue(silentActor, silentChar);

        Type tIgn = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.Ignition");
        Type tPerf = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.PerfectedStrike");
        CardModel ignCard = tIgn != null ? (CardModel)Activator.CreateInstance(tIgn, true) : null;
        CardModel perfCard = tPerf != null ? (CardModel)Activator.CreateInstance(tPerf, true) : null;
        if (silentChar != null && ignCard != null && perfCard != null)
        {
            double ccIgn = DeckSynergyEvaluator.ScoreCrossClassDraftAdjustment(
                ignCard, silentActor, "IGNITION", 0, 0, 0, 0,
                new RegentCardTags(), new NecrobinderCardTags());
            double ccPerf = DeckSynergyEvaluator.ScoreCrossClassDraftAdjustment(
                perfCard, silentActor, "PERFECTED_STRIKE", 0, 0, 0, 0,
                new RegentCardTags(), new NecrobinderCardTags());
            Check(ccIgn <= -28.0 + 1e-6, string.Format("Off-class IGNITION on Silent penalized ({0:F1} <= -28)", ccIgn));
            Check(ccPerf <= -28.0 + 1e-6, string.Format("Off-class PERFECTED_STRIKE on Silent penalized ({0:F1} <= -28)", ccPerf));
        }

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5242Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5242Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5242Runner.runtimeconfig.json")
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
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_242.py")
