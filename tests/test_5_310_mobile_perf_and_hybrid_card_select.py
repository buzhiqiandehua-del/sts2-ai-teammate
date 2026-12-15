#!/usr/bin/env python3
"""Directive v1.2.5 verification suite (#5.310):
- Mobile platform detection & lightweight defaults (P2)
- Main-thread solver budget & cooldown + P1 drag protection (P0)
- Static reflection caching & UI/coordinator tick throttling/frame dedup (P1)
- Online hybrid room multi-bot combat card selection fix (SeekerStrike / FromCombatPile / FromSimpleGrid / FromChooseACardScreen)
"""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
MOD_DIR = REPO / "mod"
REPO_DLL = MOD_DIR / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DIR = REPO / "scratch" / "bin"
SCRATCH_DLL = SCRATCH_DIR / "AiTeammate.dll"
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
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;

public static class Test5310Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    static void SetHeadless(bool active)
    {
        FieldInfo fRes = typeof(HeadlessClimbRuntime).GetField("_headlessResolved", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo fVal = typeof(HeadlessClimbRuntime).GetField("_headlessValue", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (fVal != null) fVal.SetValue(null, active);
        if (fRes != null) fRes.SetValue(null, true);
    }

    static void SetHybridTestHostContext(bool active)
    {
        FieldInfo f = typeof(HybridRoomRoster).GetField("_forceTestHostContext", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (f != null) f.SetValue(null, active);
    }

    static void InstallAssemblyResolver()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            try
            {
                string shortName = new AssemblyName(args.Name).Name + ".dll";
                string[] dirs = new string[]
                {
                    @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                    @"F:\dev\AiTeammate\mod",
                    @"F:\dev\AiTeammate\scratch\bin"
                };
                for (int i = 0; i < dirs.Length; i++)
                {
                    string cand = System.IO.Path.Combine(dirs[i], shortName);
                    if (System.IO.File.Exists(cand)) return Assembly.LoadFrom(cand);
                }
            }
            catch { }
            return null;
        };
    }

    public static int Main()
    {
        InstallAssemblyResolver();
        return RunAll();
    }

    static int RunAll()
    {
        try
        {
            TestMobilePlatformAndDefaults();
            TestSolverBudgetAndDragProtection();
            TestReflectionCachesAndFrameDedup();
            TestHybridRoomMultiBotCardSelect();
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("[C# EXCEPTION] " + ex);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_TRACES", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_HIGH_PERF_AI", null);
            SetHeadless(false);
            SetHybridTestHostContext(false);
            HybridRoomRoster.Clear("test-cleanup");
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    static void TestMobilePlatformAndDefaults()
    {
        // Desktop default
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "0");
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_TRACES", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", null);
        SetHeadless(false);
        FlowCoordinator.HighPerformanceCombatAi = true;
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;
        SimWorkerServer.Enabled = true;
        SimWorkerServer.ExplicitlyEnabledByConfigOrEnv = false;

        Check(!BattleTraceRecorder.IsMobilePlatform(), "Desktop: IsMobilePlatform() == false");
        Check(SimWorkerServer.ShouldStartOnCurrentPlatform(), "Desktop: SimWorkerServer enabled by default");
        Check(BattleTraceRecorder.ShouldRecordTraces(), "Desktop: BattleTraceRecorder enabled by default");
        Check(FlowCoordinator.IsHighPerformanceCombatAiEffective(), "Desktop: HighPerformanceCombatAi defaults true");
        Check(Math.Abs(ModCompatModalAndVoteGuard.GetEffectiveUiScanIntervalSec() - 0.5) < 0.01, "Desktop: ModCompat UI scan interval == 0.5s");
        Check(!P2HandPreviewOverlay.ShouldSkipOverlayOnCurrentPlatform(), "Desktop: P2HandPreviewOverlay enabled");

        // Mobile forced via env var
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        Check(BattleTraceRecorder.IsMobilePlatform(), "Mobile: IsMobilePlatform() == true via AITEAMMATE_FORCE_MOBILE=1");
        Check(FlowCoordinator.IsMobilePlatform(), "Mobile: FlowCoordinator.IsMobilePlatform() == true");
        Check(!SimWorkerServer.ShouldStartOnCurrentPlatform(), "Mobile: SimWorkerServer disabled by default");
        Check(!BattleTraceRecorder.ShouldRecordTraces(), "Mobile: BattleTraceRecorder disabled by default");
        Check(!FlowCoordinator.IsHighPerformanceCombatAiEffective(), "Mobile: HighPerformanceCombatAi defaults false when not explicitly saved");
        double mobileScan = ModCompatModalAndVoteGuard.GetEffectiveUiScanIntervalSec();
        Check(mobileScan >= 1.5 && mobileScan <= 2.0, "Mobile: ModCompat UI scan interval in [1.5s, 2.0s] (actual=" + mobileScan + ")");
        Check(P2HandPreviewOverlay.ShouldSkipOverlayOnCurrentPlatform(), "Mobile: P2HandPreviewOverlay skipped");

        // StartBattle on mobile must not start recording / build JSON buffer
        BattleTraceRecorder.StartBattle(null);
        Check(!BattleTraceRecorder.IsRecording, "Mobile: BattleTraceRecorder.StartBattle skips recording");
        Check(BattleTraceRecorder.EventCount == 0, "Mobile: BattleTraceRecorder.EventCount remains 0");

        // Mobile explicit overrides
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_TRACES", "1");
        Check(BattleTraceRecorder.ShouldRecordTraces(), "Mobile: AITEAMMATE_ENABLE_TRACES=1 re-enables tracing");
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_TRACES", null);

        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", "1");
        Check(SimWorkerServer.ShouldStartOnCurrentPlatform(), "Mobile: AITEAMMATE_ENABLE_SIM_WORKER=1 re-enables SimWorkerServer");
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", null);

        FlowCoordinator.HighPerformanceCombatAi = true;
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = true;
        Check(FlowCoordinator.IsHighPerformanceCombatAiEffective(), "Mobile: explicit highPerformanceCombatAi=true respected");
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;

        // Headless zero-drift even if AITEAMMATE_FORCE_MOBILE=1
        SetHeadless(true);
        Check(BattleTraceRecorder.ShouldRecordTraces(), "Headless: traces remain enabled even when mobile flag set");
        Check(SimWorkerServer.ShouldStartOnCurrentPlatform(), "Headless: SimWorkerServer remains enabled");
        Check(Math.Abs(ModCompatModalAndVoteGuard.GetEffectiveUiScanIntervalSec() - 0.5) < 0.01, "Headless: UI scan interval unchanged (0.5s)");
        SetHeadless(false);
    }

    static void TestSolverBudgetAndDragProtection()
    {
        int nodes, width;

        // Mobile smooth budget
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        FlowCoordinator.HighPerformanceCombatAi = false;
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;
        SetHeadless(false);
        NativeTacticalRlEngine.GetEffectiveBeamBudget(null, out nodes, out width);
        double mobileMs = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
        Check(nodes == 240 && width == 6, "Mobile smooth beam budget: maxNodes=240, maxBeamWidth=6 (got " + nodes + "/" + width + ")");
        Check(Math.Abs(mobileMs - 12.0) < 0.01, "Mobile smooth time budget == 12.0ms (got " + mobileMs + ")");

        // Mobile search cooldown
        LocalDuoHost.ResetMobileSmoothSearchCooldown();
        Check(LocalDuoHost.CanRunMobileSmoothSearch(10.0), "Mobile cooldown: first search allowed at t=10.0");
        LocalDuoHost.RecordMobileSmoothSearchAt(10.0);
        Check(!LocalDuoHost.CanRunMobileSmoothSearch(10.10), "Mobile cooldown: search throttled at t=10.10 (<0.25s)");
        Check(LocalDuoHost.CanRunMobileSmoothSearch(10.30), "Mobile cooldown: search allowed at t=10.30 (>=0.25s)");

        // Desktop smooth unchanged
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "0");
        FlowCoordinator.HighPerformanceCombatAi = false;
        NativeTacticalRlEngine.GetEffectiveBeamBudget(null, out nodes, out width);
        double pcSmoothMs = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
        Check(nodes == 600 && width == 10 && Math.Abs(pcSmoothMs - 35.0) < 0.01, "Desktop smooth budget unchanged (600/10/35ms)");
        Check(LocalDuoHost.CanRunMobileSmoothSearch(10.10), "Desktop: mobile cooldown does not throttle PC");

        // Headless unchanged
        SetHeadless(true);
        NativeTacticalRlEngine.GetEffectiveBeamBudget(null, out nodes, out width);
        double headlessMs = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
        Check(nodes == 4000 && width == 28 && Math.Abs(headlessMs - 0.0) < 0.01, "Headless budget 100% unchanged (4000/28/0ms)");
        SetHeadless(false);

        // P1 drag defer protection with 4.0s cap
        LocalDuoHost.ResetP1DragDeferState();
        double deferSec;
        Check(LocalDuoHost.ShouldDeferBotForP1Drag(false, true, 100.0, out deferSec), "P1 drag active: bot deferred at t=100.0");
        Check(LocalDuoHost.ShouldDeferBotForP1Drag(false, true, 102.5, out deferSec), "P1 drag active: bot still deferred at t=102.5 (<4.0s)");
        Check(!LocalDuoHost.ShouldDeferBotForP1Drag(false, true, 104.1, out deferSec), "P1 drag active: 4.0s deadlock cap releases bot at t=104.1");
        Check(!LocalDuoHost.ShouldDeferBotForP1Drag(false, false, 104.2, out deferSec), "P1 drag ended: resets defer state");
        Check(LocalDuoHost.ShouldDeferBotForP1Drag(false, true, 105.0, out deferSec), "P1 new drag: deferred again cleanly");
        Check(!LocalDuoHost.ShouldDeferBotForP1Drag(true, true, 105.1, out deferSec), "Headless/AutoP1: never deferred");

        // RebindHandContainerToPlayer1 CancelAllCardPlay protection
        Check(!TurnCoordinator.ShouldAllowCancelAllCardPlayOnRebind(true, false, true), "Rebind: mobile NEVER calls CancelAllCardPlay");
        Check(!TurnCoordinator.ShouldAllowCancelAllCardPlayOnRebind(false, true, true), "Rebind: busy hand NEVER calls CancelAllCardPlay");
        Check(!TurnCoordinator.ShouldAllowCancelAllCardPlayOnRebind(false, false, false), "Rebind: uncertain hand owner NEVER calls CancelAllCardPlay");
        Check(TurnCoordinator.ShouldAllowCancelAllCardPlayOnRebind(false, false, true), "Rebind: desktop idle hand confirmed bound to Bot allows CancelAllCardPlay");
    }

    static void TestReflectionCachesAndFrameDedup()
    {
        // Static cached reflection fields
        Type p2Overlay = typeof(P2HandPreviewOverlay);
        Check(p2Overlay.GetField("_cachedOverlayStackField", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "P2HandPreviewOverlay._cachedOverlayStackField static cache exists");
        Check(p2Overlay.GetField("_memberReflectionCache", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "P2HandPreviewOverlay._memberReflectionCache static cache exists");

        Type etbPatch = typeof(FlowPatches.EndTurnButtonRefreshEnabledPostfixPatch);
        Check(etbPatch.GetField("_cachedStateField", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "EndTurnButtonRefreshEnabledPostfixPatch._cachedStateField static cache exists");
        Check(etbPatch.GetField("_cachedStateProp", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "EndTurnButtonRefreshEnabledPostfixPatch._cachedStateProp static cache exists");

        Type tc = typeof(TurnCoordinator);
        Check(tc.GetField("_etbStateField", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "TurnCoordinator._etbStateField static cache exists");
        Check(tc.GetField("_etbSetStateMethod", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "TurnCoordinator._etbSetStateMethod static cache exists");
        Check(tc.GetField("_etbAnimInMethod", BindingFlags.Static | BindingFlags.NonPublic) != null,
            "TurnCoordinator._etbAnimInMethod static cache exists");

        // OnProcessTick frame deduplication
        TurnCoordinator.ResetProcessTickFrameDedupForTests();
        Check(!TurnCoordinator.ShouldSkipDuplicateProcessTickFrame(100UL), "OnProcessTick dedup: first call on frame 100 runs");
        Check(TurnCoordinator.ShouldSkipDuplicateProcessTickFrame(100UL), "OnProcessTick dedup: second call on frame 100 skipped");
        Check(TurnCoordinator.ShouldSkipDuplicateProcessTickFrame(100UL), "OnProcessTick dedup: third call on frame 100 skipped");
        Check(!TurnCoordinator.ShouldSkipDuplicateProcessTickFrame(101UL), "OnProcessTick dedup: next frame 101 runs");
    }

    static void TestHybridRoomMultiBotCardSelect()
    {
        // 1. Async state-machine stack trace matching for FromCombatPile (SeekerStrike) & FromHand*
        bool isBundle;
        Check(LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceSynchronizer.WaitForRemoteChoice(Player player, UInt32 choiceId)\n" +
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromCombatPile>d__6.MoveNext()\n", out isBundle) && !isBundle,
            "Async stack <FromCombatPile>d__6.MoveNext recognized as CombatCard choice (SeekerStrike root cause fix)");
        Check(LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd+<FromHand>d__10.MoveNext()", out isBundle) && !isBundle,
            "Async stack <FromHand>d__10.MoveNext recognized as CombatCard choice");
        Check(LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromHandForDiscard>d__11.MoveNext()", out isBundle) && !isBundle,
            "Async stack <FromHandForDiscard>d__11.MoveNext recognized as CombatCard choice");
        Check(LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromHandForUpgrade>d__12.MoveNext()", out isBundle) && !isBundle,
            "Async stack <FromHandForUpgrade>d__12.MoveNext recognized as CombatCard choice");
        Check(!LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromSimpleGrid>d__4.MoveNext()", out isBundle) && !isBundle,
            "Async stack <FromSimpleGrid>d__4.MoveNext is NOT CombatCard choice (uses Index)");
        Check(!LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromChooseACardScreen>d__2.MoveNext()", out isBundle) && !isBundle,
            "Async stack <FromChooseACardScreen>d__2.MoveNext is NOT CombatCard choice (uses Index)");
        Check(!LocalDuoHost.IsCombatCardChoiceStack(
            "   at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromChooseABundleScreen>d__14.MoveNext()", out isBundle) && isBundle,
            "Async stack <FromChooseABundleScreen> sets isBundleChoice=true and preferCombatCard=false");

        // 2. HybridCardSelectBridge source family normalization (via reflection since class is internal)
        Type bridgeType = typeof(FlowPatches).GetNestedType("HybridCardSelectBridge", BindingFlags.NonPublic | BindingFlags.Public);
        Check(bridgeType != null, "HybridCardSelectBridge type found");
        MethodInfo mCanon = bridgeType.GetMethod("CanonicalChoiceSourceFamily", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo mPass = bridgeType.GetMethod("TryPassThrough", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Check((string)mCanon.Invoke(null, new object[] { "FromCombatPile" }) == "FromCombatPile",
            "HybridCardSelectBridge normalizes FromCombatPile");
        Check((string)mCanon.Invoke(null, new object[] { "FromSimpleGrid" }) == "FromSimpleGrid",
            "HybridCardSelectBridge normalizes FromSimpleGrid");
        Check((string)mCanon.Invoke(null, new object[] { "FromChooseACardScreen:event" }) == "FromChooseACardScreen",
            "HybridCardSelectBridge normalizes FromChooseACardScreen:event");

        // 3. 3P & 4P hybrid room (2 real humans + 2 AI bots at slots 3 & 4)
        HybridRoomRoster.Clear("test-setup");
        SetHybridTestHostContext(true);
        ulong hostHumanId = 76561198000000001UL;
        ulong remoteHumanId = 76561198000000002UL;
        ulong bot3Id = 76561197960265728UL + 0xFFFFFF02UL;
        ulong bot4Id = 76561197960265728UL + 0xFFFFFF03UL;

        var fakeHostSvc = Uninit<MegaCrit.Sts2.Core.Multiplayer.NetHostGameService>();
        HybridRoomRoster.RegisterVirtualBot(bot3Id, 3, null, fakeHostSvc, false);
        HybridRoomRoster.RegisterVirtualBot(bot4Id, 4, null, fakeHostSvc, false);

        Player pHost = Uninit<Player>(); SetFieldOrProp(pHost, "NetId", hostHumanId);
        Player pRemote = Uninit<Player>(); SetFieldOrProp(pRemote, "NetId", remoteHumanId);
        Player pBot3 = Uninit<Player>(); SetFieldOrProp(pBot3, "NetId", bot3Id);
        Player pBot4 = Uninit<Player>(); SetFieldOrProp(pBot4, "NetId", bot4Id);

        Check(!LocalSquadManager5_209.IsAiBot(pHost), "Hybrid 4P: Host human is NOT AI bot");
        Check(!LocalSquadManager5_209.IsAiBot(pRemote), "Hybrid 4P: Remote human (2P) is NOT AI bot");
        Check(LocalSquadManager5_209.IsAiBot(pBot3), "Hybrid 4P: 3P virtual bot recognized by IsAiBot");
        Check(LocalSquadManager5_209.IsAiBot(pBot4), "Hybrid 4P: 4P virtual bot recognized by IsAiBot");
        Check(TurnCoordinator.IsManagedBotNetId(bot3Id), "Hybrid 4P: 3P virtual bot recognized by IsManagedBotNetId");
        Check(TurnCoordinator.IsManagedBotNetId(bot4Id), "Hybrid 4P: 4P virtual bot recognized by IsManagedBotNetId");

        // 4. Verify HybridCardSelectBridge.TryPassThrough + TryTakeHybridPrecomputedChoiceForTests
        // preserves Host LocalContext.NetId and matches CombatCard vs Index per bot slot
        ulong? prevLocalNetId = LocalContext.NetId;
        try
        {
            LocalContext.NetId = hostHumanId;
            NetPlayerChoiceResult combatCardRes = default(NetPlayerChoiceResult);
            combatCardRes.type = PlayerChoiceType.CombatCard;

            NetPlayerChoiceResult indexRes = PlayerChoiceResult.FromIndex(1).ToNetData();

            bool passedBot3 = (bool)mPass.Invoke(null, new object[] {
                pBot3, (Func<NetPlayerChoiceResult>)(delegate { return combatCardRes; }), "FromCombatPile", "SEEKER_STRIKE_PICK" });
            bool passedBot4 = (bool)mPass.Invoke(null, new object[] {
                pBot4, (Func<NetPlayerChoiceResult>)(delegate { return indexRes; }), "FromChooseACardScreen", "DISCOVERY_PICK" });
            bool passedHuman = (bool)mPass.Invoke(null, new object[] {
                pRemote, (Func<NetPlayerChoiceResult>)(delegate { return indexRes; }), "FromSimpleGrid", "HUMAN_SHOULD_NOT_PASS" });

            Check(passedBot3, "HybridCardSelectBridge: 3P bot FromCombatPile passed through");
            Check(passedBot4, "HybridCardSelectBridge: 4P bot FromChooseACardScreen passed through");
            Check(!passedHuman, "HybridCardSelectBridge: remote human rejected (zero intrusion)");
            Check(LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostHumanId,
                "HybridCardSelectBridge: LocalContext.NetId stays on Host (never switched to Bot)");

            NetPlayerChoiceResult taken3;
            int tok3;
            string src3;
            bool ok3 = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot3Id, true, out taken3, out tok3, out src3);
            Check(ok3 && taken3.type == PlayerChoiceType.CombatCard && src3 == "FromCombatPile",
                "Hybrid 3P bot FromCombatPile CombatCard choice matched cleanly when preferCombatCard=true");

            NetPlayerChoiceResult taken4;
            int tok4;
            string src4;
            bool ok4 = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot4Id, false, out taken4, out tok4, out src4);
            Check(ok4 && taken4.type == PlayerChoiceType.Index && src4 == "FromChooseACardScreen",
                "Hybrid 4P bot FromChooseACardScreen Index choice matched cleanly when preferCombatCard=false");
        }
        finally
        {
            LocalContext.NetId = prevLocalNetId;
            HybridRoomRoster.Clear("test-done");
        }
    }
}
"""


def main() -> int:
    # 1. Verify 3-way DLL deployment hash parity
    check(REPO_DLL.exists(), f"Repo DLL exists: {REPO_DLL}")
    check(GAME_DLL.exists(), f"Game DLL exists: {GAME_DLL}")
    check(SCRATCH_DLL.exists(), f"Scratch DLL exists: {SCRATCH_DLL}")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch, f"All 3 AiTeammate.dll SHA-256 match ({h_repo[:16]}...)")

    # 2. Static source checks
    ui_src = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8-sig")
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8-sig")
    tc_src = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8-sig")
    flow_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8-sig")
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8-sig")

    check("SimWorkerServer.ProcessMainThreadQueue" not in ui_src,
          "Static P1: duplicate SimWorkerServer.ProcessMainThreadQueue removed from AiTeammateUiOverlays.cs")
    check("_uiStatePollAccumSec" in ui_src,
          "Static P1: AiTeammateUiToggleOverlay._Process state polling throttled")
    check("IsMouseOverP2CharacterThrottled" in ui_src,
          "Static P1: P2HandPreviewOverlay hover check throttled (100ms)")
    check("ShouldDeferBotForP1Drag" in duo_src,
          "Static P0: TickP2NativeCombat wired to ShouldDeferBotForP1Drag")
    check("ShouldAllowCancelAllCardPlayOnRebind" in tc_src,
          "Static P0: RebindHandContainerToPlayer1 wired to ShouldAllowCancelAllCardPlayOnRebind")
    check("ShouldSkipDuplicateProcessTickFrame" in tc_src,
          "Static P1: TurnCoordinator.OnProcessTick wired to frame deduplication")
    check("!HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2)" in p2_src,
          "Static Hybrid: DecideLiveDetailedCore never switches LocalContext.NetId for hybrid Bot")
    check("IsCombatCardChoiceStack" in duo_src,
          "Static Hybrid: WaitForRemoteChoicePrefix wired to async-safe IsCombatCardChoiceStack")
    check("CanonicalChoiceSourceFamily" in flow_src and "\"FromCombatPile\"" in flow_src,
          "Static Hybrid: HybridCardSelectBridge supports FromCombatPile family")

    # 3. Compile & execute C# offline verification runner
    cs_path = SCRATCH_DIR / "Test5310Runner.cs"
    exe_path = SCRATCH_DIR / "Test5310Runner.exe"
    rc_path = SCRATCH_DIR / "Test5310Runner.runtimeconfig.json"

    try:
        cs_path.write_text(CS_RUNNER, encoding="utf-8")
        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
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
        check(comp.returncode == 0, f"C# Test5310Runner compiled cleanly (rc={comp.returncode})")

        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
                }
            }), encoding="utf-8")
            proc = subprocess.run(
                [DOTNET, "exec", str(exe_path)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            if proc.stdout:
                print(proc.stdout)
            if proc.stderr:
                print(proc.stderr)
            check(proc.returncode == 0, f"C# Test5310Runner passed all runtime assertions (rc={proc.returncode})")
    finally:
        for tmp in SCRATCH_DIR.glob("Test5310*"):
            try:
                tmp.unlink()
            except OSError:
                pass

    print(f"\n[test_5_310_mobile_perf_and_hybrid_card_select] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
