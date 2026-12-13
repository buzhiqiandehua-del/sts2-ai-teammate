#!/usr/bin/env python3
"""Directive: Shop residual black-screen fixes & multiplayer submenu squad button/layout (#5.301).

Covers Cases 1-4:
  Case 1 (Task 1 - Shop relic blacklist & AlphaDefect dual guard):
    - LostCoffer / SmallCapsule / ToyBox blacklisted in UnsafeBackgroundShopRelicIds
    - IsShopRelicSafeForBackgroundPurchase rejects LostCoffer, SmallCapsule, ToyBox and keeps passive StoneCalendar safe
    - AlphaDefectMacroEngine.CollectShopOffersFromInventory skips unsafe shop relics
    - ExecuteP2NativeShopLoopAsync blocks unsafe MerchantRelicEntry before InvokePurchaseAsync
  Case 2 (Task 2 - Potion protocol sync, same-frame barrier flush, GetShopRoomIdForBarrier):
    - ExecuteP2ShopVisitAsync potion fallback routes through InvokePurchaseAsync (no unilateral TryPurchaseEntryAsync)
    - MarkAllManagedBotsLeaving orders: FlushPendingNormalChoicesBeforeBarrier -> ExitingMerchantRoomMessage -> FlushHighPriorityBarrierMessagesNow
    - FormatFallbackShopBarrierRoomId produces distinct keys across floors/rooms and idempotent keys within same visit
  Case 3 (Task 3 - Residual shop RewardsSet release on shop exit):
    - ShouldReleaseResidualBotRewardSetForShopExit releases active bot sets strictly in shop-exit context
    - ShouldAutoReplyRewardSetSkip(true, true) remains false (combat/boss rewards untouched)
    - ForceStopResidualShopPendingChoices invokes ReleaseResidualShopRewardsForBots when IsCurrentRoomMerchant() even if IsShopVisitGateActive() is false
  Case 4 (Task 4 - NMultiplayerSubmenu LocalSquadSizeButton refresh, 5-button layout, LocalMultiControl log):
    - ComputeMultiplayerSubmenuButtonTargetWidth keeps 5 buttons inside 1920 (16:9), 1728 (16:10), 1440 (4:3) with width >= 240px
    - 4 buttons on 1920 keeps default 362px width
    - MultiplayerSubmenuUpdateButtonsPostfix refreshes/recreates LocalSquadSizeButton and adjusts button widths
    - IsThirdPartyMultiControlLoaded logs one-time dormancy message via BattleTraceRecorder.SafePrint
  Red lines:
    - Strict C# 5 syntax in all 4 modified files
    - Zero frozen asset changes in git status
    - All 3 AiTeammate.dll copies SHA-256 identical
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

FLOW_CS = REPO / "src" / "FlowAndRoomPatches.cs"
AD_CS = REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs"
HYBRID_CS = REPO / "src" / "HybridMultiplayerHostBridge.cs"
LOCALDUO_CS = REPO / "src" / "LocalDuoHost.cs"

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


def slice_between(src: str, start_marker: str, end_marker: str) -> str:
    start = src.find(start_marker)
    if start < 0:
        return ""
    end = src.find(end_marker, start + len(start_marker))
    return src[start:end] if end > start else src[start:start + 6500]


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


CS_HARNESS = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;

public static class Test5301Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { modDir, scratchBin, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // ---------------- Case 1: LostCoffer / SmallCapsule / ToyBox blacklist ----------------
        RelicModel lostCoffer = new LostCoffer();
        RelicModel smallCapsule = new SmallCapsule();
        RelicModel toyBox = new ToyBox();
        RelicModel stoneCal = new StoneCalendar();

        Check(!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(lostCoffer),
            "Case 1: LostCoffer rejected by IsShopRelicSafeForBackgroundPurchase");
        Check(!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(smallCapsule),
            "Case 1: SmallCapsule rejected by IsShopRelicSafeForBackgroundPurchase");
        Check(!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(toyBox),
            "Case 1: ToyBox rejected by IsShopRelicSafeForBackgroundPurchase");
        Check(FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(stoneCal),
            "Case 1: StoneCalendar remains allowed by IsShopRelicSafeForBackgroundPurchase");

        // ---------------- Case 2: Shop fallback room id uniqueness + HP flush empty ----------------
        string kShop1 = FlowCoordinator.FormatFallbackShopBarrierRoomId(5, 6, "act0:(2,3)");
        string kShop1Same = FlowCoordinator.FormatFallbackShopBarrierRoomId(5, 6, "act0:(2,3)");
        string kShop2 = FlowCoordinator.FormatFallbackShopBarrierRoomId(11, 13, "act0:(1,7)");
        Check(kShop1 == kShop1Same && kShop1 != kShop2,
            "Case 2: FormatFallbackShopBarrierRoomId is idempotent within visit and distinct across shops");
        Check(HybridVirtualPeerPump.FlushHighPriorityBarrierMessagesNow(16, "unit-empty") == 0,
            "Case 2: FlushHighPriorityBarrierMessagesNow(empty) returns 0 cleanly");

        // ---------------- Case 3: Residual shop RewardsSet gate vs combat reward gate ----------------
        Check(HybridMultiplayerHostBridge.ShouldReleaseResidualBotRewardSetForShopExit(true, true),
            "Case 3: ShouldReleaseResidualBotRewardSetForShopExit allows skip during shop exit when set active");
        Check(!HybridMultiplayerHostBridge.ShouldReleaseResidualBotRewardSetForShopExit(false, true),
            "Case 3: ShouldReleaseResidualBotRewardSetForShopExit refuses skip outside shop exit context");
        Check(!HybridMultiplayerHostBridge.ShouldReleaseResidualBotRewardSetForShopExit(true, false),
            "Case 3: ShouldReleaseResidualBotRewardSetForShopExit refuses skip when no active set");
        Check(!HybridMultiplayerHostBridge.ShouldAutoReplyRewardSetSkip(true, true),
            "Case 3: Normal combat/boss ShouldAutoReplyRewardSetSkip still protects unclaimed bot rewards");

        // ---------------- Case 4: Multiplayer submenu 5-button layout width math ----------------
        float w16_9 = LocalDuoHost.ComputeMultiplayerSubmenuButtonTargetWidth(1920f, 5, 362f, 240f, 16f, 120f);
        float total16_9 = 5f * w16_9 + 4f * 16f;
        Check(w16_9 >= 240f && w16_9 <= 362f && total16_9 <= (1920f - 120f),
            "Case 4: 16:9 (1920px) 5 buttons fit cleanly (per=" + w16_9 + ", total=" + total16_9 + ")");

        float w16_10 = LocalDuoHost.ComputeMultiplayerSubmenuButtonTargetWidth(1728f, 5, 362f, 240f, 16f, 120f);
        float total16_10 = 5f * w16_10 + 4f * 16f;
        Check(w16_10 >= 240f && w16_10 <= 362f && total16_10 <= (1728f - 120f),
            "Case 4: 16:10 (1728px) 5 buttons fit cleanly (per=" + w16_10 + ", total=" + total16_10 + ")");

        float w4_3 = LocalDuoHost.ComputeMultiplayerSubmenuButtonTargetWidth(1440f, 5, 362f, 240f, 16f, 120f);
        float total4_3 = 5f * w4_3 + 4f * 16f;
        Check(w4_3 >= 240f && w4_3 <= 362f && total4_3 <= (1440f - 120f),
            "Case 4: 4:3 (1440px) 5 buttons fit cleanly (per=" + w4_3 + ", total=" + total4_3 + ")");

        float w4_16_9 = LocalDuoHost.ComputeMultiplayerSubmenuButtonTargetWidth(1920f, 4, 362f, 240f, 16f, 120f);
        Check(Math.Abs(w4_16_9 - 362f) < 0.01f,
            "Case 4: 16:9 (1920px) 4 buttons preserve full 362px default width");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    for p in (FLOW_CS, AD_CS, HYBRID_CS, LOCALDUO_CS):
        check(p.exists(), f"Source exists: {p.name}")

    flow_src = FLOW_CS.read_text(encoding="utf-8")
    ad_src = AD_CS.read_text(encoding="utf-8")
    hybrid_src = HYBRID_CS.read_text(encoding="utf-8")
    duo_src = LOCALDUO_CS.read_text(encoding="utf-8")

    # ---------- Case 1 static contracts ----------
    blacklist = slice_between(flow_src, "private static readonly string[] UnsafeBackgroundShopRelicIds", "public static bool IsShopRelicIdUnsafeForBackgroundPurchase(")
    for rid in ("LOST_COFFER", "SMALL_CAPSULE", "TOY_BOX"):
        check(f'"{rid}"' in blacklist, f"Case 1: UnsafeBackgroundShopRelicIds includes {rid}")

    collect_offers = slice_between(ad_src, "public static List<AlphaDefectMacroObs.ShopOfferItem> CollectShopOffersFromInventory(", "public static List<string> BuildShopCandidateLabels(")
    check("FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(re.Model)" in collect_offers,
          "Case 1: CollectShopOffersFromInventory filters shop relics via IsShopRelicSafeForBackgroundPurchase")

    native_shop = slice_between(flow_src, "if (AlphaDefectSessionManager.IsShopCanaryEnabled()", "for (int i = 0; i < 8; i++)")
    check("IsShopRelicSafeForBackgroundPurchase(pickedRelicEntry.Model)" in native_shop
          and "Blocked unsafe background shop relic in AlphaDefect loop" in native_shop,
          "Case 1: ExecuteP2NativeShopLoopAsync has second-line IsShopRelicSafeForBackgroundPurchase guard before InvokePurchaseAsync")

    # ---------- Case 2 static contracts ----------
    pot_loop = slice_between(flow_src, "ok = await InvokePurchaseAsync(bestPotEntry", "if (ShouldAbortShopVisit(")
    check("InvokePurchaseAsync(bestPotEntry, p2Inventory, true)" in pot_loop
          and "TryPurchaseEntryAsync(bestPotEntry" not in flow_src
          and "BattleTraceRecorder.SafePrintErr(" in pot_loop,
          "Case 2: ExecuteP2ShopVisitAsync potion fallback routes via InvokePurchaseAsync (no TryPurchaseEntryAsync)")

    leaving = slice_between(flow_src, "public static void MarkAllManagedBotsLeaving(", "public static bool ClaimShopExitBarrierKey(")
    p_norm = leaving.find('FlushPendingNormalChoicesBeforeBarrier(16, "shop-exit-barrier")')
    p_exit = leaving.find("ExitingMerchantRoomMessage")
    p_high = leaving.find('FlushHighPriorityBarrierMessagesNow(16, "shop-exit-barrier")')
    check(0 < p_norm < p_exit < p_high,
          "Case 2: MarkAllManagedBotsLeaving executes NormalChoiceFlush -> ExitingMerchantRoomMessage -> HighPriorityFlush in strict order")

    hp_flush = slice_between(hybrid_src, "public static int FlushHighPriorityBarrierMessagesNow(", "public static int FlushPendingBotMessages(")
    check("item.HostService.OnPacketReceived(" in hp_flush
          and "BattleTraceRecorder.SafePrint(" in hp_flush
          and "BattleTraceRecorder.SafePrintErr(" in hp_flush,
          "Case 2: FlushHighPriorityBarrierMessagesNow synchronously delivers via OnPacketReceived with SafePrint/SafePrintErr")

    room_id_fn = slice_between(flow_src, "public static string FormatFallbackShopBarrierRoomId(", "public static void ResetShopExitBarrier(")
    check("runState.TotalFloor" in room_id_fn and "runState.CurrentRoomCount" in room_id_fn and "runState.RunLocation" in room_id_fn,
          "Case 2: GetShopRoomIdForBarrier differentiates fallback room ids by floor, roomCount, and RunLocation")

    # ---------- Case 3 static contracts ----------
    force_stop = slice_between(flow_src, "public static void ForceStopResidualShopPendingChoices(", "public static void BeginRewardSelectionFromButton(")
    p_merch = force_stop.find("if (IsCurrentRoomMerchant())")
    p_rel = force_stop.find("HybridMultiplayerHostBridge.ReleaseResidualShopRewardsForBots(")
    p_gate = force_stop.find("if (!IsShopVisitGateActive())")
    check(0 < p_merch < p_rel < p_gate,
          "Case 3: ForceStopResidualShopPendingChoices calls ReleaseResidualShopRewardsForBots on merchant exit even when gate inactive")

    rel_fn = slice_between(hybrid_src, "public static int ReleaseResidualShopRewardsForBots(", "public static void RewardsSetBeforeLeavingRoomPostfix(")
    check("RewardSetSkippedMessage" in rel_fn
          and "EnqueueAndFlushLoopbackBotMessage" in rel_fn
          and "SkipRewardsSetOnStackTopForPlayer" in rel_fn
          and "ShouldReleaseResidualBotRewardSetForShopExit(" in rel_fn,
          "Case 3: ReleaseResidualShopRewardsForBots handles both hybrid and loopback channels cleanly")

    # ---------- Case 4 static contracts ----------
    upd_fn = slice_between(duo_src, "public static void MultiplayerSubmenuUpdateButtonsPostfix(", "public static bool IsLocalDuoSave(")
    check("EnsureLocalSquadSizeButton(container, hostBtn, duoBtn)" in upd_fn
          and "AdjustMultiplayerSubmenuButtonWidths(__instance, container)" in upd_fn,
          "Case 4: MultiplayerSubmenuUpdateButtonsPostfix maintains LocalSquadSizeButton and adjusts 5-button layout")

    ready_fn = slice_between(duo_src, "public static void MultiplayerSubmenuReadyPostfix(", "public static void MultiplayerSubmenuUpdateButtonsPostfix(")
    check("EnsureLocalSquadSizeButton(container, hostBtn, duoBtn)" in ready_fn
          and "AdjustMultiplayerSubmenuButtonWidths(__instance, container)" in ready_fn
          and "GD.PrintErr(" not in ready_fn,
          "Case 4: MultiplayerSubmenuReadyPostfix uses shared EnsureLocalSquadSizeButton, adjusts widths, and uses SafePrintErr")

    third_party_fn = slice_between(duo_src, "public static bool IsThirdPartyMultiControlLoaded()", "public static bool IsLocalDuoHostActive")
    check("_thirdPartyMultiControlDormantLogged" in third_party_fn
          and "BattleTraceRecorder.SafePrint(" in third_party_fn
          and "LocalMultiControl" in third_party_fn,
          "Case 4: IsThirdPartyMultiControlLoaded logs one-time dormancy warning via SafePrint")

    # ---------- Red lines ----------
    for p, raw in ((FLOW_CS, flow_src), (AD_CS, ad_src), (HYBRID_CS, hybrid_src), (LOCALDUO_CS, duo_src)):
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {p.name}")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Red line: all 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Red line: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # ---------- Compiled C# runtime tests ----------
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5301Runner.cs"
    exe_path = bin_dir / "Test5301Runner.exe"
    rc_path = bin_dir / "Test5301Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    cmd = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
           "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
           f"/out:{exe_path}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            cmd.append(f"/r:{rp}")
    cmd.append(str(cs_path))

    comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if comp.stdout:
        print(comp.stdout)
    if comp.stderr:
        print(comp.stderr)
    check(comp.returncode == 0, f"C# Test5301Runner compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }
        }), encoding="utf-8")
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5301Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_301_shop_residual_and_submenu_layout] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
