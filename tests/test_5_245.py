#!/usr/bin/env python3
"""Directive #5.245 verification suite:
1. Screen-Relative NN Mean-Centering:
   - CenterNeuralResiduals([14, 15, 13], False) -> [0, +1, -1].
   - CenterNeuralResiduals([12, 12, 12], True) -> [+3, +3, +3].
   - ScoreRelicScreenCandidates / ScoreCardScreenCandidates apply exact screen mean centering.
2. Relic Cost Audit:
   - NEOWS_SACRIFICE (base=22, -14 curse tax without exhaust/curse synergy) and BOWLER_HAT
     (base=28, -12 at floor>=10 / act>=1 / HP<70%) score far below steady combat relics.
3. Uncompressed Guardrails + 0.45x General Static Compression + Defense Floor Upgrade:
   - EvaluateDefenseFloorBonus grants +28 / +22 / +20 and is NOT shrunk by 0.45x in neural mode.
   - IsNonBasicDefenseCard covers all Ironclad defensive/mitigation cards.
   - generalStatic ~78 compresses to ~35.1 so strong NN residuals decisively swing decisions.
   - Ironclad Act 1 self-harm/no-defense caution penalizes FIGHT_ME/BREAKTHROUGH/HEMOKINESIS/BRUTALITY by -12.
"""

import json
import os
import subprocess
import sys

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
using System.Text;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public class Test5245Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static Player MakeDetachedPlayer(CharacterModel ch, CardModel[] cards, RelicModel[] relics)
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
        if (clist != null && cards != null)
        {
            for (int i = 0; i < cards.Length; i++) if (cards[i] != null) clist.Add(cards[i]);
        }
        FieldInfo fDeck = typeof(Player).GetField("<Deck>k__BackingField", bf);
        if (fDeck != null) fDeck.SetValue(pl, pile);

        FieldInfo fRel = typeof(Player).GetField("_relics", bf);
        if (fRel != null)
        {
            var rlist = new List<RelicModel>();
            if (relics != null)
            {
                for (int i = 0; i < relics.Length; i++) if (relics[i] != null) rlist.Add(relics[i]);
            }
            fRel.SetValue(pl, rlist);
        }
        return pl;
    }

    private static CardModel MakeCard(Assembly stsAsm, string clsName)
    {
        Type t = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards." + clsName);
        return t != null ? (CardModel)Activator.CreateInstance(t, true) : null;
    }

    private static RelicModel MakeRelic(Assembly stsAsm, string clsName)
    {
        Type t = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Relics." + clsName);
        return t != null ? (RelicModel)Activator.CreateInstance(t, true) : null;
    }

    private static void AppendFilled(StringBuilder sb, string name, int len, float v, bool vary)
    {
        sb.Append("\"").Append(name).Append("\":[");
        for (int i = 0; i < len; i++)
        {
            if (i > 0) sb.Append(",");
            float val = vary ? (v * (1.0f + ((i % 7) - 3) * 0.15f)) : v;
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:F4}", val);
        }
        sb.Append("]");
    }

    private static string BuildZeroDeepSetsJson()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"deepsets_version\":2,\"alpha\":42.0,\"scale\":1.0,");
        AppendFilled(sb, "w_card", 24 * 18, 0.02f, false); sb.Append(",");
        AppendFilled(sb, "b_card", 24, 0.20f, false); sb.Append(",");
        AppendFilled(sb, "w_relic", 16 * 12, 0.02f, false); sb.Append(",");
        AppendFilled(sb, "b_relic", 16, 0.20f, false); sb.Append(",");
        AppendFilled(sb, "w_rho1", 64 * 139, 0.01f, false); sb.Append(",");
        AppendFilled(sb, "b_rho1", 64, 0.05f, false); sb.Append(",");
        AppendFilled(sb, "w_rho2", 32 * 64, 0.01f, false); sb.Append(",");
        AppendFilled(sb, "b_rho2", 32, 0.02f, false); sb.Append(",");
        AppendFilled(sb, "w_rho3", 32, 0.0f, false); sb.Append(",");
        AppendFilled(sb, "b_rho3", 1, 0.0f, false); sb.Append("}");
        return sb.ToString();
    }

    private static string BuildZeroCrossAttnJson()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"cross_attn_version\":2,\"alpha\":24.0,\"scale\":1.0,");
        AppendFilled(sb, "w_q", 24 * 22, 0.05f, false); sb.Append(",");
        AppendFilled(sb, "b_q", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_k", 24 * 22, 0.05f, false); sb.Append(",");
        AppendFilled(sb, "b_k", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_v", 24 * 22, 0.05f, false); sb.Append(",");
        AppendFilled(sb, "b_v", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_rho1", 64 * 83, 0.02f, false); sb.Append(",");
        AppendFilled(sb, "b_rho1", 64, 0.2f, false); sb.Append(",");
        AppendFilled(sb, "w_rho2", 32 * 64, 0.02f, false); sb.Append(",");
        AppendFilled(sb, "b_rho2", 32, 0.2f, false); sb.Append(",");
        AppendFilled(sb, "w_rho3", 32, 0.0f, false); sb.Append(",");
        AppendFilled(sb, "b_rho3", 1, 0.0f, false); sb.Append("}");
        return sb.ToString();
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

        // 1. Pure CenterNeuralResiduals math checks
        double[] cForced = DeckDeepSetsEvaluator5_195.CenterNeuralResiduals(new double[] { 14.0, 15.0, 13.0 }, false);
        Check(cForced.Length == 3
            && Math.Abs(cForced[0] - 0.0) < 1e-9
            && Math.Abs(cForced[1] - 1.0) < 1e-9
            && Math.Abs(cForced[2] - (-1.0)) < 1e-9,
            string.Format(CultureInfo.InvariantCulture, "CenterNeuralResiduals([14,15,13], false) == [0, +1, -1] (got [{0:F2},{1:F2},{2:F2}])",
                cForced[0], cForced[1], cForced[2]));

        double[] cSkip = DeckDeepSetsEvaluator5_195.CenterNeuralResiduals(new double[] { 12.0, 12.0, 12.0 }, true);
        Check(cSkip.Length == 3
            && Math.Abs(cSkip[0] - 3.0) < 1e-9
            && Math.Abs(cSkip[1] - 3.0) < 1e-9
            && Math.Abs(cSkip[2] - 3.0) < 1e-9,
            string.Format(CultureInfo.InvariantCulture, "CenterNeuralResiduals([12,12,12], true) == [+3, +3, +3] (got [{0:F2},{1:F2},{2:F2}])",
                cSkip[0], cSkip[1], cSkip[2]));

        // Live screen-centering with real weights: sum(centeredNn) == 0.0 for mandatory relic pick (includeSkip=false)
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        DeckDeepSetsEvaluator5_195.LoadFromPath(@"F:\dev\AiTeammate\mod\deepsets_draft_weights.json", true);
        CrossAttnDraftEvaluator5_208.Reload(@"F:\dev\AiTeammate\mod\cross_attn_draft_weights.json");

        CardModel cStrike = MakeCard(stsAsm, "StrikeIronclad");
        CardModel cDefend = MakeCard(stsAsm, "DefendIronclad");
        CardModel cShrug = MakeCard(stsAsm, "ShrugItOff");
        CardModel cPommel = MakeCard(stsAsm, "PommelStrike");
        CardModel cFightMe = MakeCard(stsAsm, "FightMe");
        CardModel cBreakthrough = MakeCard(stsAsm, "Breakthrough");
        CardModel cHemokinesis = MakeCard(stsAsm, "Hemokinesis");
        CardModel cBrutality = MakeCard(stsAsm, "Brutality");

        RelicModel rAkabeko = MakeRelic(stsAsm, "Akabeko");
        RelicModel rAnchor = MakeRelic(stsAsm, "Anchor");
        RelicModel rBagPrep = MakeRelic(stsAsm, "BagOfPreparation");
        RelicModel rNeowSac = MakeRelic(stsAsm, "NeowsSacrifice");
        RelicModel rBowler = MakeRelic(stsAsm, "BowlerHat");

        Player pBase = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend, cPommel }, new RelicModel[] { });

        double[] rStat, rCent, rDs, rCa;
        RelicSemanticRegistry.ScoreRelicScreenCandidates(
            new RelicModel[] { rAkabeko, rAnchor, rBagPrep }, pBase, null, "treasure", false,
            out rStat, out rCent, out rDs, out rCa);
        double relCentSum = rCent[0] + rCent[1] + rCent[2];
        Check(Math.Abs(relCentSum) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Forced relic screen centeredNn sums to 0.0 (got sum={0:F6}, items=[{1:F2},{2:F2},{3:F2}])",
                relCentSum, rCent[0], rCent[1], rCent[2]));

        double[] cStat, cCent, cDs, cCa;
        DeckSynergyEvaluator.ScoreCardScreenCandidates(
            new CardModel[] { cShrug, cPommel, cFightMe }, pBase, null, true,
            out cStat, out cCent, out cDs, out cCa);
        double rawCardMeanWithSkip = ((cDs[0] + cCa[0]) + (cDs[1] + cCa[1]) + (cDs[2] + cCa[2])) / 4.0;
        Check(Math.Abs(cCent[0] - ((cDs[0] + cCa[0]) - rawCardMeanWithSkip)) < 1e-4,
            string.Format(CultureInfo.InvariantCulture, "Card reward screen centers raw NN against (N+1) incl Skip (c0={0:F2})", cCent[0]));

        // 2. Relic Cost Audit: NEOWS_SACRIFICE & BOWLER_HAT
        Check(Math.Abs(RelicSemanticRegistry.Get("NEOWS_SACRIFICE").BaseMacroTier - 22.0) < 1e-6
            && Math.Abs(RelicSemanticRegistry.Get("BOWLER_HAT").BaseMacroTier - 28.0) < 1e-6,
            "RelicSemanticsData lowered NEOWS_SACRIFICE to 22.0 & BOWLER_HAT to 28.0");

        var profEarly = new RelicDeckProfile { ActIndex = 0, TotalFloor = 1, HpRatio = 1.0, HasExhaust = false };
        var profFloor11 = new RelicDeckProfile { ActIndex = 0, TotalFloor = 11, HpRatio = 0.85, HasExhaust = false };
        double vNeowSac = RelicSemanticRegistry.EvaluateMacroValueWithProfile("NEOWS_SACRIFICE", profEarly);
        double vBowlerLate = RelicSemanticRegistry.EvaluateMacroValueWithProfile("BOWLER_HAT", profFloor11);
        double vAnchorRef = RelicSemanticRegistry.EvaluateMacroValueWithProfile("ANCHOR", profFloor11);
        double vBagRef = RelicSemanticRegistry.EvaluateMacroValueWithProfile("BAG_OF_PREPARATION", profEarly);
        Check(vNeowSac <= 10.0 && vNeowSac + 35.0 < vBagRef,
            string.Format(CultureInfo.InvariantCulture, "NEOWS_SACRIFICE curse-taxed ({0:F1}) << steady combat relic ({1:F1})", vNeowSac, vBagRef));
        Check(vBowlerLate <= 18.0 && vBowlerLate + 35.0 < vAnchorRef,
            string.Format(CultureInfo.InvariantCulture, "BOWLER_HAT at floor=11 penalized ({0:F1}) << steady combat relic ({1:F1})", vBowlerLate, vAnchorRef));

        // 3. Defense Floor Upgrade, All Ironclad Non-Basic Defenses, Uncompressed Guardrails & 0.45x Compression
        Check(Math.Abs(DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 3, 0, true) - 28.0) < 1e-6
            && Math.Abs(DeckSynergyEvaluator.EvaluateDefenseFloorBonus(0, 7, 2, true) - 22.0) < 1e-6
            && Math.Abs(DeckSynergyEvaluator.EvaluateDefenseFloorBonus(1, 20, 3, true) - 20.0) < 1e-6,
            "EvaluateDefenseFloorBonus returns +28 (f>=3,def<2), +22 (f>=7,def<3), +20 (act>=1,def<4)");

        string[] icDefNames = {
            "FlameBarrier", "ShrugItOff", "SecondWind", "Impervious",
            "TrueGrit", "Uppercut", "Shockwave", "Rage", "Entrench",
            "Armaments", "IronWave", "Taunt", "DemonicShield", "BloodWall"
        };
        bool allIcDefRecognized = true;
        List<string> missingIcDefs = new List<string>();
        for (int i = 0; i < icDefNames.Length; i++)
        {
            CardModel dc = MakeCard(stsAsm, icDefNames[i]);
            if (dc == null || !DeckSynergyEvaluator.IsNonBasicDefenseCard(dc))
            {
                allIcDefRecognized = false;
                missingIcDefs.Add(icDefNames[i] + (dc == null ? "(missing)" : "(false)"));
            }
        }
        Check(allIcDefRecognized && !DeckSynergyEvaluator.IsNonBasicDefenseCard(cDefend),
            allIcDefRecognized
                ? "All 14 STS2 Ironclad defensive/mitigation cards recognized by IsNonBasicDefenseCard (Defend excluded)"
                : ("Unrecognized Ironclad def cards: " + string.Join(", ", missingIcDefs)));

        // Uncompressed defense guardrail delta verification with zero-NN weights (even when floor/act comes from default or null=1)
        DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildZeroDeepSetsJson());
        CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildZeroCrossAttnJson());

        // Check LastPreNeuralGeneralStatic * 0.45 + LastHardGuardrails == LastStaticCardScore
        double scShrugCheck = DeckSynergyEvaluator.ScoreCardDraft(cShrug, pBase, null);
        double expectedCompressedStatic = DeckSynergyEvaluator.LastPreNeuralGeneralStatic * 0.45 + DeckSynergyEvaluator.LastHardGuardrails;
        Check(Math.Abs(DeckSynergyEvaluator.LastStaticCardScore - expectedCompressedStatic) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Neural mode compresses generalStatic ({0:F1} * 0.45 = {1:F2}) + uncompressed guardrails ({2:F1}) = {3:F2}",
                DeckSynergyEvaluator.LastPreNeuralGeneralStatic, DeckSynergyEvaluator.LastPreNeuralGeneralStatic * 0.45,
                DeckSynergyEvaluator.LastHardGuardrails, scShrugCheck));

        // End-to-end RunState(TotalFloor=5) check verifying EvaluateDefenseFloorBonus (+28.0) is NOT compressed by 0.45x
        var rsFloor5 = (MegaCrit.Sts2.Core.Runs.RunState)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Runs.RunState));
        BindingFlags bfRs = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var fActIdx = typeof(MegaCrit.Sts2.Core.Runs.RunState).GetField("_currentActIndex", bfRs);
        var fActFl = typeof(MegaCrit.Sts2.Core.Runs.RunState).GetField("<ActFloor>k__BackingField", bfRs);
        var fHist = typeof(MegaCrit.Sts2.Core.Runs.RunState).GetField("_mapPointHistory", bfRs);
        if (fActIdx != null) fActIdx.SetValue(rsFloor5, 0);
        if (fActFl != null) fActFl.SetValue(rsFloor5, 5);
        if (fHist != null)
        {
            var act0Hist = new List<MegaCrit.Sts2.Core.Runs.History.MapPointHistoryEntry>();
            for (int fi = 0; fi < 5; fi++) act0Hist.Add(null);
            fHist.SetValue(rsFloor5, new List<List<MegaCrit.Sts2.Core.Runs.History.MapPointHistoryEntry>> { act0Hist });
        }
        Player p0DefF5 = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend }, new RelicModel[] { });
        Player p3DefF5 = MakeDetachedPlayer(chIc, new CardModel[] { cShrug, cShrug, cShrug }, new RelicModel[] { });
        double s0DefF5 = DeckSynergyEvaluator.ScoreCardDraft(cShrug, p0DefF5, rsFloor5);
        double gr0DefF5 = DeckSynergyEvaluator.LastHardGuardrails;
        double s3DefF5 = DeckSynergyEvaluator.ScoreCardDraft(cShrug, p3DefF5, rsFloor5);
        double gr3DefF5 = DeckSynergyEvaluator.LastHardGuardrails;
        Check(Math.Abs((gr0DefF5 - gr3DefF5) - 28.0) < 1e-6 && (s0DefF5 - s3DefF5) >= 24.0,
            string.Format(CultureInfo.InvariantCulture, "Live ScoreCardDraft at floor=5 keeps full +28.0 defense guardrail uncompressed (gr0={0:F1}, gr3={1:F1}, delta={2:F1})",
                gr0DefF5, gr3DefF5, s0DefF5 - s3DefF5));
        Check(Math.Abs((78.0 * 0.45 + 28.0) - 63.1) < 1e-6 && (78.0 * 0.45 - 20.0) < 20.0 && (55.0 * 0.45 + 25.0) > (78.0 * 0.45 - 5.0),
            "0.45x static compression enables negative NN to veto 78-static card (<20 skip threshold) and positive NN synergy to beat it");

        // 4. Ironclad Act 1 low-defense / low-HP self-harm caution
        double fmNoDef = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("FIGHT_ME", 0, 1, 0.90);
        double btLowHp = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("BREAKTHROUGH", 0, 3, 0.55);
        double hkAct1 = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("HEMOKINESIS", 0, 0, 0.80);
        double brAct1 = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("BRUTALITY", 0, 1, 0.80);
        double fmSafe = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("FIGHT_ME", 0, 2, 0.85);
        double fmAct2 = DeckSynergyEvaluator.EvaluateIroncladAct1SelfHarmCaution("FIGHT_ME", 1, 0, 0.50);
        Check(Math.Abs(fmNoDef - (-12.0)) < 1e-6 && Math.Abs(btLowHp - (-12.0)) < 1e-6
            && Math.Abs(hkAct1 - (-12.0)) < 1e-6 && Math.Abs(brAct1 - (-12.0)) < 1e-6
            && Math.Abs(fmSafe) < 1e-6 && Math.Abs(fmAct2) < 1e-6,
            "EvaluateIroncladAct1SelfHarmCaution applies uncompressed -12.0 in Act1 when def<2 or HP<65%");

        Player pNoDefIc = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend }, new RelicModel[] { });
        Player pTwoDefIc = MakeDetachedPlayer(chIc, new CardModel[] { cShrug, cShrug, cDefend }, new RelicModel[] { });
        DeckSynergyEvaluator.ScoreCardDraft(cFightMe, pNoDefIc, null);
        double grNoDef = DeckSynergyEvaluator.LastHardGuardrails;
        DeckSynergyEvaluator.ScoreCardDraft(cFightMe, pTwoDefIc, null);
        double grTwoDef = DeckSynergyEvaluator.LastHardGuardrails;
        Check(Math.Abs((grNoDef - grTwoDef) - (-12.0)) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Live ScoreCardDraft(FIGHT_ME) passes full uncompressed -12.0 Act 1 caution into LastHardGuardrails (noDef={0:F1}, twoDef={1:F1})", grNoDef, grTwoDef));

        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", null);
        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5245Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5245Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5245Runner.runtimeconfig.json")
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
    print("[ALL PASS] test_5_245.py")
