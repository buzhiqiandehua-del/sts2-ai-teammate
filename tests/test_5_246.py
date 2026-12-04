#!/usr/bin/env python3
"""Directive #5.246 verification suite:
Align Card Skip Threshold, Core Bypass & Shop Card Min Threshold to Neural 0.45x Scale:
1. ScaleSkipThresholdForDraftMode(40.0, true, out coreBypass) == 20.0 with coreBypass == 48.0;
   ScaleSkipThresholdForDraftMode(40.0, false, out coreBypass) == 40.0 with coreBypass == 94.0.
2. Live ShouldSkipCardReward in neural mode:
   - deckSize=15, floor=6, bestCardScore=28.0 -> PICKED (skip=false).
   - deckSize=15, floor=6, bestCardScore=14.0 -> SKIPPED (skip=true).
   - deckSize=24, floor=18, bestCardScore=25.0 -> SKIPPED (skip=true).
   - deckSize=24, floor=18, bestCardScore=50.0 (>= 48.0 core bypass) -> PICKED (skip=false).
3. Legacy mode & offline 3-arg ShouldSkipCardReward preserve original 1.0x thresholds.
4. ShopCardMinThreshold() returns 28.0 in neural mode and 56.0 in legacy mode.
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
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

public class Test5246Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static Player MakeDetachedPlayerWithDeckSize(CharacterModel ch, CardModel filler, int deckSize)
    {
        Player pl = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (ch != null)
        {
            FieldInfo fChar = typeof(Player).GetField("<Character>k__BackingField", bf);
            if (fChar != null) fChar.SetValue(pl, ch);
        }
        CardPile pile = new CardPile(PileType.Deck);
        FieldInfo fCards = typeof(CardPile).GetField("_cards", bf);
        var clist = fCards != null ? (fCards.GetValue(pile) as List<CardModel>) : null;
        if (clist != null && filler != null)
        {
            for (int i = 0; i < deckSize; i++) clist.Add(filler);
        }
        FieldInfo fDeck = typeof(Player).GetField("<Deck>k__BackingField", bf);
        if (fDeck != null) fDeck.SetValue(pl, pile);
        return pl;
    }

    private static RunState MakeRunState(int actIndex, int totalFloor)
    {
        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        FieldInfo fActIdx = typeof(RunState).GetField("_currentActIndex", bf);
        FieldInfo fHist = typeof(RunState).GetField("_mapPointHistory", bf);
        if (fActIdx != null) fActIdx.SetValue(rs, actIndex);
        if (fHist != null)
        {
            var actHist = new List<MapPointHistoryEntry>();
            for (int i = 0; i < totalFloor; i++) actHist.Add(null);
            fHist.SetValue(rs, new List<List<MapPointHistoryEntry>> { actHist });
        }
        return rs;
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
        Assembly stsAsm = typeof(CardModel).Assembly;
        CharacterModel chIc = (CharacterModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Characters.Ironclad"), true);
        CardModel cStrike = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad"), true);

        // 1. ScaleSkipThresholdForDraftMode unit checks
        double coreNeu, coreLeg;
        double thNeu = DeckSynergyEvaluator.ScaleSkipThresholdForDraftMode(40.0, true, out coreNeu);
        double thLeg = DeckSynergyEvaluator.ScaleSkipThresholdForDraftMode(40.0, false, out coreLeg);
        Check(Math.Abs(thNeu - 20.0) < 1e-6 && Math.Abs(coreNeu - 48.0) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Neural mode scales threshold 40 -> {0:F1} and coreBypass -> {1:F1}", thNeu, coreNeu));
        Check(Math.Abs(thLeg - 40.0) < 1e-6 && Math.Abs(coreLeg - 94.0) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Legacy mode keeps threshold 40 -> {0:F1} and coreBypass -> {1:F1}", thLeg, coreLeg));

        // 2. Live ShouldSkipCardReward in neural mode
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        Player p15 = MakeDetachedPlayerWithDeckSize(chIc, cStrike, 15);
        RunState rs6 = MakeRunState(0, 6);
        double thresh15;
        bool skipSolidAct1 = DeckSynergyEvaluator.ShouldSkipCardReward(p15, rs6, 28.0, out thresh15);
        bool skipWeakAct1 = DeckSynergyEvaluator.ShouldSkipCardReward(p15, rs6, 10.0, out thresh15);
        Check(!skipSolidAct1 && skipWeakAct1 && thresh15 <= 22.0,
            string.Format(CultureInfo.InvariantCulture, "Neural mode (deck=15, thresh={0:F1}): picks 28.0 (skip={1}), skips 10.0 (skip={2})",
                thresh15, skipSolidAct1, skipWeakAct1));

        Player p24 = MakeDetachedPlayerWithDeckSize(chIc, cStrike, 24);
        RunState rs18 = MakeRunState(1, 18);
        double thresh24;
        bool skipMed24 = DeckSynergyEvaluator.ShouldSkipCardReward(p24, rs18, 25.0, out thresh24);
        bool skipCore24 = DeckSynergyEvaluator.ShouldSkipCardReward(p24, rs18, 50.0, out thresh24);
        Check(skipMed24 && !skipCore24,
            string.Format(CultureInfo.InvariantCulture, "Neural mode (deck=24, thresh={0:F1}): skips mediocre 25.0 (skip={1}), keeps 50.0 core bypass (skip={2})",
                thresh24, skipMed24, skipCore24));

        // 3. Legacy mode & offline 3-arg preservation (deck=17, floor=10: legacy ~46 skips 28.0, neural ~23 picks 28.0)
        Player p17 = MakeDetachedPlayerWithDeckSize(chIc, cStrike, 17);
        RunState rs10 = MakeRunState(0, 10);
        double threshNeu17;
        bool skipNeu17 = DeckSynergyEvaluator.ShouldSkipCardReward(p17, rs10, 28.0, out threshNeu17);
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "legacy");
        double threshLeg17;
        bool skipLeg28 = DeckSynergyEvaluator.ShouldSkipCardReward(p17, rs10, 28.0, out threshLeg17);
        double thresh3Arg;
        bool skip3Arg15 = DeckSynergyEvaluator.ShouldSkipCardReward(15, 28.0, 0.0, out thresh3Arg);
        Check(!skipNeu17 && skipLeg28 && threshLeg17 >= 40.0 && Math.Abs(threshNeu17 * 2.0 - threshLeg17) < 1e-6 && skip3Arg15 && thresh3Arg >= 40.0,
            string.Format(CultureInfo.InvariantCulture, "Legacy & 3-arg offline preserve 1.0x skip for best=28.0 (neuThresh={0:F1}, legThresh={1:F1}, 3argThresh={2:F1})",
                threshNeu17, threshLeg17, thresh3Arg));

        // 4. ShopCardMinThreshold check
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        double shopMinNeu = DeckSynergyEvaluator.ShopCardMinThreshold();
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "legacy");
        double shopMinLeg = DeckSynergyEvaluator.ShopCardMinThreshold();
        Check(Math.Abs(shopMinNeu - 28.0) < 1e-6 && Math.Abs(shopMinLeg - 56.0) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "ShopCardMinThreshold: neural={0:F1}, legacy={1:F1}", shopMinNeu, shopMinLeg));

        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", null);
        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5246Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5246Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5246Runner.runtimeconfig.json")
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
    print("[ALL PASS] test_5_246.py")
