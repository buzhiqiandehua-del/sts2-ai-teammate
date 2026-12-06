#!/usr/bin/env python3
"""Directive #5.269 (Pure C# Third-Party Mod Adaptive Learning Three-in-One Module):
1. Static source audit:
   - src/ModAdaptive/{ModTextSemanticScorer,CombatModCardProbe,ModAdaptiveLedger}.cs exist & C# 5 safe.
   - Offline-safe BattleTraceRecorder.SafePrint logging (no bare GD.Print / GD.PrintErr).
   - Settings flag enableModAdaptiveLearning wired in settings JSON, LoadSettings, SaveSettings, and build.ps1.
   - Hooks integrated cleanly across AiTeammateMod, ObserverMacroRecorder5_207, HextechCompatBridge,
     RelicSemantics, FlowAndRoomPatches, BattleTraceRecorder, P2DecisionEngine, Watchdog, TurnCoordinator.
2. Offline C# test harness (Test5269Runner):
   - CN/EN bilingual card & relic/rune text parsing, rich-text stripping ([gold], {Var}), cache reuse.
   - CombatModCardProbe EMA (alpha=0.35) convergence, outlier hard clamping (80/60/5/4/25), SL discard.
   - Bayesian human pairwise imitation (m=3, p0=0.333): ranking lift for picked mod card & strict cap on 100x picks.
   - Atomic JSON save/reload roundtrip, corrupted-JSON graceful recovery, Headless write suppression.
   - Strict vanilla isolation: sts2.dll CardModel/RelicModel return IsThirdPartyModEntity == false and never enter ledger.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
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


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;

public sealed class MockModCard : CardModel
{
    public MockModCard() : base(1, CardType.Skill, CardRarity.Common, TargetType.Self, true) { }
    public override string Title { get { return "[gold]Void Surge[/gold]"; } }
    public string DynamicDescription { get { return "Gain +1 Energy. [blue]Draw 2 cards.[/blue] {Var}"; } }
}

public sealed class MockModRelic : RelicModel
{
    public override RelicRarity Rarity { get { return RelicRarity.Common; } }
    public string DynamicTitle { get { return "Hextech Core"; } }
    public string Description { get { return "每回合开始获得1点能量，抽2张牌，获得2点力量"; } }
}

public static class Test5269Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static Type FindVanillaConcrete(Type baseType)
    {
        Type[] types;
        try { types = baseType.Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (t != null && !t.IsAbstract && baseType.IsAssignableFrom(t))
            {
                return t;
            }
        }
        return null;
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll(string[] args)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "aiteammate_5269_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempLedgerPath = Path.Combine(tempDir, "mod_learned_profile.json");

        bool prevEnabled = ModAdaptiveLedger.Enabled;
        string prevExplicitPath = ModAdaptiveLedger.ExplicitLedgerPathForTests;

        try
        {
            if (args != null && args.Length > 0 && args[0] == "--headless-check")
            {
                string hlPath = Path.Combine(tempDir, "headless_should_not_exist.json");
                ModAdaptiveLedger.Enabled = true;
                ModAdaptiveLedger.ExplicitLedgerPathForTests = hlPath;
                ModAdaptiveLedger.ResetForTests();
                string[] hlCands = new string[] { "MOD_A", "MOD_B" };
                ModAdaptiveLedger.RecordHumanPairwiseChoice("card", "MOD_A", "Mod A", hlCands, hlCands);
                CombatModCardProbe.ApplyObservedOutcome("MOD_HL", "Headless Card", 2.0, 12, 1, 0, 0, 0, 0.0, 0);
                bool savedInHl = ModAdaptiveLedger.FlushIfDirty("test-headless", true);
                Check(HeadlessClimbRuntime.IsHeadlessActive && !savedInHl && !File.Exists(hlPath),
                    "HeadlessClimbRuntime.IsHeadlessActive strictly prevents disk ledger writes");
                Console.WriteLine("C# Headless Summary: pass=" + _pass + " fail=" + _fail);
                return _fail == 0 ? 0 : 1;
            }

            ModAdaptiveLedger.Enabled = true;
            ModAdaptiveLedger.ExplicitLedgerPathForTests = tempLedgerPath;
            ModTextSemanticScorer.ClearCachesForTests();
            ModAdaptiveLedger.ResetForTests();

            // 1. Bilingual text parsing, rich-text stripping & memory caching
            string stripped = ModTextSemanticScorer.StripRichTextTags("[gold]获得 1 点能量[/gold]，{Damage:diff()} [blue]抽2张牌[/blue]");
            Check(!stripped.Contains("[gold]") && !stripped.Contains("[blue]") && !stripped.Contains("{Damage"),
                "StripRichTextTags removes BBCode tags and {Var} placeholders cleanly");

            double blankCard = ModTextSemanticScorer.ScoreCardText("Plain Strike", "Deal 6 damage.", 1);
            double highCnCard = ModTextSemanticScorer.ScoreCardText("奥术涌动", "获得1点能量，抽2张牌，获得2点力量，对所有敌人造成伤害。", 1);
            double highEnCard = ModTextSemanticScorer.ScoreCardText("Temporal Engine", "At the start of each turn, gain +1 Energy and draw 2 cards. Innate.", 1);
            double curseSelfHpCard = ModTextSemanticScorer.ScoreCardText("Pact of Ruin", "Cannot gain block. Lose 5 HP. Add a Curse to your deck.", 2);
            double curseCnCard = ModTextSemanticScorer.ScoreCardText("禁忌代价", "无法获得格挡，失去6点生命，向牌库加入1张诅咒。", 2);

            double blankRelic = ModTextSemanticScorer.ScoreRelicOrRuneText("Plain Pebble", "Does nothing.");
            double highRelic = ModTextSemanticScorer.ScoreRelicOrRuneText("Hex Prism", "Every turn gain 1 energy and +2 strength. Retain.");
            double negRelic = ModTextSemanticScorer.ScoreRelicOrRuneText("Cursed Idol", "Cannot draw cards. Add a Curse.");

            Check(highCnCard > blankCard + 12.0 && highEnCard > blankCard + 12.0
                && curseSelfHpCard < blankCard - 10.0 && curseCnCard < blankCard - 10.0
                && highCnCard <= ModTextSemanticScorer.CardMaxScore && curseSelfHpCard >= ModTextSemanticScorer.CardMinScore,
                "Bilingual card scoring rewards energy/draw/strength/AOE and penalizes curse/self-HP/restrictions within bounds");

            Check(highRelic > blankRelic + 12.0 && negRelic < blankRelic - 10.0
                && highRelic <= ModTextSemanticScorer.RelicMaxScore && negRelic >= ModTextSemanticScorer.RelicMinScore,
                "Bilingual relic/rune scoring separates high-value hexes from curse/penalty traps within bounds");

            MockModCard modCard = (MockModCard)FormatterServices.GetUninitializedObject(typeof(MockModCard));
            MockModRelic modRelic = (MockModRelic)FormatterServices.GetUninitializedObject(typeof(MockModRelic));
            string extTitle, extDesc;
            bool extracted = ModTextSemanticScorer.TryExtractLocalizedText(modRelic, out extTitle, out extDesc);
            double cachedCard1 = ModTextSemanticScorer.GetOrComputeCardScore(modCard);
            double cachedCard2 = ModTextSemanticScorer.GetOrComputeCardScore(modCard);
            double cachedRelic1 = ModTextSemanticScorer.GetOrComputeRelicOrRuneScore(modRelic);
            Check(extracted && extTitle == "Hextech Core" && extDesc.Contains("获得1点能量")
                && Math.Abs(cachedCard1 - cachedCard2) < 1e-6 && cachedCard1 > 15.0 && cachedRelic1 > 20.0
                && ModTextSemanticScorer.CachedCardCountForTests == 1 && ModTextSemanticScorer.CachedRelicCountForTests == 1,
                "TryExtractLocalizedText handles mock mod card/relic & populates process-level cache once");

            // 2. CombatModCardProbe: EMA (alpha=0.35), clamping, SL discard
            ModAdaptiveLedger.ResetForTests();
            CombatModCardProbe.ApplyObservedOutcome("MOD_PULSE_BEAM", "Pulse Beam", 5.0, 10, 1, 0, 0, 0, 0.0, 0);
            CombatModCardProbe.ApplyObservedOutcome("MOD_PULSE_BEAM", "Pulse Beam", 5.0, 30, 2, 0, 0, 0, 0.0, 0);
            CombatModCardProbe.ApplyObservedOutcome("MOD_PULSE_BEAM", "Pulse Beam", 5.0, 30, 2, 0, 0, 0, 0.0, 0);
            ModAdaptiveEntry emaEntry;
            bool hasEma = ModAdaptiveLedger.TryGetEntry("card", "MOD_PULSE_BEAM", out emaEntry);
            // Step1: 10.0; Step2: 10 + 0.35*(30-10) = 17.0; Step3: 17 + 0.35*(30-17) = 21.55
            Check(hasEma && emaEntry.ObservedPlayCount == 3
                && Math.Abs(emaEntry.EmaDamage - 21.55) < 0.01
                && CombatModCardProbe.IsProxyAoeCard("MOD_PULSE_BEAM"),
                "CombatModCardProbe EMA (alpha=0.35) converges accurately across 3 plays & detects AOE");

            CombatModCardProbe.ApplyObservedOutcome("MOD_OUTLIER", "Outlier Card", 0.0, 999, 4, 500, 20, 10, 80.0, 100);
            ModAdaptiveEntry clampEntry;
            bool hasClamp = ModAdaptiveLedger.TryGetEntry("card", "MOD_OUTLIER", out clampEntry);
            Check(hasClamp
                && Math.Abs(clampEntry.EmaDamage - 80.0) < 0.01
                && Math.Abs(clampEntry.EmaBlock - 60.0) < 0.01
                && Math.Abs(clampEntry.EmaDraw - 5.0) < 0.01
                && Math.Abs(clampEntry.EmaEnergy - 4.0) < 0.01
                && Math.Abs(clampEntry.EmaSelfHpLost - 25.0) < 0.01,
                "CombatModCardProbe hard-clamps extreme outliers (999->80 dmg, 500->60 blk, 20->5 draw, 10->4 energy, 100->25 selfHP)");

            CombatModCardProbe.InjectPendingForTests(2UL, "MOD_PENDING_SL", ReloadGenerationWatchdog5_262.CombatGen, 1);
            Check(CombatModCardProbe.PendingCountForTests == 1, "Pending probe registered before SL reload");
            ReloadGenerationWatchdog5_262.ForceBumpForLocalReload("test-5269-sl", true);
            Check(CombatModCardProbe.PendingCountForTests == 0,
                "ForceBumpForLocalReload discards unclosed probes without polluting ledger");

            // 3. Pairwise human imitation + Bayesian smoothing + clamping
            ModAdaptiveLedger.ResetForTests();
            ModAdaptiveLedger.SetColdStartScoreForId("card", "MOD_A", "Mod A", 10.0);
            ModAdaptiveLedger.SetColdStartScoreForId("card", "MOD_B", "Mod B", 10.0);
            ModAdaptiveLedger.SetColdStartScoreForId("card", "MOD_C", "Mod C", 10.0);
            string[] cands = new string[] { "MOD_A", "MOD_B", "MOD_C" };
            string[] names = new string[] { "Mod A", "Mod B", "Mod C" };
            ModAdaptiveLedger.RecordHumanPairwiseChoice("card", "MOD_A", "Mod A", cands, names);
            ModAdaptiveLedger.RecordHumanPairwiseChoice("card", "MOD_A", "Mod A", cands, names);

            double sA = ModAdaptiveLedger.GetAdaptiveScoreById("card", "MOD_A", 10.0);
            double sB = ModAdaptiveLedger.GetAdaptiveScoreById("card", "MOD_B", 10.0);
            double sC = ModAdaptiveLedger.GetAdaptiveScoreById("card", "MOD_C", 10.0);
            Check(sA > 10.0 && sB < 10.0 && Math.Abs(sB - sC) < 1e-6,
                "Picking MOD_A 2x out of [A,B,C] lifts MOD_A score & slightly lowers B/C equally");

            for (int k = 0; k < 100; k++)
            {
                ModAdaptiveLedger.RecordHumanPairwiseChoice("card", "MOD_A", "Mod A", cands, names);
            }
            ModAdaptiveEntry cappedEntry;
            ModAdaptiveLedger.TryGetEntry("card", "MOD_A", out cappedEntry);
            double cappedBonus = ModAdaptiveLedger.ComputeHumanImitationBonus(cappedEntry.HumanPicked, cappedEntry.HumanSeen);
            Check(cappedBonus <= 18.0 + 1e-6 && cappedEntry.FinalBonus <= 22.0 + 1e-6,
                "100 consecutive human picks remain strictly clamped (HumanImitationBonus <= 18.0, FinalBonus <= 22.0)");

            // 4. Atomic JSON save -> reload roundtrip + corrupt JSON recovery + Headless block
            bool flushed = ModAdaptiveLedger.FlushIfDirty("test-save", true);
            Check(flushed && File.Exists(tempLedgerPath), "FlushIfDirty writes human-readable ledger JSON atomically");

            string savedRaw = File.ReadAllText(tempLedgerPath);
            Check(savedRaw.Contains("\"MOD_A\"") && savedRaw.Contains("\"humanPicked\"") && savedRaw.Contains("\"cards\""),
                "Persisted JSON contains human-readable keys and MOD_A counts");

            int pickedBeforeReload = cappedEntry.HumanPicked;
            ModAdaptiveLedger.ResetForTests();
            bool reloaded = ModAdaptiveLedger.LoadFromDisk();
            ModAdaptiveEntry reloadedEntry;
            bool gotReloaded = ModAdaptiveLedger.TryGetEntry("card", "MOD_A", out reloadedEntry);
            Check(reloaded && gotReloaded && reloadedEntry.HumanPicked == pickedBeforeReload
                && Math.Abs(reloadedEntry.ColdStartScore - 10.0) < 1e-4,
                "Ledger reload restores exact counts and coldStartScore");

            File.WriteAllText(tempLedgerPath, "{CORRUPTED_JSON_DATA!!!");
            bool corruptLoaded = ModAdaptiveLedger.LoadFromDisk();
            Check(!corruptLoaded && ModAdaptiveLedger.CardCount == 0 && ModAdaptiveLedger.RelicCount == 0,
                "Corrupted JSON rebuilds empty ledger gracefully without throwing");

            // 5. Vanilla entity isolation
            ModAdaptiveLedger.ExplicitLedgerPathForTests = tempLedgerPath;
            ModAdaptiveLedger.ResetForTests();
            Type vanillaCardType = FindVanillaConcrete(typeof(CardModel));
            Type vanillaRelicType = FindVanillaConcrete(typeof(RelicModel));
            CardModel vCard = vanillaCardType != null ? (CardModel)FormatterServices.GetUninitializedObject(vanillaCardType) : null;
            RelicModel vRelic = vanillaRelicType != null ? (RelicModel)FormatterServices.GetUninitializedObject(vanillaRelicType) : null;

            bool modFlagCard = ModTextSemanticScorer.IsThirdPartyModEntity(vCard);
            bool modFlagRelic = ModTextSemanticScorer.IsThirdPartyModEntity(vRelic);
            bool modFlagCustom = ModTextSemanticScorer.IsThirdPartyModEntity(modCard);
            double vCardScore = ModAdaptiveLedger.ScoreModCard(vCard);
            double vRelicScore = ModAdaptiveLedger.ScoreModRelicOrRune(vRelic);
            double vProxyUtil = CombatModCardProbe.GetProxyUtilityBonus(vCard);
            ModAdaptiveLedger.RecordHumanPairwiseModelChoice("card", vCard, new AbstractModel[] { vCard });

            Check(!modFlagCard && !modFlagRelic && modFlagCustom
                && Math.Abs(vCardScore) < 1e-6 && Math.Abs(vRelicScore) < 1e-6 && Math.Abs(vProxyUtil) < 1e-6
                && ModAdaptiveLedger.CardCount == 0 && ModAdaptiveLedger.RelicCount == 0,
                "Vanilla sts2.dll entities return IsThirdPartyModEntity=false and never pollute ModAdaptiveLedger");

            Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
            return _fail == 0 ? 0 : 1;
        }
        finally
        {
            ModAdaptiveLedger.ExplicitLedgerPathForTests = prevExplicitPath;
            ModAdaptiveLedger.Enabled = prevEnabled;
            ModAdaptiveLedger.ResetForTests();
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
            catch { }
        }
    }
}
"""


def strip_comments_and_strings(cs: str) -> str:
    no_comments = re.sub(r"//.*", "", cs)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


def main() -> int:
    mod_dir = REPO / "src" / "ModAdaptive"
    mod_files = [
        mod_dir / "ModTextSemanticScorer.cs",
        mod_dir / "CombatModCardProbe.cs",
        mod_dir / "ModAdaptiveLedger.cs",
    ]
    for p in mod_files:
        check(p.exists(), f"{p.relative_to(REPO)} exists")
        txt = p.read_text(encoding="utf-8")
        code = strip_comments_and_strings(txt)
        check("GD.Print(" not in code and "GD.PrintErr(" not in code,
              f"{p.name} uses BattleTraceRecorder.SafePrint without bare GD.Print")
        for tok in ("?.", "?[", "nameof(", "out var ", "out _", "$\""):
            check(tok not in code, f"{p.name} C# 5 safe (no '{tok}')")

    # Wiring checks
    settings_json = json.loads((REPO / "mod" / "aiteammate_settings.json").read_text(encoding="utf-8"))
    check(settings_json.get("enableModAdaptiveLearning") is True,
          "mod/aiteammate_settings.json enables enableModAdaptiveLearning=true")

    build_ps1 = (REPO / "build.ps1").read_text(encoding="utf-8", errors="replace")
    for fname in ("ModTextSemanticScorer.cs", "CombatModCardProbe.cs", "ModAdaptiveLedger.cs"):
        check(fname in build_ps1, f"build.ps1 includes {fname}")

    ai_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8", errors="replace")
    check("enableModAdaptiveLearning" in ai_mod and "CombatModCardProbe.BeginPlayProbe" in ai_mod
          and "CombatModCardProbe.CompletePlayProbe" in ai_mod,
          "AiTeammateMod.cs wires enableModAdaptiveLearning and combat Begin/Complete probe hooks")

    obs_cs = (REPO / "src" / "ObserverMacroRecorder5_207.cs").read_text(encoding="utf-8", errors="replace")
    check("ModAdaptiveLedger.RecordHumanPairwiseModelChoice" in obs_cs and "ModAdaptiveLedger.FlushIfDirty" in obs_cs,
          "ObserverMacroRecorder5_207.cs records human card/relic choices & flushes ledger on run end")

    hex_cs = (REPO / "src" / "HextechCompatBridge.cs").read_text(encoding="utf-8", errors="replace")
    check("CreateRuneChoiceResultPostfix" in hex_cs and "ModAdaptiveLedger.ScoreModRelicOrRune" in hex_cs,
          "HextechCompatBridge.cs hooks human Hextech picks & consumes ScoreModRelicOrRune")

    rel_cs = (REPO / "src" / "RelicSemantics.cs").read_text(encoding="utf-8", errors="replace")
    check("!IsRegistered(rid) && ModTextSemanticScorer.IsThirdPartyModEntity(rm)" in rel_cs,
          "RelicSemantics.cs injects ModAdaptiveLedger only for unregistered 3rd-party relics")

    flow_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")
    check("enableModAdaptiveLearning" in flow_cs and "ModAdaptiveLedger.ScoreModCard" in flow_cs
          and "ModAdaptiveLedger.FlushIfDirty" in flow_cs,
          "FlowAndRoomPatches.cs saves setting, scores 3rd-party reward cards, and flushes on room enter")

    btr_cs = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8", errors="replace")
    p2_cs = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8", errors="replace")
    check("CombatModCardProbe.GetProxyDamage" in btr_cs and "CombatModCardProbe.GetProxyBlock" in btr_cs
          and "CombatModCardProbe.GetProxyUtilityBonus" in btr_cs and "CombatModCardProbe.GetProxyUtilityBonus" in p2_cs,
          "BattleTraceRecorder & P2DecisionEngine consume CombatModCardProbe proxy damage/block/utility")

    wd_cs = (REPO / "src" / "ReloadGenerationWatchdog5_262.cs").read_text(encoding="utf-8", errors="replace")
    tc_cs = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8", errors="replace")
    check("CombatModCardProbe.DiscardPending" in wd_cs and "ModAdaptiveLedger.RecordCombatOutcomeForRun" in tc_cs,
          "ReloadGenerationWatchdog5_262 & TurnCoordinator discard pending probes and commit combat outcomes")

    # Compile & run C# offline unit harness
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5269Runner.cs"
    exe_path = scratch_bin / "Test5269Runner.exe"
    rc_path = scratch_bin / "Test5269Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Extensions.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    hl_env = os.environ.copy()
    hl_env["AITEAMMATE_HEADLESS"] = "1"
    proc_hl = subprocess.run([DOTNET, "exec", str(exe_path), "--headless-check"], env=hl_env, check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0 and proc_hl.returncode == 0,
          f"C# Test5269Runner exited rc={proc.returncode}, headless-check rc={proc_hl.returncode}")

    print(f"\n[test_5_269_mod_adaptive] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
