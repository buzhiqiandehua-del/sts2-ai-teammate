#!/usr/bin/env python3
"""Directive v1.6.0-routeA-pr3-macro offline verification suite.

Covers all 4 PR-A3 macro residual & bugfix items:
1. 4P draft anti-inflation (ComputeCoopSkipInflationBiasPure), scaling multiplier bonus + cap,
   FOOL Sadness polluter guard (ComputeCoopFoolDraftGuardPure) & support bonus cap, and 1P zero-drift.
2. 4P shop active card removal (ComputeCoopShopRemovalLogitBonusPure), Act 2/3 Boss potion boost
   (ComputeCoopShopBossPotionLogitBonusPure), and 5-arg FlowCoordinator.EvaluateShopPotionScore
   fixing the constant negative offset while preserving the 1-arg signature.
3. 4P campfire low-HP heal floor (ShouldForceCoopRestHealPure) without overriding REST:MEND,
   QuestSemantics fallback threshold alignment (Act 1 0.65/0.75, Act 2+ 0.70/0.80), and
   LocalDuoHost.SelectBestRestSiteOptionFromMeta P1 Players[1] bugfix.
4. 4P Smith upgrade -1 Energy / scaling diff bonus (ComputeCoopSmithUpgradeDiffBonusPure) keeping
   STRIKE/DEFEND negative, plus verified FOOL tokens in BattleTraceRecorder.highValueUpgrades.
5. 3-way AiTeammate.dll SHA-256 sync & C# 5 static hygiene check on modified code.
"""

from __future__ import annotations

import hashlib
import json
import re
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


def strip_comments_and_strings(cs: str) -> str:
    no_comments = re.sub(r"//.*", "", cs)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Runs;

public static class TestV160RouteAPr3MacroRunner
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
        Type t = typeof(TestV160RouteAPr3MacroRunner).Assembly.GetType("RunnerBody");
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

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetMember(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    static PotionModel MakePotion<T>(string entry) where T : PotionModel
    {
        T p;
        try { p = (T)Activator.CreateInstance(typeof(T), true); }
        catch { p = Uninit<T>(); }
        ModelId mid = new ModelId("POTION", entry);
        SetMember(p, "<Id>k__BackingField", mid);
        SetMember(p, "Id", mid);
        return p;
    }

    public static int RunAll()
    {
        // === Mod 1: 4P Draft Anti-Inflation, Scaling Cap, FOOL Protection ===
        Check(Near(AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(16, 0, 1.5), 0.0),
            "M1 Act1 deck<=16 skip bias == 0");
        double skipAct1_20 = AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(20, 0, 1.5);
        Check(Near(skipAct1_20, 4 * 0.24 * 1.5),
            "M1 Act1 deck=20 skip bias == 1.44 (got " + skipAct1_20 + ")");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(20, 1, 1.0), 0.0),
            "M1 Act2 deck<=20 skip bias == 0");
        double skipAct2_25 = AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(25, 1, 1.0);
        Check(Near(skipAct2_25, 5 * 0.24),
            "M1 Act2 deck=25 skip bias == 1.20 (got " + skipAct2_25 + ")");
        Check(Near(AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(24, 2, 1.0), 0.0),
            "M1 Act3 deck<=24 skip bias == 0");
        double skipAct3_40 = AlphaDefectMacroEngine.ComputeCoopSkipInflationBiasPure(40, 2, 2.0);
        Check(Near(skipAct3_40, 2.4 * 2.0),
            "M1 Act3 deck=40 skip bias capped at 2.4*scale (got " + skipAct3_40 + ")");

        // FOOL Sadness polluter protection
        double foolPolluterNoConv = AlphaDefectMacroEngine.ComputeCoopFoolDraftGuardPure("MOURNING_BLOW", false, 2.0);
        double foolDualNoConv = AlphaDefectMacroEngine.ComputeCoopFoolDraftGuardPure("BRIGHTEN_UP", false, 2.0);
        double foolPolluterWithConv = AlphaDefectMacroEngine.ComputeCoopFoolDraftGuardPure("MOURNING_BLOW", true, 2.0);
        double foolClean = AlphaDefectMacroEngine.ComputeCoopFoolDraftGuardPure("HEAVY_SHOT", false, 2.0);
        Check(Near(foolPolluterNoConv, -3.0) && Near(foolDualNoConv, -1.8)
            && Near(foolPolluterWithConv, 0.0) && Near(foolClean, 0.0),
            "M1 FOOL Sadness polluters penalized without converter and neutral with converter");

        double foolSupCap1 = AlphaDefectMacroEngine.ComputeCoopFoolSupportBonusCapPure(4.0, 2.5, 0);
        double foolSupCap2 = AlphaDefectMacroEngine.ComputeCoopFoolSupportBonusCapPure(4.0, 2.5, 1);
        Check(Near(foolSupCap1, 0.85 * 2.5) && Near(foolSupCap2, 0.0),
            "M1 FOOL co-op support bonus capped for 1st copy and zeroed for duplicates");

        // === Mod 2: 4P Shop Removal, Act 2/3 Boss Potions, EvaluateShopPotionScore overload ===
        double remCurse = AlphaDefectMacroEngine.ComputeCoopShopRemovalLogitBonusPure(14, true, 4, 1.5);
        double remThick = AlphaDefectMacroEngine.ComputeCoopShopRemovalLogitBonusPure(22, false, 6, 1.0);
        double remThin = AlphaDefectMacroEngine.ComputeCoopShopRemovalLogitBonusPure(15, false, 6, 1.0);
        double remFewBasics = AlphaDefectMacroEngine.ComputeCoopShopRemovalLogitBonusPure(22, false, 4, 1.0);
        Check(Near(remCurse, 1.80 * 1.5) && remThick > 1.40 && Near(remThin, 0.0) && Near(remFewBasics, 0.0),
            "M2 Shop removal boosts curse (+1.8*scale) and thick deck with >=5 basics");

        double potAct1 = AlphaDefectMacroEngine.ComputeCoopShopBossPotionLogitBonusPure("GHOST_IN_A_JAR", 0, true, 1.5);
        double potFullSlot = AlphaDefectMacroEngine.ComputeCoopShopBossPotionLogitBonusPure("GHOST_IN_A_JAR", 1, false, 1.5);
        double potTopAct2 = AlphaDefectMacroEngine.ComputeCoopShopBossPotionLogitBonusPure("STRENGTH_POTION", 1, true, 1.5);
        double potMidAct3 = AlphaDefectMacroEngine.ComputeCoopShopBossPotionLogitBonusPure("BLOCK_POTION", 2, true, 1.5);
        Check(Near(potAct1, 0.0) && Near(potFullSlot, 0.0)
            && Near(potTopAct2, 1.20 * 1.5) && Near(potMidAct3, 0.75 * 1.5),
            "M2 Shop Boss potion bonus active only in Act 2/3 with open slots");

        // EvaluateShopPotionScore 5-arg overload eliminates negative -50 offset vs 1-arg
        PotionModel pStr = MakePotion<StrengthPotion>("STRENGTH_POTION");
        PotionModel pDex = MakePotion<DexterityPotion>("DEXTERITY_POTION");
        PotionModel pBlk = MakePotion<BlockPotion>("BLOCK_POTION");
        PotionModel pBld = MakePotion<BloodPotion>("BLOOD_POTION");
        PotionModel pHoi = MakePotion<HeartOfIron>("HEART_OF_IRON");
        double sStr1 = FlowCoordinator.EvaluateShopPotionScore(pStr);
        double sBlk1 = FlowCoordinator.EvaluateShopPotionScore(pBlk);
        double sStr5 = FlowCoordinator.EvaluateShopPotionScore(pStr, 1, true, 4, 0.70);
        double sDex5 = FlowCoordinator.EvaluateShopPotionScore(pDex, 1, true, 4, 0.70);
        double sHoi5 = FlowCoordinator.EvaluateShopPotionScore(pHoi, 1, true, 4, 0.70);
        double sBlk5 = FlowCoordinator.EvaluateShopPotionScore(pBlk, 2, true, 4, 0.55);
        double sBld5 = FlowCoordinator.EvaluateShopPotionScore(pBld, 1, false, 4, 0.50);
        Check(sStr5 > sStr1 + 20.0 && sBlk5 > sBlk1 + 20.0
            && sStr5 >= 75.0 && sDex5 >= 75.0 && sHoi5 >= 75.0 && sBlk5 >= 56.0 && sBld5 >= 56.0,
            "M2 EvaluateShopPotionScore 5-arg fixes -50 offset (str1=" + sStr1 + " str5=" + sStr5
            + " dex5=" + sDex5 + " hoi5=" + sHoi5 + " blk1=" + sBlk1 + " blk5=" + sBlk5 + " bld5=" + sBld5 + ")");

        // === Mod 3: 4P Campfire Low-HP Heal Floor & Fallback Alignment ===
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.44, 0, false, false),
            "M3 Normal <45% triggers force heal");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.45, 0, false, false),
            "M3 Normal ==45% does not trigger force heal");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.59, 1, true, false),
            "M3 BeforeBoss <60% triggers force heal");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.60, 1, true, false),
            "M3 BeforeBoss ==60% does not trigger force heal");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.49, 1, false, true),
            "M3 Low-sustain (REGENT/FOOL) Normal <50% triggers force heal");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.50, 1, false, true),
            "M3 Low-sustain Normal ==50% does not trigger force heal");
        Check(AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.64, 2, true, true),
            "M3 Low-sustain BeforeBoss <65% triggers force heal");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.65, 2, true, true),
            "M3 Low-sustain BeforeBoss ==65% does not trigger force heal");
        Check(!AlphaDefectMacroEngine.ShouldForceCoopRestHealPure(0.70, 2, true, true),
            "M3 Self HP>=70% (REST:MEND zone) never triggers force heal");

        // QuestSemantics fallback alignment with ShouldBlockRestHealForSmith
        RestSiteState qs = new RestSiteState { TeammateExists = true };
        double qAct1Mid60Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.60, 0.90, 4, 10.0, false, 48, 0, 32, 24, true);
        double qAct1Mid66Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.66, 0.90, 4, 10.0, false, 53, 0, 27, 24, true);
        double qAct2Boss75Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.75, 0.90, 4, 10.0, true, 60, 1, 20, 24, true);
        double qAct2Boss81Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.81, 0.90, 4, 10.0, true, 65, 1, 15, 24, true);
        double qSmithPlain = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", qs, 0.60, 0.90, 4, 10.0, false, 48, 0, 32, 24, true);
        Check(qAct1Mid60Heal > qSmithPlain && qAct1Mid66Heal < qSmithPlain
            && qAct2Boss75Heal > qSmithPlain && qAct2Boss81Heal < qSmithPlain,
            "M3 QuestSemantics fallback aligned with Act1 0.65/0.75 & Act2+ 0.70/0.80");

        // === Mod 4: 4P Smith Upgrade -1 Energy & Scaling Diff Bonus ===
        double smCostDown = AlphaDefectMacroEngine.ComputeCoopSmithUpgradeDiffBonusPure(1, 34.0, false, false, 1.5);
        double smCostAndScale = AlphaDefectMacroEngine.ComputeCoopSmithUpgradeDiffBonusPure(1, 34.0, true, false, 1.5);
        double smBasic = AlphaDefectMacroEngine.ComputeCoopSmithUpgradeDiffBonusPure(1, 34.0, false, true, 1.5);
        Check(Near(smCostDown, 0.60 * 1.5) && Near(smCostAndScale, 0.85 * 1.5) && Near(smBasic, 0.0),
            "M4 Smith diff bonus rewards -1 Energy (+0.60*scale) & scaling (+0.25*scale), zero for basics");

        Console.WriteLine("CS_SUMMARY pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. 3-way DLL SHA-256 sync check
    for p in (REPO_DLL, SCRATCH_DLL, GAME_DLL):
        check(p.exists(), f"DLL exists: {p}")
    if REPO_DLL.exists() and SCRATCH_DLL.exists() and GAME_DLL.exists():
        h1, h2, h3 = sha256_file(REPO_DLL), sha256_file(SCRATCH_DLL), sha256_file(GAME_DLL)
        check(h1 == h2 == h3, f"3 DLL SHA-256 match ({h1[:16]}...)")

    # 2. Static source checks
    eng_cs = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs").read_text(encoding="utf-8")
    flow_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    qs_cs = (REPO / "src" / "QuestSemantics.cs").read_text(encoding="utf-8")
    ldh_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    btr_cs = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")

    # 1P isolation checks
    check("if (isCoopDraft)" in eng_cs and "ComputeCoopSkipInflationBiasPure(" in eng_cs,
          "AlphaDefectMacroEngine guards draft anti-inflation & FOOL guard under isCoopDraft")
    check("if (isCoopShop && affordableOrig.Count > 0" in eng_cs
          and "ComputeCoopShopRemovalLogitBonusPure(" in eng_cs
          and "ComputeCoopShopBossPotionLogitBonusPure(" in eng_cs,
          "AlphaDefectMacroEngine guards shop removal & Boss potion under isCoopShop")
    check("bool forceCoopHeal = isCoopParty" in eng_cs and "ShouldForceCoopRestHealPure(" in eng_cs,
          "AlphaDefectMacroEngine guards rest low-HP floor under isCoopParty")
    check("ComputeCoopSmithUpgradeDiffBonusPure(" in eng_cs and "CardUpgradeDiffEvaluator.UpgradeQualityScore(" in eng_cs,
          "AlphaDefectMacroEngine wires CardUpgradeDiffEvaluator under isCoopSmith")

    # REST:MEND priority order check
    mend_pos = eng_cs.find("if (mendOptIdx >= 0)")
    force_pos = eng_cs.find("bool forceCoopHeal = isCoopParty")
    check(0 < mend_pos < force_pos,
          "REST:MEND check precedes forceCoopHeal in EvaluateRestSite")

    # LocalDuoHost SelectBestRestSiteOptionFromMeta bugfix check
    meta_idx = ldh_cs.find("public static int SelectBestRestSiteOptionFromMeta(")
    meta_slice = ldh_cs[meta_idx:meta_idx + 2800] if meta_idx >= 0 else ""
    check("restRs.Players[1]" not in meta_slice and "p2Rest" not in meta_slice
          and "FlowCoordinator.GetPlayer1()" in meta_slice,
          "LocalDuoHost.SelectBestRestSiteOptionFromMeta uses P1 instead of Players[1]")

    # FlowAndRoomPatches 1-arg signature preserved + 5-arg added
    check("public static double EvaluateShopPotionScore(PotionModel potion)" in flow_cs
          and "public static double EvaluateShopPotionScore(PotionModel potion, int actIndex, bool isBeforeBoss, int partySize, double selfHpRatio)" in flow_cs,
          "FlowAndRoomPatches preserves 1-arg EvaluateShopPotionScore and adds 5-arg overload")

    # BattleTraceRecorder FOOL verified tokens
    for tok in ("SONG_PATH", "VIOLENT_CHORD", "LULLABY", "SERRATED_ARROWS", "COVERING_FIRE", "ECSTASY", "MYTHIC_FORM"):
        check(f'"{tok}"' in btr_cs, f"BattleTraceRecorder highValueUpgrades contains verified FOOL token {tok}")

    # C# 5 static syntax check on AlphaDefectMacroEngine.cs
    eng_code = strip_comments_and_strings(eng_cs)
    for bad in ("?.", "?[", "??=", "nameof(", "out var ", "out _", '$"'):
        check(bad not in eng_code, f"AlphaDefectMacroEngine.cs C# 5 safe (no '{bad}')")

    # 3. Compile & run C# offline test harness (net10.0 via dotnet exec)
    with tempfile.TemporaryDirectory(prefix="test_v160_routeA_pr3_") as td:
        td_path = Path(td)
        cs_file = td_path / "TestV160RouteAPr3MacroRunner.cs"
        exe_file = td_path / "TestV160RouteAPr3MacroRunner.exe"
        rc_file = td_path / "TestV160RouteAPr3MacroRunner.runtimeconfig.json"
        cs_file.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd_csc = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_file}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd_csc.append(f"/r:{rp}")
        cmd_csc.append(str(cs_file))

        r_csc = subprocess.run(cmd_csc, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(r_csc.returncode == 0, "C# harness compiles cleanly")
        if r_csc.returncode != 0:
            print(r_csc.stdout)
            print(r_csc.stderr, file=sys.stderr)
        else:
            rc_file.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                    "additionalProbingPaths": [str(STS2_DIR)],
                }
            }), encoding="utf-8")
            r_run = subprocess.run(
                [DOTNET, "exec", str(exe_file), str(REPO_DLL.parent), str(STS2_DIR)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            print(r_run.stdout.rstrip())
            if r_run.stderr.strip():
                print(r_run.stderr.rstrip(), file=sys.stderr)
            check(r_run.returncode == 0, f"C# harness exited 0 (code={r_run.returncode})")

    print(f"\nSUMMARY: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
