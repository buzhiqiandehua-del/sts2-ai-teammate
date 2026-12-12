#!/usr/bin/env python3
"""Directive v1.2.0-M2.12 (#5.298) — shop-exit sync barrier + abandoned purchase + P3/P4 coverage.

Root causes fixed here (all verified by IL dump against v0.115.0 sts2.dll):
  A. MerchantRoom.BeforeExit  -> MerchantSynchronizer.BeforeLocalMerchantExited()
                              -> await MerchantSynchronizer.WaitForAllPlayersLeaving()
     OnMerchantEntered() pre-creates one TaskCompletionSource per runState.Players entry and only
     pre-completes it when the netId is NOT in the lobby PlayerIds. Loopback bots (2..4) and hybrid
     virtual bots ARE in the lobby, so their TCS never completed -> ExitCurrentRoom hung forever
     (black screen, no EnterRoom / FadeIn).
  B. MerchantCardRemovalEntry.DoCardRemoval -> CardSelectPrefs { RequireManualConfirmation = true }
     -> CardSelectCmd.FromDeckForRemoval(...) waits for an explicit human confirmation. The 5s
     Task.WhenAny timeout abandoned the task while the choice stayed open (CardSelectCmd /
     PlayerChoiceSynchronizer / MerchantInventory._purchaseInFlight residual).
  C. IsRewardGateActive() never looked at the shop coroutine flags, so a human could leave while a
     bot shop visit was still running.
  D. TurnCoordinator.GuardPendingChoicesBeforeLeave only resolved P2 -> P3/P4 hang in 4-player squads.

T1 (exit barrier contract + dual channel): sts2.dll metadata contract, MarkAllManagedBotsLeaving is
   public static void with NO await, singleplayer/observer early-outs, idempotent dedupe,
   MerchantRoom.BeforeExit prefix always `return true;`, and a 4-player squad marks every managed bot.
T2 (M2.3 red line regression): in a hybrid room BeforeMapVote / BeforeMoveToMapCoord must NEVER
   return false because of IsShopVisitGateActive(); the loopback room only defers in BeforeMapVote
   with an 8s hard cap, and BeforeMoveToMapCoord force-resolves then returns true.
T3 (abandoned purchase + zero dirty flags): 5s timeout -> forced-resolve of ALL managed bots +
   _purchaseInFlight release + real error logging, and ExecuteP2ShopVisitAsync always restores both
   shop flags in finally.
T4 (4-player coverage + no gate vacuum + interactive relic blacklist): GuardPendingChoicesBeforeLeave
   iterates every managed bot, IsExecutingShopBatch spans the whole multi-bot loop, and all 25
   interactive <AfterObtained> relics are blacklisted.

Static contract + sts2.dll metadata contract + compiled C# runtime harness.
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
STS2_DLL = STS2_DIR / "sts2.dll"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
ML_DIR = REPO / "ml" / "alphadefect"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

FLOW = REPO / "src" / "FlowAndRoomPatches.cs"
TURN = REPO / "src" / "TurnCoordinator.cs"
MOD = REPO / "src" / "AiTeammateMod.cs"
HYBRID = REPO / "src" / "HybridMultiplayerHostBridge.cs"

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


def slice_method(src: str, signature: str, end_marker: str) -> str:
    start = src.find(signature)
    if start < 0:
        return ""
    end = src.find(end_marker, start + len(signature))
    return src[start:end] if end > start else src[start:start + 8000]


INTERACTIVE_RELICS = [
    "ASTROLABE", "BIIIG_HUG", "CLAWS", "DOLLYS_MIRROR", "ELECTRIC_SHRYMP", "EMPTY_CAGE",
    "GNARLED_HAMMER", "HEFTY_TABLET", "KIFUDA", "LEAD_PAPERWEIGHT", "MASSIVE_SCROLL",
    "NEOWS_BONES", "NEW_LEAF", "PAELS_GROWTH", "PAELS_TOOTH", "POMANDER", "PRECARIOUS_SHEARS",
    "PRECISE_SCISSORS", "PRESERVED_FOG", "PUNCH_DAGGER", "ROYAL_STAMP", "SCROLL_BOXES",
    "SEA_GLASS", "TRI_BOOMERANG", "YUMMY_COOKIE",
]

CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Rooms;

public static class Test5298Runner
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
        // ---------------- T1: sts2.dll metadata contract (v0.115.0) ----------------
        MethodInfo beforeExit = typeof(MerchantRoom).GetMethod("BeforeExit", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(beforeExit != null && beforeExit.ReturnType == typeof(System.Threading.Tasks.Task),
            "T1 sts2.dll MerchantRoom.BeforeExit exists and returns Task");

        MethodInfo waitAll = typeof(MerchantSynchronizer).GetMethod("WaitForAllPlayersLeaving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(waitAll != null && waitAll.ReturnType == typeof(System.Threading.Tasks.Task),
            "T1 sts2.dll MerchantSynchronizer.WaitForAllPlayersLeaving exists and returns Task");

        MethodInfo beforeLocal = typeof(MerchantSynchronizer).GetMethod("BeforeLocalMerchantExited", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(beforeLocal != null, "T1 sts2.dll MerchantSynchronizer.BeforeLocalMerchantExited exists (local player marker)");

        MethodInfo markLeaving = typeof(MerchantSynchronizer).GetMethod("MarkPlayerLeaving",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(ulong) }, null);
        Check(markLeaving != null && markLeaving.ReturnType == typeof(void),
            "T1 sts2.dll MerchantSynchronizer.MarkPlayerLeaving(ulong) is the TCS completer (void)");
        Check(markLeaving != null && markLeaving.GetCustomAttributes(typeof(AsyncStateMachineAttribute), false).Length == 0,
            "T1 MarkPlayerLeaving is synchronous (no await state machine) -> safe inside a Harmony prefix");

        PropertyInfo msgLoc = typeof(ExitingMerchantRoomMessage).GetProperty("Location");
        PropertyInfo msgBroadcast = typeof(ExitingMerchantRoomMessage).GetProperty("ShouldBroadcast");
        Check(msgLoc != null && msgBroadcast != null && msgBroadcast.PropertyType == typeof(bool),
            "T1 ExitingMerchantRoomMessage carries Location + ShouldBroadcast(bool)");

        bool broadcastTrue = false;
        bool broadcastProbeOk = true;
        try
        {
            ExitingMerchantRoomMessage probe = new ExitingMerchantRoomMessage();
            broadcastTrue = probe.ShouldBroadcast;
        }
        catch
        {
            broadcastProbeOk = false;
        }
        Check(broadcastProbeOk && broadcastTrue,
            "T1 ExitingMerchantRoomMessage.ShouldBroadcast == true -> NetHostGameService.OnPacketReceived re-broadcasts a pumped bot message to remote clients");

        // ---------------- T1: barrier shape (public static void, no await) ----------------
        MethodInfo markAll = typeof(FlowCoordinator).GetMethod("MarkAllManagedBotsLeaving",
            BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string) }, null);
        Check(markAll != null && markAll.ReturnType == typeof(void),
            "T1 MarkAllManagedBotsLeaving(string) is public static void (synchronous, no Task)");
        Check(markAll != null && markAll.GetCustomAttributes(typeof(AsyncStateMachineAttribute), false).Length == 0,
            "T1 MarkAllManagedBotsLeaving contains no await (no async state machine generated)");

        MethodInfo exitPrefix = typeof(FlowPatches.ShopFlowPatches).GetMethod("MerchantRoomBeforeExitPrefix",
            BindingFlags.Public | BindingFlags.Static, null, new Type[0], null);
        Check(exitPrefix != null && exitPrefix.ReturnType == typeof(bool),
            "T1 MerchantRoom.BeforeExit Harmony prefix exists and returns bool (always true)");

        // ---------------- T1: 4-player squad -> every managed bot key is claimed ----------------
        bool p2 = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P2");
        bool p3 = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P3");
        bool p4 = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P4");
        Check(p2 && p3 && p4, "T1 4-player squad: P2/P3/P4 bot exit marks are all claimed on the first pass");
        bool p2Again = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P2");
        bool p3Again = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P3");
        bool p4Again = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room1|shop-exit|P4");
        Check(!p2Again && !p3Again && !p4Again, "T1 replay is idempotent (no duplicate hybrid broadcast per bot per visit)");
        bool newRoom = FlowCoordinator.ClaimShopExitBarrierKey("t5298gen|room2|shop-exit|P2");
        Check(newRoom, "T1 a new merchant room re-arms the barrier (key is runGen|roomId|shop-exit|bot)");

        // ---------------- T3: shop gate is a pure evaluator, never polluted by rewards ----------------
        Check(!FlowCoordinator.IsShopVisitGateActiveFor(false, false, false, false, false, false),
            "T3 gate idle when nothing is running");
        Check(FlowCoordinator.IsShopVisitGateActiveFor(false, false, true, false, false, false),
            "T4 IsExecutingShopBatch alone activates the gate (no P2->P3->P4 vacuum)");
        Check(FlowCoordinator.IsShopVisitGateActiveFor(false, false, false, true, false, false)
              && FlowCoordinator.IsShopVisitGateActiveFor(false, false, false, false, true, false)
              && FlowCoordinator.IsShopVisitGateActiveFor(false, false, false, false, false, true),
            "T3 gate covers IsExecutingP2AutoShop / IsExecutingP2AutoRemoval / pending managed bot choice");
        Check(FlowCoordinator.IsShopVisitGateActiveFor(true, false, true, true, true, true) == false,
            "T3 observer mode is inert even with every flag set (zero intrusion)");
        Check(FlowCoordinator.IsShopVisitGateActiveFor(false, true, true, true, true, true) == false,
            "T3 vanilla singleplayer is inert even with every flag set (zero intrusion)");

        // ---------------- T3: abandoned purchase helper is inert without an inventory ----------------
        bool released = true;
        try { released = FlowCoordinator.ReleaseMerchantPurchaseInFlight(null); }
        catch { released = true; }
        Check(!released, "T3 ReleaseMerchantPurchaseInFlight(null) returns false without throwing");

        // ---------------- T4: 25 interactive <AfterObtained> relics are blacklisted ----------------
        string[] unsafeIds = new string[]
        {
            "ASTROLABE", "BIIIG_HUG", "CLAWS", "DOLLYS_MIRROR", "ELECTRIC_SHRYMP", "EMPTY_CAGE",
            "GNARLED_HAMMER", "HEFTY_TABLET", "KIFUDA", "LEAD_PAPERWEIGHT", "MASSIVE_SCROLL",
            "NEOWS_BONES", "NEW_LEAF", "PAELS_GROWTH", "PAELS_TOOTH", "POMANDER", "PRECARIOUS_SHEARS",
            "PRECISE_SCISSORS", "PRESERVED_FOG", "PUNCH_DAGGER", "ROYAL_STAMP", "SCROLL_BOXES",
            "SEA_GLASS", "TRI_BOOMERANG", "YUMMY_COOKIE"
        };
        int blocked = 0;
        for (int i = 0; i < unsafeIds.Length; i++)
        {
            if (FlowCoordinator.IsShopRelicIdUnsafeForBackgroundPurchase(unsafeIds[i])) blocked++;
        }
        Check(blocked == unsafeIds.Length, "T4 all " + unsafeIds.Length + " interactive relics are refused for background purchase (blocked=" + blocked + ")");
        Check(FlowCoordinator.IsShopRelicIdUnsafeForBackgroundPurchase(null),
            "T4 unknown/null relic id fails closed (never bought blindly)");
        Check(!FlowCoordinator.IsShopRelicIdUnsafeForBackgroundPurchase("STONE_CALENDAR")
              && !FlowCoordinator.IsShopRelicIdUnsafeForBackgroundPurchase("BLOOD_SOAKED_ROSE"),
            "T4 pure passive relics stay purchasable (blacklist does not over-kill)");

        // ---------------- T2: hybrid pass-through is decided before any shop gate ----------------
        MethodInfo bypass = typeof(FlowCoordinator).GetMethod("ShouldBypassLocalRewardGateInSyncAction",
            BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(bool) }, null);
        Check(bypass != null && (bool)bypass.Invoke(null, new object[] { true }) == true,
            "T2 M2.3: hybrid rooms bypass the local gate (BeforeMapVote/BeforeMoveToMapCoord stay pass-through)");
        Check(bypass != null && (bool)bypass.Invoke(null, new object[] { false }) == false,
            "T2 control: non-hybrid rooms keep the local gate");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    check(FLOW.exists() and TURN.exists() and MOD.exists() and HYBRID.exists(),
          "src/FlowAndRoomPatches.cs, TurnCoordinator.cs, AiTeammateMod.cs, HybridMultiplayerHostBridge.cs exist")
    check(STS2_DLL.exists(), "v0.115.0 sts2.dll is present for the metadata contract")

    flow = FLOW.read_text(encoding="utf-8")
    turn = TURN.read_text(encoding="utf-8")
    mod = MOD.read_text(encoding="utf-8")
    hybrid = HYBRID.read_text(encoding="utf-8")

    # =========================== T1 static contract ===========================
    barrier = slice_method(flow, "public static void MarkAllManagedBotsLeaving(string reason)",
                           "public static bool ClaimShopExitBarrierKey(string key)")
    check(bool(barrier), "T1 MarkAllManagedBotsLeaving body is locatable")
    check("await " not in barrier, "T1 barrier is synchronous: no 'await' anywhere in its body")
    check("if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())" in barrier,
          "T1 barrier early-returns in observer mode AND vanilla singleplayer (zero intrusion)")
    check("LocalSquadManager5_209.GetManagedBotPlayers(runState)" in barrier,
          "T1 barrier enumerates every managed bot (P2/P3/P4) from the squad manager")
    check('string baseKey = generation + "|" + roomId + "|shop-exit";' in barrier,
          "T1 idempotency key is runGen|roomId|shop-exit(+bot netId)")
    check("bool loopback = LocalDuoHost.IsLocalDuoHostActive;" in barrier
          and "if (loopback)" in barrier
          and "MarkMerchantPlayerLeaving(synchronizer, bot.NetId)" in barrier,
          "T1 loopback channel: direct MerchantSynchronizer.MarkPlayerLeaving(bot.NetId)")
    check("EnqueueBotMessageToHost(null, bot.NetId, message, \"shop-exit\")" in barrier,
          "T1 hybrid channel: ExitingMerchantRoomMessage goes straight into HybridVirtualPeerPump.EnqueueBotMessageToHost")
    check("EnqueueLocationSettledBotMessage(" not in barrier,
          "T1 hybrid channel NEVER uses EnqueueLocationSettledBotMessage (IsChangingRooms is already true in BeforeExit)")
    check("MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.ExitingMerchantRoomMessage" in barrier,
          "T1 hybrid payload is the engine's ExitingMerchantRoomMessage")
    check('"[AiTeammate][Shop] shop-exit-marked owner=P{0} channel={1} reason={2}"' in barrier,
          "T1 mandated log '[AiTeammate][Shop] shop-exit-marked owner=P{0} channel={1} reason={2}' is printed")

    mark_helper = slice_method(flow, "private static void MarkMerchantPlayerLeaving(", "public static void ForceStopResidualShopPendingChoices(")
    check('AccessTools.Method(typeof(MerchantSynchronizer), "MarkPlayerLeaving", new Type[1] { typeof(ulong) })' in mark_helper,
          "T1 MarkPlayerLeaving is resolved by exact (ulong) signature, not by name guessing")
    check("try" in mark_helper and "catch" in mark_helper,
          "T1 MarkPlayerLeaving call is wrapped in try-catch (never throws into the room exit)")

    prefix = slice_method(flow, "public static bool MerchantRoomBeforeExitPrefix()", "public static void RefreshShopRoomForPlayerPostfix")
    check(bool(prefix), "T1 MerchantRoom.BeforeExit prefix exists")
    check("FlowCoordinator.ForceStopResidualShopPendingChoices(\"MerchantRoom.BeforeExit\")" in prefix,
          "T1 prefix first converges residual shop choices, then marks the bots leaving")
    check('FlowCoordinator.MarkAllManagedBotsLeaving("MerchantRoom.BeforeExit")' in prefix,
          "T1 prefix calls MarkAllManagedBotsLeaving with the mandated reason")
    check("__result" not in prefix and "__runOriginal" not in prefix,
          "T1 prefix never touches __result / __runOriginal (vanilla await untouched)")
    check(prefix.count("return true;") >= 2, "T1 prefix ALWAYS returns true (try, catch and tail paths)")

    check("var mMerchantBeforeExit = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.MerchantRoom), \"BeforeExit\")" in mod
          and "MerchantRoomBeforeExitPrefix" in mod
          and "Patched MerchantRoom.BeforeExit (shop-exit sync barrier)." in mod,
          "T1 Harmony patch is installed on MerchantRoom.BeforeExit at init")

    exit_prefix = slice_method(flow, "public static bool ExitCurrentRoomPrefix(ref Task<AbstractRoom> __result)", "public static bool MoveToMapCoordActionPrefix")
    check('FlowCoordinator.MarkAllManagedBotsLeaving("ExitCurrentRoom")' in exit_prefix,
          "T1 ExitCurrentRoom double-insurance call is present")
    check(exit_prefix.find("BeforeExitCurrentRoom") < exit_prefix.find('MarkAllManagedBotsLeaving("ExitCurrentRoom")'),
          "T1 double insurance only fires once the reward gate really allows the exit")

    check("|| message is MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.ExitingMerchantRoomMessage)" in hybrid,
          "T1 ExitingMerchantRoomMessage is a high-priority pump message (never stuck behind the 16/frame cap)")
    check("((ShopSynchronizer" not in flow, "T1 no fabricated engine type names")

    # =========================== T2 static contract ===========================
    bmv = slice_method(flow, "public static bool BeforeMapVote(object synchronizer, Player player, MapLocation source, object destination)",
                       "private static async void ReplayMapVoteAfterShopGate(")
    check(bool(bmv), "T2 BeforeMapVote is locatable")
    bypass_pos = bmv.find("ShouldBypassLocalRewardGateInSyncAction(HybridRoomRoster.HasHybridRealMultiplayerBots())")
    shop_gate_pos = bmv.find("IsShopVisitGateActive()")
    check(0 < bypass_pos < shop_gate_pos,
          "T2 M2.3: the hybrid bypass `return true` precedes ANY IsShopVisitGateActive() check")
    shop_branch = bmv[shop_gate_pos - 400:shop_gate_pos + 1200] if shop_gate_pos > 0 else ""
    check("LocalDuoHost.IsLocalDuoHostActive && IsCurrentRoomMerchant() && IsShopVisitGateActive()" in shop_branch,
          "T2 the deferral branch is loopback-only + merchant-room-only")
    check("ReplayMapVoteAfterShopGate(" in shop_branch and "DeferredMapVotes" in shop_branch,
          "T2 loopback vote reuse the DeferredMapVotes replay machinery (no vote is swallowed)")

    replay = slice_method(flow, "private static async void ReplayMapVoteAfterShopGate(", "private static async void ReplayMapVoteAfterRewardGate(")
    check("ShopVisitGateHardCapSeconds" in replay, "T2 replay honors the 8s hard cap")
    check(replay.find("ResolveAllPendingManagedBotChoices(\"loopback-shop-vote-timeout\")") > 0
          and replay.find("MarkAllManagedBotsLeaving(\"loopback-shop-vote-timeout\")") >
          replay.find("ResolveAllPendingManagedBotChoices(\"loopback-shop-vote-timeout\")"),
          "T2 on timeout: force-resolve every managed bot choice, then mark the bots leaving, then replay")
    check("MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), \"PlayerVotedForMapCoord\")" in replay,
          "T2 the deferred human vote is really replayed via PlayerVotedForMapCoord")

    move = slice_method(flow, "public static bool BeforeMoveToMapCoordAction(object action, ref Task result)", "public static bool ShouldBypassLocalRewardGateInSyncAction(")
    check(bool(move), "T2 BeforeMoveToMapCoordAction is locatable")
    move_bypass = move.find("ShouldBypassLocalRewardGateInSyncAction(HybridRoomRoster.HasHybridRealMultiplayerBots())")
    move_shop = move.find("IsShopVisitGateActive()")
    move_gate = move.find("if (IsRewardGateActive())")
    check(0 < move_bypass < move_shop,
          "T2 M2.3: hybrid pass-through precedes the shop gate in BeforeMoveToMapCoordAction too")
    shop_block = move[move_shop:move_gate] if (move_shop > 0 and move_gate > move_shop) else ""
    check("shop-gate-move-forced-release" in shop_block and "return true;" in shop_block,
          "T2 the shop branch force-releases and returns true (never swallows the map move)")
    check("Task.CompletedTask" not in shop_block,
          "T2 the shop branch NEVER silently returns Task.CompletedTask")
    check("ResolveAllPendingManagedBotChoices(\"loopback-shop-move-release\")" in shop_block
          and 'MarkAllManagedBotsLeaving("BeforeMoveToMapCoord")' in shop_block,
          "T2 the shop branch converges choices + marks the bots leaving before the vanilla transition")
    check(move_shop < move_gate, "T2 shop release runs before the reward gate decision")

    follow = slice_method(flow, "public static bool BeginHybridBotMapFollowBatch(", "private static void EnqueueHybridBotMapFollow(")
    check(bool(follow), "T2 hybrid bot follow entry exists")
    check("IsCurrentRoomMerchant() && IsShopVisitGateActive()" in follow,
          "T2 only the BOT's own follow vote is gated (not the human vote)")
    check("DeferHybridBotMapFollowAfterShopGate(" in follow, "T2 gated follow is deferred, not dropped")

    defer = slice_method(flow, "private static async void DeferHybridBotMapFollowAfterShopGate(", "public static string DestinationKey(object value)")
    check("ShopVisitGateHardCapSeconds" in defer, "T2 deferred follow also honors the 8s hard cap")
    check(defer.find('ResolveAllPendingManagedBotChoices("hybrid-shop-follow-timeout")') > 0,
          "T2 on timeout the bot choices are force-resolved before the follow is released")
    check("stale-generation" in defer, "T2 deferred follow is dropped on a stale run generation")

    check(flow.count("BeginHybridBotMapFollowBatch(") >= 2,
          "T2 BOTH hybrid bot-follow call sites go through the gated helper")

    # =========================== T3 static contract ===========================
    force = slice_method(flow, "private static void ForceResolveShopPurchaseTimeout(", "public static bool ReleaseMerchantPurchaseInFlight(")
    check(bool(force), "T3 ForceResolveShopPurchaseTimeout exists")
    check('ResolveAllPendingManagedBotChoices("shop-purchase-timeout")' in force,
          "T3 5s timeout -> ResolveAllPendingManagedBotChoices(\"shop-purchase-timeout\") for every managed bot")
    check("ReleaseMerchantPurchaseInFlight(inventoryRef)" in force,
          "T3 5s timeout -> MerchantInventory._purchaseInFlight release attempt")
    check("shop-purchase-timeout -> forced-resolve" in force,
          "T3 mandated log 'shop-purchase-timeout -> forced-resolve' is printed")
    check("if (!LocalDuoHost.IsGodotNativeLoaded())" in force and "Callable.From(delegate" in force,
          "T3 the forced-resolve is marshalled to the main thread (the timeout resumes off-main in probes)")

    release = slice_method(flow, "public static bool ReleaseMerchantPurchaseInFlight(", "public static async Task<bool> InvokePurchaseAsync(")
    check('AccessTools.Field(typeof(MerchantInventory), "_purchaseInFlight")' in release,
          "T3 release reads the real _purchaseInFlight field")
    check('AccessTools.Method(typeof(MerchantInventory), "EndPurchase", new Type[0])' in release,
          "T3 release prefers the engine's EndPurchase() over a raw field poke")

    tp = slice_method(flow, "public static async Task<bool> TryPurchaseEntryAsync(", "private static object InvokePurchaseRaw(")
    check(tp.count("ForceResolveShopPurchaseTimeout(inventory,") == 3,
          "T3 all three TryPurchaseEntryAsync timeout branches force-resolve (Task<bool> / Task / direct)")
    ipa = slice_method(flow, "public static async Task<bool> InvokePurchaseAsync(", "public static bool InvokePurchase(object e, object inv")
    check(ipa.count("ForceResolveShopPurchaseTimeout(inv,") == 2,
          "T3 both InvokePurchaseAsync timeout branches force-resolve")
    check("ObserveUnawaitedTask(" in tp and "ObserveUnawaitedTask(" in ipa,
          "T3 the abandoned task is still observed (exceptions surface instead of being dropped)")

    observe = slice_method(flow, "private static void ObserveUnawaitedTask(Task t)", "private static void ForceResolveShopPurchaseTimeout(")
    check('BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] abandoned-task-faulted: "' in observe,
          "T3 ObserveUnawaitedTask really prints completed.Exception (no more dead local assignment)")
    check("GD.PrintErr" not in observe,
          "T3 the continuation never calls Godot directly (it runs on the completing thread)")
    check("Exception ex = completed.Exception;" not in observe,
          "T3 the silent dead code 'Exception ex = completed.Exception;' is gone")

    removal = slice_method(flow, "double totalSeconds = (DateTime.UtcNow - utcNow).TotalSeconds;", "List<CardModel> ranked = new List<CardModel>(")
    check(bool(removal), "T3 removal sub-choice timeout branch is locatable")
    check("TripSubPageAndHandover" not in removal,
          "T3 a managed bot is NEVER handed over to a manual removal UI (nobody could click it)")
    check("removal-bot-forced-submit" in removal and "AutopilotFuse.MarkResolved(\"removal\", fingerprint)" in removal,
          "T3 the bot force-submits a safe pick / cancel and marks the fuse resolved")
    check("__result = Task.FromResult(forcedResult);" in removal,
          "T3 the forced submission really returns a result (no open CardSelect screen left behind)")

    visit = slice_method(flow, "private static async Task ExecuteP2ShopVisitAsync(", "public static bool IsShopRelicSafeForBackgroundPurchase(")
    check(bool(visit), "T3 ExecuteP2ShopVisitAsync is locatable")
    finally_pos = visit.find("finally")
    check(finally_pos > 0, "T3 ExecuteP2ShopVisitAsync still has a finally block")
    finally_block = visit[finally_pos:finally_pos + 900]
    rem_pos = finally_block.find("IsExecutingP2AutoRemoval = false;")
    shop_pos = finally_block.find("IsExecutingP2AutoShop = false;")
    dedup_pos = finally_block.find("DeduplicatePlayerRelicReferences(")
    check(0 <= rem_pos < dedup_pos and 0 <= shop_pos < dedup_pos,
          "T3 BOTH shop flags are reset as the first finally statements (an exception in cleanup cannot leave them dirty)")
    check("CurrentAutoRemovalPlayer = null;" in finally_block,
          "T3 CurrentAutoRemovalPlayer is cleared in the same unconditional section")
    check(visit.count("ShouldAbortShopVisit(capturedRunGen, capturedRoomGen,") >= 3,
          "T3 every await resume point in the shop visit re-checks run/room generation")

    abort = slice_method(flow, "private static bool ShouldAbortShopVisit(", "private static async Task ExecuteP2ShopVisitAsync(")
    check("IsRunGenCurrent(capturedRunGen)" in abort and "IsRoomGenCurrent(capturedRoomGen)" in abort and "IsCurrentRoomMerchant()" in abort,
          "T3 abort guard covers run-gen, room-gen AND 'room is no longer a merchant room'")

    # =========================== T4 static contract ===========================
    guard = slice_method(turn, "public static bool GuardPendingChoicesBeforeLeave(string reason)", "public static bool IsPlayer1InChoiceScreen(")
    check(bool(guard), "T4 GuardPendingChoicesBeforeLeave is locatable")
    check("LocalSquadManager5_209.GetManagedBotPlayers(runState)" in guard,
          "T4 forced-resolve-on-leave iterates EVERY managed bot (P2/P3/P4), not just P2")
    check("for (int i = 0; i < bots.Count; i++)" in guard and "FlowCoordinator.HasPendingP2Choice(bots[i])" in guard,
          "T4 pending detection loops over the whole roster")
    check("if (bots.Count == 0)" in guard and "bots.Add(legacyPlayer2);" in guard,
          "T4 the legacy P2 fallback only runs when the squad manager returns no managed bot")

    batch = slice_method(flow, "private static async void ExecuteAllBotsShopVisitAsync(", "private static bool ShouldAbortShopVisit(")
    check(batch.startswith("") and "IsExecutingShopBatch = true;" in batch,
          "T4 IsExecutingShopBatch is raised for the whole multi-bot loop")
    check(batch.find("IsExecutingShopBatch = true;") < batch.find("await Task.Delay(150);"),
          "T4 the batch gate is raised BEFORE the first await (no vacuum window)")
    check("IsExecutingShopBatch = false;" in batch, "T4 the batch gate is restored in finally")
    check(batch.find("finally") < batch.find("IsExecutingShopBatch = false;"),
          "T4 the batch gate reset lives inside finally (never skipped on exception)")

    blacklist = slice_method(flow, "private static readonly string[] UnsafeBackgroundShopRelicIds", "public static bool IsShopRelicIdUnsafeForBackgroundPurchase(")
    check(bool(blacklist), "T4 interactive relic blacklist is locatable")
    missing = [rid for rid in INTERACTIVE_RELICS if f'"{rid}"' not in blacklist]
    check(not missing, f"T4 all {len(INTERACTIVE_RELICS)} v0.115.0 interactive <AfterObtained> relics are blacklisted (missing={missing})")
    check('"PANDORAS_BOX"' in blacklist and '"ORRERY"' in blacklist,
          "T4 the pre-existing blacklist entries are preserved (no regression)")
    pure_fn = slice_method(flow, "public static bool IsShopRelicIdUnsafeForBackgroundPurchase(", "public static bool IsShopRelicSafeForBackgroundPurchase(")
    check("if (string.IsNullOrEmpty(relicId))" in pure_fn and "return true;" in pure_fn,
          "T4 null/empty relic id fails closed")
    check("IsShopRelicSafeForBackgroundPurchase(RelicModel relic)" in flow,
          "T4 the RelicModel overload is kept for existing call sites")

    # =========================== red lines ===========================
    flow_tokens = ("?.", "?[", "nameof(", "out var ", "$" + '"')
    turn_tokens = ("?.", "nameof(", "out var ", "$" + '"')
    for tok in flow_tokens:
        check(tok not in flow, f"RED FlowAndRoomPatches.cs C# 5 safe (no '{tok}')")
    for tok in turn_tokens:
        check(tok not in turn, f"RED TurnCoordinator.cs C# 5 safe (no '{tok}')")
    check("??=" not in flow and "??=" not in turn, "RED no null-coalescing assignment (C# 5)")
    check("LocalContext.NetId = " in flow and flow.count("finally") > 0,
          "RED LocalContext.NetId swaps stay inside try/finally")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for forbidden in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(forbidden not in gs.stdout, f"RED frozen asset '{forbidden}' untouched in git status")

    onnx_pairs = []
    for src in sorted(ML_DIR.glob("*_fp16.onnx")):
        deployed = GAME_DLL.parent / src.name
        if deployed.exists():
            onnx_pairs.append((src, deployed))
    check(len(onnx_pairs) >= 6, f"RED found {len(onnx_pairs)} deployed fp16 macro models to verify")
    check(all(sha256_file(s) == sha256_file(d) for s, d in onnx_pairs),
          "RED every deployed .onnx model still byte-matches ml/alphadefect (weights untouched)")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          "RED dual-side AiTeammate.dll SHA256 identical (repo mod/ == game mods/; scratch/bin synced separately)")

    # =========================== compiled runtime harness ===========================
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5298Runner.cs"
    exe_path = scratch_bin / "Test5298Runner.exe"
    rc_path = scratch_bin / "Test5298Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{REPO_DLL}")
    build = subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        capture_output=True, text=True, check=False,
    )
    print(build.stdout)
    if build.stderr:
        print(build.stderr)
    check(build.returncode == 0, f"C# Test5298Runner compiles against AiTeammate.dll + sts2.dll (rc={build.returncode})")
    if build.returncode == 0:
        rc_path.write_text(
            json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
            encoding="utf-8",
        )
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, check=False)
        print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5298Runner exited rc={proc.returncode}")
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_298_shop_exit_barrier_and_pending_choice] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
