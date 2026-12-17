#!/usr/bin/env python3
"""
Regression test #5.314: v1.2.7 Comprehensive Hotfix verification.
Covers:
1. 3-copy AiTeammate.dll SHA-256 parity, 3 frozen weight JSON SHA-256 immutability, version == 1.2.7.
2. Strict C# 5 syntax check across modified source files.
3. Fix 1 (Shop + RestSite same-act re-entry black screen):
   - FormatShopVisitRoomId / FormatRestVisitRoomId uniqueness across visits & idempotency within visit.
   - GetShopRoomIdForBarrier preserves FormatFallbackShopBarrierRoomId when merchantRoom == null.
   - Unified wiring in OnMerchantRoomEnteredOrSettled, GetShopRoomIdForBarrier, TryAutoShopP2Async,
     GetRestRoomIdForBarrier, ResolveP2RestSite.
   - BeforeMoveToMapCoordAction preserves ShouldBypassLocalRewardGateInSyncAction before IsShopVisitGateActive(),
     calls EnsureHybridRoomExitSyncedOnMove("BeforeMoveToMapCoord") before returning true.
   - ShouldSyncHybridRoomExitOnMove truth table.
4. Fix 2 (Mobile SequentialBotTurn mode + zero-deadlock & headless guard):
   - Mobile defaults to SequentialBotTurn=true (incl. legacy config migration), PC defaults to false.
   - Post-migration manual false on mobile is preserved.
   - HeadlessClimbRuntime.IsHeadlessActive forces IsSequentialBotTurnEffective() == false.
   - HumanFirstTurnGate blocks while humans active, releases on end-turn or death, stays Idle in headless.
   - sts2.dll CombatManager.AllPlayersReadyToEndTurn / IsPlayerReadyToEndTurn contract.
5. Fix 3 (Mobile floating overlay visibility & touch panel):
   - ComputeAnchoredPanelPosition keeps panel inside safe area on ultrawide mobile screens and below TopBar.
   - GetControlMetrics(true) provides touch-friendly sizes larger than PC.
   - TickLiveUiSync self-heals via EnsureInitialized() when overlay is unmounted; touch drag supported.
"""

from __future__ import annotations

import hashlib
import json
import os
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
    REPO / "src" / "FlowAndRoomPatches.cs",
    REPO / "src" / "AiTeammateMod.cs",
    REPO / "src" / "LocalDuoHost.cs",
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
using MegaCrit.Sts2.Core.Combat;
using AiTeammate;

class Test5314Runner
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
        // ---- Fix 1: Shop & RestSite visit id uniqueness + idempotency ----
        string s1 = FlowCoordinator.FormatShopVisitRoomId(5, 6, "MERCHANT", 11111);
        string s1Same = FlowCoordinator.FormatShopVisitRoomId(5, 6, "MERCHANT", 11111);
        string s2SameAct = FlowCoordinator.FormatShopVisitRoomId(11, 13, "MERCHANT", 22222);
        Check(s1 == "f5:r6:idMERCHANT:h11111", "Fix1: FormatShopVisitRoomId exact format");
        Check(s1 == s1Same, "Fix1: Same shop visit id is idempotent");
        Check(s1 != s2SameAct, "Fix1: Second shop visit in same act has distinct id");

        string r1 = FlowCoordinator.FormatRestVisitRoomId(6, 7, "REST_SITE", 33333);
        string r1Same = FlowCoordinator.FormatRestVisitRoomId(6, 7, "REST_SITE", 33333);
        string r2SameAct = FlowCoordinator.FormatRestVisitRoomId(14, 16, "REST_SITE", 44444);
        Check(r1 == "f6:r7:idREST_SITE:h33333", "Fix1: FormatRestVisitRoomId exact format");
        Check(r1 == r1Same && r1 != r2SameAct, "Fix1: RestSite visit id idempotent within visit and distinct across visits");

        string fbShop1 = FlowCoordinator.FormatFallbackShopBarrierRoomId(5, 6, "act0:(2,3)");
        string fbShop2 = FlowCoordinator.FormatFallbackShopBarrierRoomId(11, 13, "act0:(1,7)");
        Check(fbShop1 != fbShop2, "Fix1: FormatFallbackShopBarrierRoomId preserved and distinct");

        // ---- Fix 1: Hybrid move self-heal predicate ----
        Check(FlowCoordinator.ShouldSyncHybridRoomExitOnMove(true, true, false, true), "Fix1: Hybrid + Merchant + Pending -> sync");
        Check(FlowCoordinator.ShouldSyncHybridRoomExitOnMove(true, false, true, true), "Fix1: Hybrid + RestSite + Pending -> sync");
        Check(!FlowCoordinator.ShouldSyncHybridRoomExitOnMove(false, true, false, true), "Fix1: Non-hybrid -> no hybrid sync");
        Check(!FlowCoordinator.ShouldSyncHybridRoomExitOnMove(true, false, false, true), "Fix1: Combat/other room -> no shop/rest sync");
        Check(!FlowCoordinator.ShouldSyncHybridRoomExitOnMove(true, true, false, false), "Fix1: No pending bot exit -> no redundant sync");

        // ---- Fix 2: SequentialBotTurn config, mobile migration & headless forced-off ----
        string settingsPath = Path.Combine(tempDir, "aiteammate_settings.json");

        // Case A: PC default (non-mobile)
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "0");
        BattleTraceRecorder.ResetMobilePlatformCacheForTests();
        SetHeadlessForTest(false);
        string pcDefaultJson = ModEntry.GetDefaultSettingsJson();
        Check(pcDefaultJson.Contains("\"sequentialBotTurn\": false"), "Fix2: PC default JSON has sequentialBotTurn=false");

        // Case B: Mobile fresh default
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        BattleTraceRecorder.ResetMobilePlatformCacheForTests();
        string mobileDefaultJson = ModEntry.GetDefaultSettingsJson();
        Check(mobileDefaultJson.Contains("\"sequentialBotTurn\": true"), "Fix2: Mobile default JSON has sequentialBotTurn=true");
        Check(mobileDefaultJson.Contains("\"mobileSequentialTurnMigrated\": true"), "Fix2: Mobile default JSON has mobileSequentialTurnMigrated=true");

        // Case C: Legacy mobile config (v1.2.6 already has mobilePerfMigrated=true but lacks sequentialBotTurn)
        File.WriteAllText(settingsPath, "{\n  \"highPerformanceCombatAi\": false,\n  \"simWorkerEnabled\": false,\n  \"mobilePerfMigrated\": true,\n  \"waitForHumanFirst\": false\n}\n");
        FlowCoordinator.SequentialBotTurn = false;
        FlowCoordinator.MobileSequentialTurnMigrated = false;
        ModEntry.LoadSettings();
        Check(FlowCoordinator.SequentialBotTurn && FlowCoordinator.IsSequentialBotTurnEffective(),
            "Fix2: Legacy mobile config migrates SequentialBotTurn=true");
        Check(FlowCoordinator.MobileSequentialTurnMigrated,
            "Fix2: Legacy mobile config sets MobileSequentialTurnMigrated=true");
        string migratedJson = File.ReadAllText(settingsPath);
        Check(migratedJson.Contains("\"sequentialBotTurn\": true") && migratedJson.Contains("\"mobileSequentialTurnMigrated\": true"),
            "Fix2: Migrated mobile config persisted to disk");

        // Case D: Post-migration manual false on mobile is respected
        File.WriteAllText(settingsPath, "{\n  \"highPerformanceCombatAi\": false,\n  \"simWorkerEnabled\": false,\n  \"mobilePerfMigrated\": true,\n  \"mobileSequentialTurnMigrated\": true,\n  \"sequentialBotTurn\": false\n}\n");
        ModEntry.LoadSettings();
        Check(!FlowCoordinator.SequentialBotTurn && !FlowCoordinator.IsSequentialBotTurnEffective(),
            "Fix2: Post-migration manual sequentialBotTurn=false on mobile is preserved");

        // Case E: Headless mode forces IsSequentialBotTurnEffective() == false even if flag is true
        FlowCoordinator.SequentialBotTurn = true;
        SetHeadlessForTest(true);
        Check(!FlowCoordinator.IsSequentialBotTurnEffective(),
            "Fix2: HeadlessClimbRuntime.IsHeadlessActive forces IsSequentialBotTurnEffective() == false");
        SetHeadlessForTest(false);

        // Case F: HumanFirstTurnGate zero-deadlock transitions
        HumanFirstTurnGate.ResetAll("test-5314");
        HumanFirstTurnGate.GateState stWait = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 10, true, false);
        Check(stWait == HumanFirstTurnGate.GateState.WaitingForP1, "Fix2: Gate waits while living human not ended turn");
        HumanFirstTurnGate.GateState stEnd = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 10, true, true);
        Check(stEnd == HumanFirstTurnGate.GateState.ReleasedForRound, "Fix2: Gate immediately releases when all living humans end turn");
        HumanFirstTurnGate.GateState stDead = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 10, false, false);
        Check(stDead == HumanFirstTurnGate.GateState.ReleasedForRound, "Fix2: Gate auto-releases when all humans are dead (no deadlock)");
        HumanFirstTurnGate.GateState stHeadless = HumanFirstTurnGate.Evaluate(true, true, true, true, 3, 10, true, false);
        Check(stHeadless == HumanFirstTurnGate.GateState.Idle, "Fix2: Gate stays Idle in headless/autoP1 mode");

        // Case G: sts2.dll CombatManager EndTurn contract
        MethodInfo mAllReady = typeof(CombatManager).GetMethod("AllPlayersReadyToEndTurn",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        MethodInfo mIsReady = typeof(CombatManager).GetMethod("IsPlayerReadyToEndTurn",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(mAllReady != null && mIsReady != null,
            "Fix2: sts2.dll CombatManager.AllPlayersReadyToEndTurn & IsPlayerReadyToEndTurn verified");

        // ---- Fix 3: Mobile floating overlay safe-area positioning & touch metrics ----
        float px, py;
        // Ultrawide Android 2400x1080 with left/right punch-hole safe area [100..2300]
        AiTeammateUiToggleOverlay.ComputeAnchoredPanelPosition(2400f, 1080f, 120f, 52f, true, 100f, 0f, 2300f, 1080f, out px, out py);
        Check(px >= 108f && (px + 120f) <= 2292f, "Fix3: Mobile ultrawide panel X strictly inside safe area (px=" + px + ")");
        Check(py >= 96f && (py + 52f) <= 1072f, "Fix3: Mobile panel Y below TopBar and inside viewport (py=" + py + ")");

        // Smaller mobile viewport 1280x720
        float px2, py2;
        AiTeammateUiToggleOverlay.ComputeAnchoredPanelPosition(1280f, 720f, 220f, 280f, true, 48f, 24f, 1232f, 700f, out px2, out py2);
        Check(px2 >= 56f && (px2 + 220f) <= 1224f && py2 >= 96f && (py2 + 280f) <= 692f,
            "Fix3: Expanded mobile panel fits inside safe area without clipping");

        float mFoldW, mFoldH, mBtnW, mBtnH, pFoldW, pFoldH, pBtnW, pBtnH;
        int mTitleF, mFoldF, mBtnF, pTitleF, pFoldF, pBtnF;
        AiTeammateUiToggleOverlay.GetControlMetrics(true, out mFoldW, out mFoldH, out mBtnW, out mBtnH, out mTitleF, out mFoldF, out mBtnF);
        AiTeammateUiToggleOverlay.GetControlMetrics(false, out pFoldW, out pFoldH, out pBtnW, out pBtnH, out pTitleF, out pFoldF, out pBtnF);
        Check(mFoldW > pFoldW && mFoldH > pFoldH && mBtnH > pBtnH && mBtnF > pBtnF,
            "Fix3: Mobile touch control metrics are strictly larger than PC defaults");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        string tempDir = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] dirs = new string[] { tempDir, modDir, stsDir };
            for (int i = 0; i < dirs.Length; i++)
            {
                string p = Path.Combine(dirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(tempDir);
    }
}
"""


def main() -> int:
    # 1. Version & binary / frozen weight parity
    mod_json = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    ver_str = str(mod_json.get("version", "0.0.0"))
    ver_tuple = tuple(int(x) for x in ver_str.split(".") if x.isdigit())
    check(ver_tuple >= (1, 2, 7), f"mod/AiTeammate.json version >= 1.2.7 (got {ver_str})")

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

    # 3. Static contracts for Fix 1, Fix 2, Fix 3
    flow_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check("ResolveMerchantVisitId(obj as IRunState, merchantRoom)" in flow_src,
          "Fix1: OnMerchantRoomEnteredOrSettled uses ResolveMerchantVisitId")
    check("ResolveMerchantVisitId(runState, merchantRoom)" in flow_src,
          "Fix1: GetShopRoomIdForBarrier uses ResolveMerchantVisitId")
    check("FormatFallbackShopBarrierRoomId(runState.TotalFloor, runState.CurrentRoomCount" in flow_src,
          "Fix1: GetShopRoomIdForBarrier retains FormatFallbackShopBarrierRoomId fallback")
    check("ResolveMerchantVisitIdFromObjects(" in flow_src,
          "Fix1: TryAutoShopP2Async uses ResolveMerchantVisitIdFromObjects")
    check("ResolveRestVisitId(runState, restRoom)" in flow_src,
          "Fix1: GetRestRoomIdForBarrier uses ResolveRestVisitId")
    check('string text2 = text + "|rest=" + restVisitId + "|p" + p2.NetId;' in flow_src,
          "Fix1: ResolveP2RestSite uses per-visit restVisitId dedupe key")

    # BeforeMoveToMapCoordAction order contract
    idx_move = flow_src.find("public static bool BeforeMoveToMapCoordAction(")
    idx_move_end = flow_src.find("public static bool ShouldBypassLocalRewardGateInSyncAction(", idx_move)
    move_body = flow_src[idx_move:idx_move_end]
    idx_bypass = move_body.find("ShouldBypassLocalRewardGateInSyncAction(")
    idx_self_heal = move_body.find('EnsureHybridRoomExitSyncedOnMove("BeforeMoveToMapCoord")')
    idx_shop_gate = move_body.find("IsShopVisitGateActive()")
    check(0 < idx_bypass < idx_self_heal < idx_shop_gate,
          "Fix1: BeforeMoveToMapCoordAction keeps bypass -> EnsureHybridRoomExitSyncedOnMove -> return true BEFORE IsShopVisitGateActive()")

    ui_src = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8")
    check("EnsureInitialized()" in ui_src and "TickLiveUiSync()" in ui_src,
          "Fix3: AiTeammateUiToggleOverlay has EnsureInitialized() self-heal in TickLiveUiSync()")
    check("InputEventScreenTouch" in ui_src and "InputEventScreenDrag" in ui_src,
          "Fix3: AiTeammateUiToggleOverlay supports mobile touch drag")
    check("顺序出牌: 开" in ui_src and "算力: 流畅" in ui_src,
          "Fix3: Overlay exposes direct toggles for SequentialBotTurn and Smooth perf mode")

    # 4. Compiled C# runtime harness
    with tempfile.TemporaryDirectory(prefix="test_5_314_") as tmp:
        tmp_dir = Path(tmp)
        shutil.copy2(REPO_DLL, tmp_dir / "AiTeammate.dll")
        cs_file = tmp_dir / "Test5314Runner.cs"
        dll_out = tmp_dir / "Test5314Runner.dll"
        cs_file.write_text(CS_RUNNER, encoding="utf-8")
        (tmp_dir / "Test5314Runner.runtimeconfig.json").write_text(
            json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "rollForward": "Major",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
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
            res_r = subprocess.run([DOTNET, str(dll_out), str(tmp_dir)], cwd=str(tmp_dir), capture_output=True, text=True, errors="replace")
            print(res_r.stdout.strip())
            if res_r.stderr.strip():
                print(res_r.stderr.strip())
            check(res_r.returncode == 0, "C# harness Test5314Runner exited 0")

    print(f"\n=== test_5_314_v127_hotfix summary: PASS={_pass} FAIL={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
