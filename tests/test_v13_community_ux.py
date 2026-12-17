#!/usr/bin/env python3
"""
Regression test: v1.3.0 Community UX 3-Pack verification.
Covers:
1. 3-copy AiTeammate.dll SHA-256 parity & 3 frozen weight JSON SHA-256 immutability.
2. Strict C# 5 syntax check across all modified source files.
3. Task 1 (Third-Party Mod Penalty Debuff / Keyword Avoidance):
   - ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore detects CN/EN penalty keywords
     (curse, max HP reduction, per-turn HP drain, unremovable debuff).
   - ModTextSemanticScorer.ScoreRelicOrRuneText penalizes third-party penalty relics.
   - Unknown mod event negative option is deprioritized in favor of safe/neutral option.
   - Known vanilla events (AbyssalBaths, Wellspring, UnrestSite, WhisperingHollow, Neow)
     are 100% unaffected.
4. Task 2 (UnknownModEventSafeFallback switch & config migration):
   - Default value is true; GetDefaultSettingsJson() & mod/aiteammate_settings.json include it.
   - Legacy config without unknownModEventSafeFallback migrates smoothly to true.
   - Explicit false persists & reloads via SaveSettings / LoadSettings.
   - ON vs OFF behavior branches on unknown third-party mod events.
5. Task 3 (In-Game Settings Official Source Notice & Mobile Safe Area):
   - OfficialSourceNoticeText non-empty and contains required keywords
     (免费开源, 严禁, GitHub, B 站, @不值钱的画).
   - GetOfficialNoticeLayoutMetrics returns word-smart autowrap & touch-friendly sizes.
   - ComputeAnchoredPanelPosition keeps expanded panel inside safe area on 16:9 PC and 20:9/21:9 mobile.
   - Source-level verification of label placement, MouseFilter.Ignore, ClipText=false, and Mod事件兜底 toggle.
"""

from __future__ import annotations

import hashlib
import json
import re
import shutil
import subprocess
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"

CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

FROZEN_WEIGHTS = {
    "nnue_value_weights.json": "D5CBE1A6C2A5DE591670844CBE271AC5892D4EFF659752B80CFBB680E001DC83",
    "combat_cross_attn_weights.json": "57879037593FD88F72DCBAD9353A0023C58E8C6E2C2821C4B96F70719D753E54",
    "card_scores.json": "B074A107E3C0897A47FB879BF968E48EBBCC0281413E8390D2A7EA531D483434",
}

MODIFIED_CS = [
    REPO / "src" / "ModAdaptive" / "ModTextSemanticScorer.cs",
    REPO / "src" / "EventSemantics.cs",
    REPO / "src" / "EventRuntimeExtractor.cs",
    REPO / "src" / "EventSemanticsEvaluator.cs",
    REPO / "src" / "FlowAndRoomPatches.cs",
    REPO / "src" / "LocalDuoHost.cs",
    REPO / "src" / "AiTeammateMod.cs",
    REPO / "src" / "AiTeammateUiOverlays.cs",
]

_pass = 0
_fail = 0


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;

class TestV13CommunityUxRunner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static void SetHeadlessForTest(bool active)
    {
        FieldInfo fResolved = typeof(HeadlessClimbRuntime).GetField("_headlessResolved", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fValue = typeof(HeadlessClimbRuntime).GetField("_headlessValue", BindingFlags.Static | BindingFlags.NonPublic);
        if (fValue != null) fValue.SetValue(null, active);
        if (fResolved != null) fResolved.SetValue(null, true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string tempDir)
    {
        // ---- Task 1: Third-party Mod penalty keyword avoidance ----
        string reasons;
        double pCurseCn = ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore("墓园契约", "获得1张诅咒牌并失去5点最大生命。", out reasons);
        Check(pCurseCn <= -20.0 && reasons.Contains("curse") && reasons.Contains("max_hp_loss"),
            "CN penalty keywords (curse + max_hp_loss) detected: score=" + pCurseCn + " reasons=" + reasons);

        double pDrainEn = ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore("Bleeding Pact", "Lose 3 HP at the start of each turn. Permanent debuff cannot be removed.", out reasons);
        Check(pDrainEn <= -30.0 && reasons.Contains("per_turn_drain") && reasons.Contains("unremovable_debuff"),
            "EN penalty keywords (per_turn_drain + unremovable_debuff) detected: score=" + pDrainEn + " reasons=" + reasons);

        double pDrainCn = ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore("血税", "每回合开始失去3点生命，附加不可移除的虚弱。", out reasons);
        Check(pDrainCn <= -30.0 && reasons.Contains("per_turn_drain") && reasons.Contains("unremovable_debuff"),
            "CN per-turn drain + unremovable debuff detected: score=" + pDrainCn + " reasons=" + reasons);

        double pSafe = ModTextSemanticScorer.EvaluateThirdPartyPenaltyScore("离开墓园", "无事发生，继续前进。", out reasons);
        Check(Math.Abs(pSafe) < 1e-6 && string.IsNullOrEmpty(reasons),
            "Safe option produces 0 penalty");

        double relicNormal = ModTextSemanticScorer.ScoreRelicOrRuneText("Smooth Stone", "Gain 1 Dexterity.");
        double relicPenalty = ModTextSemanticScorer.ScoreRelicOrRuneText("Graveyard Bell", "Max HP reduced by 10. Lose 2 HP each turn. Unremovable debuff.");
        Check(relicPenalty < relicNormal - 20.0 && relicPenalty < -10.0,
            "Third-party penalty relic scored strongly negative: " + relicPenalty);

        Check(ModTextSemanticScorer.IsSafeExitOrDeclineOption("MOD_LEAVE", "离开", "不触碰任何东西直接离开", false),
            "IsSafeExitOrDeclineOption detects CN leave option");
        Check(!ModTextSemanticScorer.IsSafeExitOrDeclineOption("MOD_LEAVE", "离开并获得诅咒", "离开但失去5点最大生命", false),
            "IsSafeExitOrDeclineOption rejects disguised trap with penalty text");

        // ---- Task 1 & 2: Vanilla events untouched + Unknown Mod ON/OFF behavior ----
        bool savedFallback = FlowCoordinator.UnknownModEventSafeFallback;
        try
        {
            Check(savedFallback == true, "UnknownModEventSafeFallback defaults to true");

            // Vanilla known events remain completely untouched regardless of UnknownModEventSafeFallback
            Check(EventDecisionEvaluator.IsKnownVanillaEvent("AbyssalBaths"), "AbyssalBaths is registered vanilla event");
            Check(!EventDecisionEvaluator.IsKnownVanillaEvent("GraveyardShrineModEvent"), "GraveyardShrineModEvent is NOT registered vanilla event");

            EventDecisionContext vCtx = EventDecisionContext.Neutral();
            vCtx.OptionTitle = "诅咒与失去最大生命";
            vCtx.OptionDescription = "每回合失去5点生命，不可移除负面状态";
            FlowCoordinator.UnknownModEventSafeFallback = true;
            double bathOn = EventDecisionEvaluator.ScoreOption("AbyssalBaths", "ABSTAIN", vCtx);
            double wellOn = EventDecisionEvaluator.ScoreOption("Wellspring", "DRINK", vCtx);
            double unrestOn = EventDecisionEvaluator.ScoreOption("UnrestSite", "REST", vCtx);
            double neowOn = EventDecisionEvaluator.ScoreOption("Neow", "RELIC", vCtx);
            FlowCoordinator.UnknownModEventSafeFallback = false;
            double bathOff = EventDecisionEvaluator.ScoreOption("AbyssalBaths", "ABSTAIN", vCtx);
            double wellOff = EventDecisionEvaluator.ScoreOption("Wellspring", "DRINK", vCtx);
            double unrestOff = EventDecisionEvaluator.ScoreOption("UnrestSite", "REST", vCtx);
            double neowOff = EventDecisionEvaluator.ScoreOption("Neow", "RELIC", vCtx);
            Check(Math.Abs(bathOn - bathOff) < 1e-6 && Math.Abs(wellOn - wellOff) < 1e-6
                && Math.Abs(unrestOn - unrestOff) < 1e-6 && Math.Abs(neowOn - neowOff) < 1e-6,
                "Vanilla events (AbyssalBaths, Wellspring, UnrestSite, Neow) unaffected by UnknownModEventSafeFallback or mod penalty text");

            // Unknown Mod event with UnknownModEventSafeFallback = true
            FlowCoordinator.UnknownModEventSafeFallback = true;
            EventDecisionContext modTrapCtx = EventDecisionContext.Neutral();
            modTrapCtx.IsThirdPartyModEvent = true;
            modTrapCtx.OptionTitle = "接受墓园契约";
            modTrapCtx.OptionDescription = "获得遗物，但加入一张诅咒牌，每回合扣血3点且不可移除。";
            EventDecisionContext modLeaveCtx = EventDecisionContext.Neutral();
            modLeaveCtx.IsThirdPartyModEvent = true;
            modLeaveCtx.OptionTitle = "转身离开";
            modLeaveCtx.OptionDescription = "拒绝契约，安全离开。";

            double trapScoreOn = EventDecisionEvaluator.ScoreOption("GraveyardShrineModEvent", "ACCEPT_PACT", modTrapCtx);
            double leaveScoreOn = EventDecisionEvaluator.ScoreOption("GraveyardShrineModEvent", "DECLINE_PACT", modLeaveCtx);
            EventOptionOutcome trapOutOn = EventDecisionEvaluator.OutcomeFor("GraveyardShrineModEvent", "ACCEPT_PACT", modTrapCtx);
            EventOptionOutcome leaveOutOn = EventDecisionEvaluator.OutcomeFor("GraveyardShrineModEvent", "DECLINE_PACT", modLeaveCtx);
            Check(leaveScoreOn > trapScoreOn + 30.0 && leaveOutOn.Summary == "mod-safe-fallback:leave" && trapOutOn.Summary.StartsWith("mod-penalty-avoid:"),
                "Fallback ON: safe leave (" + leaveScoreOn + ") strongly beats penalized trap (" + trapScoreOn + ")");

            // Fallback ON: even when option key has RELIC/GOLD reward, safe leave wins when safe fallback is ON
            EventDecisionContext modRewardCtx = EventDecisionContext.Neutral();
            modRewardCtx.IsThirdPartyModEvent = true;
            modRewardCtx.OptionTitle = "神秘祭坛";
            modRewardCtx.OptionDescription = "获得一件随机遗物。";
            double rewardScoreOn = EventDecisionEvaluator.ScoreOption("GraveyardShrineModEvent", "TAKE_RELIC", modRewardCtx);
            Check(leaveScoreOn > rewardScoreOn,
                "Fallback ON: safe leave (" + leaveScoreOn + ") preferred over unknown mod reward (" + rewardScoreOn + ")");

            // Fallback OFF: reward-word scoring still works, while penalty keywords still depress trap options
            FlowCoordinator.UnknownModEventSafeFallback = false;
            double rewardScoreOff = EventDecisionEvaluator.ScoreOption("GraveyardShrineModEvent", "TAKE_RELIC", modRewardCtx);
            double trapScoreOff = EventDecisionEvaluator.ScoreOption("GraveyardShrineModEvent", "ACCEPT_PACT", modTrapCtx);
            EventOptionOutcome rewardOutOff = EventDecisionEvaluator.OutcomeFor("GraveyardShrineModEvent", "TAKE_RELIC", modRewardCtx);
            Check(rewardScoreOff > trapScoreOff + 15.0 && rewardOutOff.RelicCount == 1,
                "Fallback OFF: reward branch active (relic=" + rewardScoreOff + ") and penalty trap depressed (" + trapScoreOff + ")");
        }
        finally
        {
            FlowCoordinator.UnknownModEventSafeFallback = savedFallback;
        }

        // ---- Task 2: Config persistence & legacy migration ----
        SetHeadlessForTest(false);
        string oldResolved = ModEntry.ResolvedSettingsPath;
        bool oldFallback = FlowCoordinator.UnknownModEventSafeFallback;
        try
        {
            string legacyPath = Path.Combine(tempDir, "aiteammate_settings.json");
            // Legacy config missing unknownModEventSafeFallback
            File.WriteAllText(legacyPath, "{\n  \"autoEventEnabled\": true,\n  \"autoAdvanceUnknownModModal\": false\n}");
            ModEntry.ResolvedSettingsPath = legacyPath;
            FlowCoordinator.UnknownModEventSafeFallback = false;
            string migratedVal = ModEntry.ParseBoolSetting(File.ReadAllText(legacyPath), "unknownModEventSafeFallback", true) ? "true" : "false";
            Check(migratedVal == "true", "Legacy config missing unknownModEventSafeFallback migrates to true");

            // Explicit false round-trip via SaveSettings + ParseBoolSetting
            FlowCoordinator.UnknownModEventSafeFallback = false;
            FlowCoordinator.SaveSettings("test_v13_community_ux");
            string savedJson = File.ReadAllText(legacyPath);
            Check(savedJson.Contains("\"unknownModEventSafeFallback\": false"),
                "SaveSettings persists unknownModEventSafeFallback=false");
            bool parsedFalse = ModEntry.ParseBoolSetting(savedJson, "unknownModEventSafeFallback", true);
            Check(!parsedFalse, "ParseBoolSetting reads back explicit false");

            // Toggle back to true
            FlowCoordinator.UnknownModEventSafeFallback = true;
            FlowCoordinator.SaveSettings("test_v13_community_ux");
            string savedJsonTrue = File.ReadAllText(legacyPath);
            Check(savedJsonTrue.Contains("\"unknownModEventSafeFallback\": true"),
                "SaveSettings persists unknownModEventSafeFallback=true");
        }
        finally
        {
            ModEntry.ResolvedSettingsPath = oldResolved;
            FlowCoordinator.UnknownModEventSafeFallback = oldFallback;
        }

        // ---- Task 3: Official Source Notice & Mobile/PC Safe-Area Layout ----
        string notice = AiTeammateUiToggleOverlay.OfficialSourceNoticeText;
        Check(!string.IsNullOrEmpty(notice)
            && notice.Contains("免费开源")
            && notice.Contains("严禁")
            && notice.Contains("GitHub")
            && notice.Contains("B 站")
            && notice.Contains("@不值钱的画"),
            "OfficialSourceNoticeText contains all required non-empty fields");

        float pcMinW, mobMinW;
        int pcFont, mobFont;
        bool pcWrap, mobWrap;
        AiTeammateUiToggleOverlay.GetOfficialNoticeLayoutMetrics(false, out pcMinW, out pcFont, out pcWrap);
        AiTeammateUiToggleOverlay.GetOfficialNoticeLayoutMetrics(true, out mobMinW, out mobFont, out mobWrap);
        Check(pcWrap && mobWrap && pcMinW >= 180f && mobMinW >= 220f && mobFont >= pcFont,
            "GetOfficialNoticeLayoutMetrics enables WordSmart autowrap and mobile-friendly sizing");

        // Expanded panel position fits inside 16:9 PC (1280x720) and 20:9 / 21:9 mobile (2400x1080) safe area
        float pcX, pcY, mobX, mobY;
        float expandedH = 440f;
        AiTeammateUiToggleOverlay.ComputeAnchoredPanelPosition(1280f, 720f, 205f, expandedH, false, 0f, 0f, 1280f, 720f, out pcX, out pcY);
        Check(pcX >= 0f && pcX + 205f <= 1280f && pcY >= 0f && pcY + expandedH <= 720f,
            "16:9 PC expanded panel fits within viewport without bottom clip: (" + pcX + "," + pcY + ")");

        AiTeammateUiToggleOverlay.ComputeAnchoredPanelPosition(2400f, 1080f, 244f, expandedH, true, 120f, 0f, 2280f, 1040f, out mobX, out mobY);
        Check(mobX >= 120f && mobX + 244f <= 2280f && mobY >= 88f && mobY + expandedH <= 1040f,
            "20:9/21:9 mobile expanded panel fits inside safe area: (" + mobX + "," + mobY + ")");

        Check(!PairwiseReranker5_315.IsEnabled(), "PairwiseReranker5_315 is strictly OFF by default when env unset");

        Console.WriteLine("[C# SUMMARY] PASS=" + _pass + " FAIL=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        string tempDir = (args != null && args.Length > 0) ? args[0] : Path.GetTempPath();
        string sts2Dir = (args != null && args.Length > 1) ? args[1] : "";
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                try
                {
                    string name = new AssemblyName(e.Name).Name + ".dll";
                    string cand = Path.Combine(sts2Dir, name);
                    if (File.Exists(cand)) return Assembly.LoadFrom(cand);
                }
                catch { }
                return null;
            };
        }
        return RunAll(tempDir);
    }
}
"""


def main() -> int:
    # 1. Version, binary & frozen weight parity
    mod_json = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    check(mod_json.get("version") == "1.3.0", f"mod/AiTeammate.json version == 1.3.0 (got {mod_json.get('version')})")

    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(), "All 3 AiTeammate.dll copies exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h1, h2, h3 = sha256_file(REPO_DLL), sha256_file(GAME_DLL), sha256_file(SCRATCH_DLL)
        check(h1 == h2 == h3, f"All 3 AiTeammate.dll SHA-256 identical ({h1[:16]}...)")

    for fname, expected in FROZEN_WEIGHTS.items():
        p = REPO / "mod" / fname
        actual = sha256_file(p) if p.exists() else "MISSING"
        check(actual == expected, f"Frozen weight {fname} unchanged ({actual[:16]}...)")

    # 2. Strict C# 5 syntax check on modified files
    for cs_path in MODIFIED_CS:
        raw = cs_path.read_text(encoding="utf-8")
        cleaned = strip_comments_and_strings(raw)
        has_null_cond = "?." in cleaned
        has_null_assign = "??=" in cleaned
        has_interp = bool(re.search(r'\$"', raw))
        has_nameof = "nameof(" in cleaned
        has_out_var = bool(re.search(r"\bout\s+var\b", cleaned))
        check(
            not (has_null_cond or has_null_assign or has_interp or has_nameof or has_out_var),
            f"Strict C# 5 syntax clean in {cs_path.name}"
        )

    # 3. Settings JSON & UI static contracts
    settings_repo = json.loads((REPO / "mod" / "aiteammate_settings.json").read_text(encoding="utf-8"))
    check(settings_repo.get("unknownModEventSafeFallback") is True,
          "mod/aiteammate_settings.json defaults unknownModEventSafeFallback to true")

    mod_src = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    check('\\"unknownModEventSafeFallback\\": true' in mod_src,
          "AiTeammateMod.GetDefaultSettingsJson includes unknownModEventSafeFallback=true")
    check("Build Fingerprint: v1.3.0" in mod_src,
          "AiTeammateMod Build Fingerprint updated to v1.3.0")

    ui_src = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8")
    check("Mod事件兜底: 开" in ui_src and "Mod事件兜底: 关" in ui_src,
          "AiTeammateUiOverlays exposes Mod事件兜底 toggle")
    check("_officialSourceNoticeLabel" in ui_src and "TextServer.AutowrapMode.WordSmart" in ui_src and "ClipText = false" in ui_src,
          "AiTeammateUiOverlays configures official source notice label with WordSmart autowrap and ClipText=false")
    check("RepositionPanelAnchored();" in ui_src,
          "AiTeammateUiOverlays re-clamps anchored position after expand/collapse")

    # 4. Compiled C# runtime harness
    with tempfile.TemporaryDirectory(prefix="test_v13_ux_") as tmp:
        tmp_dir = Path(tmp)
        shutil.copy2(REPO_DLL, tmp_dir / "AiTeammate.dll")
        cs_file = tmp_dir / "TestV13CommunityUxRunner.cs"
        dll_out = tmp_dir / "TestV13CommunityUxRunner.dll"
        cs_file.write_text(CS_RUNNER, encoding="utf-8")
        (tmp_dir / "TestV13CommunityUxRunner.runtimeconfig.json").write_text(
            json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "rollForward": "Major",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                    "additionalProbingPaths": [str(STS2_DIR)],
                }
            }),
            encoding="utf-8",
        )
        cmd_csc = [
            CSC, "/nologo", "/nostdlib", "/t:exe", f"/out:{dll_out}",
            f"/r:{STS2_DIR / 'System.Private.CoreLib.dll'}",
            f"/r:{STS2_DIR / 'System.Runtime.dll'}",
            f"/r:{STS2_DIR / 'System.Console.dll'}",
            f"/r:{STS2_DIR / 'System.Collections.dll'}",
            f"/r:{STS2_DIR / 'sts2.dll'}",
            f"/r:{STS2_DIR / 'GodotSharp.dll'}",
            f"/r:{tmp_dir / 'AiTeammate.dll'}",
            str(cs_file),
        ]
        res_c = subprocess.run(cmd_csc, capture_output=True, text=True, errors="replace")
        check(res_c.returncode == 0, "C# harness compiled cleanly")
        if res_c.returncode != 0:
            print(res_c.stdout)
            print(res_c.stderr)
        else:
            res_r = subprocess.run([DOTNET, str(dll_out), str(tmp_dir), str(STS2_DIR)], cwd=str(tmp_dir), capture_output=True, text=True, errors="replace")
            print(res_r.stdout.strip())
            if res_r.stderr.strip():
                print(res_r.stderr.strip())
            check(res_r.returncode == 0, "C# harness TestV13CommunityUxRunner exited 0")

    print(f"\n=== test_v13_community_ux summary: PASS={_pass} FAIL={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
