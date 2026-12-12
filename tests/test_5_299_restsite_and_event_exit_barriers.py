#!/usr/bin/env python3
"""Directive v1.2.0-M2.13 (#5.299) - all-room-type black-screen closure.

Root causes closed here (each verified against v0.115.0 sts2.dll IL):
  D1  RestSiteSynchronizer.ChooseOption (`<ChooseOption>d__31`, IL_02A6-02AC) returns WITHOUT
      calling `PlayerRestSite.completionTaskSource.SetResult()` whenever `Option.OnSelect()`
      resolves false. Mend/Evolve catch blocks used to return `Task.FromResult(false)` ->
      RestSiteRoom.Exit -> AfterAllRestSitesCompleted() awaited a TCS that never completed.
  D1b Loopback rooms had no rest-exit barrier: RestSiteBeforeLocalExitedPostfix is gated on
      HasHybridRealMultiplayerBots(), so a loopback bot could still hang the campfire.
  D2  RestSiteSynchronizer.BeginRestSite / NRestSiteRoom._Ready postfixes were unguarded; a throw
      escapes into EnterInternal and skips FadeIn().
  D3  MendRestSiteOption.CleanupPostfix was unguarded; a throw becomes ChooseOption's
      SetException and the room TCS is never completed.
  D4  TryEnsureActTransitionVotedByP2 hard-coded rs.Players[1]: 3P/4P squads never readied P3/P4.
  D5  EventRoom.Exit (`<Exit>d__19`, first await) -> EventSynchronizer.AwaitPendingOptionTasks()
      = await Task.WhenAll(_pendingOptionTasks); _pendingOptionTasks.Clear();  -> one hung bot
      option task locks the whole room transition forever.
  D6  `isRestoringRoomStackBase` is a captured local of RunManager+<EnterRoomInternal>d__229 and is
      handed to AbstractRoom.Enter(IRunState, bool): observe it there, never alter control flow.

T1 rest-site fallback + exit double insurance (static contract).
T2 event-exit fuse (runtime: injected 150ms timeout must return, clear and never throw).
T3 3P/4P act-transition vote coverage (static + runtime pure selector).
T4 red lines (frozen assets, no new direct GD.PrintErr on the touched paths, C# 5).

Static contract + sts2.dll metadata contract + compiled C# runtime harness.
"""

from __future__ import annotations

import hashlib
import json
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

REST = REPO / "src" / "RestSiteOptionPatches.cs"
FLOW = REPO / "src" / "FlowAndRoomPatches.cs"
DUO = REPO / "src" / "LocalDuoHost.cs"
MOD = REPO / "src" / "AiTeammateMod.cs"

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
    return src[start:end] if end > start else src[start:start + 12000]


CS_HARNESS = r"""
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

public class FakeEventSynchronizer
{
    public List<Task> _pendingOptionTasks = new List<Task>();
}

public static class Test5299Runner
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
        // ================= T1: sts2.dll metadata contract =================
        MethodInfo stsRestExit = typeof(MegaCrit.Sts2.Core.Rooms.RestSiteRoom).GetMethod("Exit",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(stsRestExit != null && stsRestExit.ReturnType == typeof(Task),
            "T1 sts2.dll RestSiteRoom.Exit(IRunState) exists and returns Task");

        MethodInfo stsEventExit = typeof(MegaCrit.Sts2.Core.Rooms.EventRoom).GetMethod("Exit",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(stsEventExit != null && stsEventExit.ReturnType == typeof(Task),
            "T1 sts2.dll EventRoom.Exit(IRunState) exists and returns Task");

        MethodInfo stsAwait = typeof(EventSynchronizer).GetMethod("AwaitPendingOptionTasks",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        Check(stsAwait != null && stsAwait.ReturnType == typeof(Task),
            "T1 sts2.dll EventSynchronizer.AwaitPendingOptionTasks() exists and returns Task");

        FieldInfo pendingField = typeof(EventSynchronizer).GetField("_pendingOptionTasks",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(pendingField != null && typeof(IList).IsAssignableFrom(pendingField.FieldType),
            "T1 EventSynchronizer._pendingOptionTasks is an IList (List<Task>) as assumed by the fuse");

        Type restSync = typeof(RestSiteSynchronizer);
        FieldInfo restSitesField = restSync.GetField("_restSites", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Check(restSitesField != null && typeof(IList).IsAssignableFrom(restSitesField.FieldType),
            "T1 RestSiteSynchronizer._restSites is an IList indexed by GetPlayerSlotIndex");

        Type playerRestSite = restSync.GetNestedType("PlayerRestSite", BindingFlags.Public | BindingFlags.NonPublic);
        FieldInfo tcsField = playerRestSite != null
            ? playerRestSite.GetField("completionTaskSource", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            : null;
        Check(tcsField != null, "T1 PlayerRestSite.completionTaskSource exists (the TCS the room awaits)");
        PropertyInfo tcsTaskProp = tcsField != null ? tcsField.FieldType.GetProperty("Task") : null;
        Check(tcsTaskProp != null && tcsTaskProp.PropertyType == typeof(Task),
            "T1 completionTaskSource.Task is the completeness probe (TaskCompletionSource, not a Task)");

        // ================= T1: barrier shape =================
        MethodInfo restPrefix = typeof(FlowPatches.RoomExitBarrierPatches).GetMethod("RestSiteRoomExitPrefix",
            BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(IRunState) }, null);
        Check(restPrefix != null && restPrefix.ReturnType == typeof(bool),
            "T1 RestSiteRoom.Exit Harmony prefix exists and returns bool");
        Check(restPrefix != null && restPrefix.GetCustomAttributes(typeof(AsyncStateMachineAttribute), false).Length == 0,
            "T1 the rest-exit barrier is synchronous (no await, safe inside a prefix)");

        MethodInfo eventPrefix = typeof(FlowPatches.RoomExitBarrierPatches).GetMethod("EventRoomExitPrefix",
            BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(IRunState) }, null);
        Check(eventPrefix != null && eventPrefix.ReturnType == typeof(bool),
            "T1 EventRoom.Exit Harmony prefix exists and returns bool");

        MethodInfo awaitPrefix = typeof(FlowPatches.RoomExitBarrierPatches).GetMethod("AwaitPendingOptionTasksPrefix",
            BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(EventSynchronizer), typeof(Task).MakeByRefType() }, null);
        Check(awaitPrefix != null && awaitPrefix.ReturnType == typeof(bool),
            "T1 AwaitPendingOptionTasks prefix takes (EventSynchronizer, ref Task) and returns bool");

        // ================= T1: completion-source decision =================
        TaskCompletionSource<bool> fresh = new TaskCompletionSource<bool>();
        Check(FlowCoordinator.IsRestSiteCompletionSourceIncomplete(fresh),
            "T1 a fresh TCS counts as INCOMPLETE (bot still owes the campfire)");
        fresh.SetResult(true);
        Check(!FlowCoordinator.IsRestSiteCompletionSourceIncomplete(fresh),
            "T1 a completed TCS counts as COMPLETE (no duplicate RestSiteSkippedMessage)");
        Check(FlowCoordinator.IsRestSiteCompletionSourceIncomplete(null),
            "T1 a null/unreadable source fails CLOSED (treated as incomplete)");

        // ================= T1: dedupe key (runGen|roomId|bot) =================
        Check(FlowCoordinator.ClaimRestExitBarrierKey("t5299|room1|bot=2"),
            "T1 rest-exit barrier key is claimed on the first pass (P2)");
        Check(FlowCoordinator.ClaimRestExitBarrierKey("t5299|room1|bot=3")
              && FlowCoordinator.ClaimRestExitBarrierKey("t5299|room1|bot=4"),
            "T1 4-player squad: P3 and P4 keys are claimed too (all managed bots released)");
        Check(!FlowCoordinator.ClaimRestExitBarrierKey("t5299|room1|bot=2"),
            "T1 replay is idempotent (one skip message per bot per visit)");
        Check(FlowCoordinator.ClaimRestExitBarrierKey("t5299|room2|bot=2"),
            "T1 a new rest room re-arms the barrier (key is runGen|roomId|bot)");

        // ================= T2: event-exit fuse =================
        FakeEventSynchronizer fake = new FakeEventSynchronizer();
        TaskCompletionSource<bool> stuck = new TaskCompletionSource<bool>();
        fake._pendingOptionTasks.Add(stuck.Task);
        IList pendingSnapshot = FlowCoordinator.ReadPendingEventOptionTasks(fake);
        Check(pendingSnapshot != null && pendingSnapshot.Count == 1,
            "T2 the fuse reads _pendingOptionTasks off the synchronizer");
        Check(FlowCoordinator.CountIncompleteTasks(pendingSnapshot) == 1,
            "T2 the hung task is detected as incomplete (prefix would take over)");

        DateTime started = DateTime.UtcNow;
        Task fuse = FlowCoordinator.AwaitPendingEventTasksWithFuseAsync(fake, pendingSnapshot, 150);
        bool finished = false;
        bool threw = false;
        try { finished = fuse.Wait(15000); }
        catch (Exception ex) { threw = true; Console.WriteLine("fuse threw: " + ex); }
        double elapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
        Check(finished && !threw, "T2 the fuse returns instead of hanging on a stuck task");
        Check(elapsedMs < 5000.0, "T2 the injected 150ms timeout is honoured (elapsed=" + elapsedMs.ToString("F0") + "ms)");
        Check(fake._pendingOptionTasks.Count == 0,
            "T2 the fuse clears _pendingOptionTasks (faithful to <AwaitPendingOptionTasks>d__46)");
        Check(fuse.Status == TaskStatus.RanToCompletion, "T2 no exception escapes the fuse");

        // healthy path: every task already completed -> still clears, no force-clear delay
        FakeEventSynchronizer healthy = new FakeEventSynchronizer();
        healthy._pendingOptionTasks.Add(Task.FromResult(true));
        IList healthyList = FlowCoordinator.ReadPendingEventOptionTasks(healthy);
        Check(FlowCoordinator.CountIncompleteTasks(healthyList) == 0,
            "T2 99.9% path: an all-completed list needs no takeover");
        DateTime healthyStart = DateTime.UtcNow;
        Task healthyFuse = FlowCoordinator.AwaitPendingEventTasksWithFuseAsync(healthy, healthyList, 8000);
        bool healthyDone = false;
        try { healthyDone = healthyFuse.Wait(15000); } catch { healthyDone = false; }
        double healthyMs = (DateTime.UtcNow - healthyStart).TotalMilliseconds;
        Check(healthyDone && healthyMs < 2000.0,
            "T2 a healthy list returns immediately (elapsed=" + healthyMs.ToString("F0") + "ms)");
        Check(healthy._pendingOptionTasks.Count == 0, "T2 a healthy pass still performs the vanilla Clear()");

        // zero intrusion: offline (not loopback) the prefix hands control back untouched
        Task untouched = null;
        bool ran = FlowPatches.RoomExitBarrierPatches.AwaitPendingOptionTasksPrefix(null, ref untouched);
        Check(ran && untouched == null,
            "T2 singleplayer/observer/hybrid path: prefix returns true and never assigns __result");
        Task untouched2 = null;
        bool ran2 = FlowPatches.RoomExitBarrierPatches.RestSiteRoomExitPrefix(null);
        Check(ran2, "T2 RestSiteRoom.Exit prefix ALWAYS returns true (vanilla await untouched)");

        // ================= T3: 3P/4P act-transition vote =================
        List<bool> fourReady = new List<bool> { true, false, false, false };
        int[] fourVoters = LocalDuoHost.SelectActTransitionVoterSlots(fourReady, new int[] { 1, 2, 3 }, true);
        Check(fourVoters.Length == 3 && fourVoters[0] == 1 && fourVoters[1] == 2 && fourVoters[2] == 3,
            "T3 4-player squad: P1 ready -> P2/P3/P4 ALL vote (no more P2-only hardcode)");
        Check(LocalDuoHost.SelectActTransitionVoterSlots(fourReady, new int[] { 1, 2, 3 }, false).Length == 0,
            "T3 4-player squad: P1 NOT ready -> nobody votes (#5.162 preserved)");

        List<bool> threeReady = new List<bool> { true, false, false };
        int[] threeVoters = LocalDuoHost.SelectActTransitionVoterSlots(threeReady, new int[] { 1, 2 }, true);
        Check(threeVoters.Length == 2, "T3 3-player squad: P2 and P3 both vote");

        List<bool> mixed = new List<bool> { true, true, false, false };
        int[] mixedVoters = LocalDuoHost.SelectActTransitionVoterSlots(mixed, new int[] { 1, 2, 3 }, true);
        Check(mixedVoters.Length == 2 && mixedVoters[0] == 2 && mixedVoters[1] == 3,
            "T3 already-ready bots are skipped (P2 voted, P3/P4 still owed)");
        int[] oobVoters = LocalDuoHost.SelectActTransitionVoterSlots(mixed, new int[] { 1, 2, 99 }, true);
        Check(oobVoters.Length == 1 && oobVoters[0] == 2,
            "T3 an out-of-range slot is ignored instead of throwing (only the owed bot votes)");
        Check(LocalDuoHost.SelectActTransitionVoterSlots(null, new int[] { 1 }, true).Length == 0
              && LocalDuoHost.SelectActTransitionVoterSlots(mixed, null, true).Length == 0,
            "T3 null ready-list / null slots fail safe (no vote, no throw)");
        Check(LocalDuoHost.ShouldVoteActTransition(true, false) && !LocalDuoHost.ShouldVoteActTransition(true, true)
              && !LocalDuoHost.ShouldVoteActTransition(false, false),
            "T3 #5.162 predicate kept: vote only on p1Ready && !botReady");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    for p in (REST, FLOW, DUO, MOD):
        check(p.exists(), f"src/{p.name} exists")
    check(STS2_DLL.exists(), "v0.115.0 sts2.dll is present for the metadata contract")

    rest = REST.read_text(encoding="utf-8")
    flow = FLOW.read_text(encoding="utf-8")
    duo = DUO.read_text(encoding="utf-8")
    mod = MOD.read_text(encoding="utf-8")

    # =========================== T1 static contract ===========================
    check("Task.FromResult(false)" not in rest,
          "T1 RestSiteOptionPatches.cs has ZERO Task.FromResult(false) fallbacks (D1)")
    check(rest.count("Task.FromResult(true)") >= 5,
          f"T1 every AI rest option prefix resolves true (found {rest.count('Task.FromResult(true)')}, expected >= 5)")

    mend_prefix = slice_method(rest, "public static bool Prefix(MendRestSiteOption __instance, ref Task<bool> __result)",
                               "public static void CleanupPostfix(")
    check(bool(mend_prefix), "T1 Mend Prefix is locatable")
    check('__result = Task.FromResult(true);' in mend_prefix,
          "T1 Mend catch fallback resolves TRUE (ChooseOption still completes the room)")
    check("BattleTraceRecorder.SafePrintErr(" in mend_prefix and "GD.PrintErr" not in mend_prefix,
          "T1 Mend Prefix logs through SafePrintErr only (no direct GD.PrintErr)")

    cleanup = slice_method(rest, "public static void CleanupPostfix(", "/// <summary>Lowest-HP living teammate")
    check(bool(cleanup), "T1 CleanupPostfix is locatable")
    check("try" in cleanup and "catch (Exception ex)" in cleanup,
          "T1 CleanupPostfix is fully wrapped in try-catch (D3)")
    check("BattleTraceRecorder.SafePrintErr(\"[AiTeammate][Rest] mend-cleanup-failed exception=\"" in cleanup,
          "T1 CleanupPostfix reports '[AiTeammate][Rest] mend-cleanup-failed exception=' via SafePrintErr")
    check("GD.PrintErr" not in cleanup, "T1 CleanupPostfix never calls Godot directly")

    evolve_prefix = slice_method(rest, "public static bool Prefix(EvolveRestSiteOption __instance, ref Task<bool> __result)",
                                 "private static async Task<bool> ExecuteAsync(Player owner)")
    check('__result = Task.FromResult(true);' in evolve_prefix,
          "T1 Evolve catch fallback resolves TRUE (D1)")
    check("GD.PrintErr" not in evolve_prefix, "T1 Evolve Prefix logs through SafePrintErr only")

    check("mend-auto-target exception" in rest and "SafePrintErr(\"[AiTeammate][Rest] mend-auto-target exception" in rest,
          "T1 Mend ExecuteAsync fault path also resolves true and logs via SafePrintErr")
    check("evolve-auto exception" in rest and "SafePrintErr(\"[AiTeammate][Rest] evolve-auto exception" in rest,
          "T1 Evolve ExecuteAsync fault path also resolves true and logs via SafePrintErr")

    begin_post = slice_method(flow, "public static void BeginRestSitePostfix()", "public static void RoomReadyPostfix()")
    check(bool(begin_post), "T1 BeginRestSitePostfix is locatable")
    check("try" in begin_post and "catch (Exception ex)" in begin_post and "BattleTraceRecorder.SafePrintErr(" in begin_post,
          "T1 BeginRestSitePostfix is wrapped in try-catch + SafePrintErr (D2)")
    room_post = slice_method(flow, "public static void RoomReadyPostfix()", "public static class EventRoomPatch")
    check(bool(room_post), "T1 RoomReadyPostfix is locatable")
    check("try" in room_post and "catch (Exception ex)" in room_post and "BattleTraceRecorder.SafePrintErr(" in room_post,
          "T1 RoomReadyPostfix is wrapped in try-catch + SafePrintErr (D2)")
    check("GD.PrintErr" not in begin_post and "GD.PrintErr" not in room_post,
          "T1 neither rest-site postfix calls Godot directly (skip FadeIn() risk removed)")

    barrier = slice_method(flow, "public static void EnsureAllManagedBotsRestSiteCompletedOnExit(string reason)",
                           "public static void EnsureAllManagedBotsEventChoicesResolvedOnExit(string reason)")
    check(bool(barrier), "T1 EnsureAllManagedBotsRestSiteCompletedOnExit body is locatable")
    check("if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())" in barrier,
          "T1 rest-exit barrier early-returns in observer mode AND vanilla singleplayer")
    check('ResolveAllPendingManagedBotChoices("RestSiteRoom.Exit");' in barrier,
          "T1 rest-exit barrier first converges the pending bot choices (mandated reason)")
    check("LocalDuoHost.IsLocalDuoHostActive" in barrier and "HybridRoomRoster.HasHybridRealMultiplayerBots()" in barrier,
          "T1 rest-exit barrier distinguishes loopback from hybrid rooms")
    check("LocalSquadManager5_209.GetManagedBotPlayers(runState)" in barrier,
          "T1 rest-exit barrier enumerates EVERY managed bot (P2/P3/P4)")
    check("if (!IsManagedBotRestSiteIncomplete(synchronizer, bot))" in barrier,
          "T1 only bots whose completionTaskSource.Task is incomplete are released")
    check("LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(bot.NetId, skip)" in flow,
          "T1 loopback release reuses EnqueueAndFlushLoopbackBotMessage")
    check("MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage" in flow,
          "T1 loopback payload is the engine's RestSiteSkippedMessage")
    check('ClaimRestExitBarrierKey(generation + "|" + roomId + "|bot=" + bot.NetId)' in barrier,
          "T1 idempotency key is runGen|roomId|botNetId")
    check('"[AiTeammate][Rest] rest-exit-barrier-skip owner=P{0} channel=loopback' in barrier,
          "T1 mandated log '[AiTeammate][Rest] rest-exit-barrier-skip owner=P{0} channel=loopback' is printed")
    check("rest-exit-barrier-pending" in barrier,
          "T1 hybrid rooms keep the M2.1 postfix (observation-only log, no unilateral skip)")
    check("GD.PrintErr" not in barrier, "T1 the rest-exit barrier never calls Godot directly")

    src_complete = slice_method(flow, "public static bool IsRestSiteCompletionSourceIncomplete(object completionTaskSource)",
                                "public static bool IsManagedBotRestSiteIncomplete(")
    check('GetProperty(\n\t\t\t\t\t"Task"' in src_complete or '"Task", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic' in src_complete,
          "T1 completeness probe really reads the Task property of the TaskCompletionSource")
    check("return !task.IsCompleted;" in src_complete,
          "T1 completeness probe is exactly completionTaskSource.Task.IsCompleted")
    check("return true;" in src_complete,
          "T1 an unreadable/missing source fails closed (still released)")

    hybrid = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();" in hybrid
          and "for (int i = 0; i < bots.Count; i++)" in hybrid,
          "T1 hybrid RestSiteBeforeLocalExitedPostfix already iterates EVERY registered bot (no generalization needed)")

    rest_prefix = slice_method(flow, "public static bool RestSiteRoomExitPrefix(IRunState runState)",
                               "public static bool EventRoomExitPrefix(IRunState runState)")
    check(bool(rest_prefix), "T1 RestSiteRoom.Exit prefix is locatable")
    check("__result" not in rest_prefix and "__runOriginal" not in rest_prefix,
          "T1 RestSiteRoom.Exit prefix never touches __result / __runOriginal")
    check("return true;" in rest_prefix and "return false;" not in rest_prefix,
          "T1 RestSiteRoom.Exit prefix ALWAYS returns true (never swallows the vanilla exit)")

    # =========================== T2 static contract ===========================
    await_prefix_cls = slice_method(flow, "public static bool AwaitPendingOptionTasksPrefix(",
                                    "public static class DeckUpgradePatch")
    check(bool(await_prefix_cls), "T2 AwaitPendingOptionTasks prefix is locatable")
    early_obs = await_prefix_cls.find("if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())")
    early_duo = await_prefix_cls.find("if (!LocalDuoHost.IsLocalDuoHostActive)")
    early_hybrid = await_prefix_cls.find("if (HybridRoomRoster.HasHybridRealMultiplayerBots())")
    takeover = await_prefix_cls.find("__result = FlowCoordinator.AwaitPendingEventTasksWithFuseAsync(")
    check(0 < early_obs < takeover and 0 < early_duo < takeover and 0 < early_hybrid < takeover,
          "T2 all three early-outs precede the takeover (observer / vanilla / hybrid keep return true)")
    check("if (pending == null || pending.Count == 0)" in await_prefix_cls
          and "if (FlowCoordinator.CountIncompleteTasks(pending) == 0)" in await_prefix_cls,
          "T2 the null / empty / all-completed path returns true (99.9% zero-intrusion)")
    check(await_prefix_cls.count("return true;") >= 4,
          "T2 every non-takeover path returns true")
    check("return false;" in await_prefix_cls and '"event-exit-fuse-timeout"' in flow,
          "T2 the takeover path returns false after arming the fuse")

    fuse = slice_method(flow, "public static async Task AwaitPendingEventTasksWithFuseAsync(object synchronizer, IList pendingTasks, int timeoutMs)",
                        "private static void ObserveEventTaskFaults(")
    check(bool(fuse), "T2 AwaitPendingEventTasksWithFuseAsync is locatable")
    check("await Task.WhenAny(all, delay).ConfigureAwait(false)" in fuse,
          "T2 the fuse is await Task.WhenAny(WhenAll(snapshot), Task.Delay(timeout))")
    check("int waitMs = timeoutMs > 0 ? timeoutMs : EventExitFuseMilliseconds;" in fuse,
          "T2 the timeout is injectable (150ms for the harness, 8000ms in game)")
    check('ResolveAllPendingManagedBotChoices("event-exit-fuse-timeout")' in fuse,
          "T2 on timeout every managed bot choice is force-resolved")
    check('"[AiTeammate][Event] event-pending-task-force-cleared count={0}"' in fuse,
          "T2 mandated log 'event-pending-task-force-cleared count={0}' is printed")
    check("finally" in fuse and "ClearPendingEventOptionTasks(synchronizer);" in fuse,
          "T2 _pendingOptionTasks.Clear() runs on BOTH paths (faithful to the original IL)")
    check("ObserveEventTaskFaults(all)" in fuse,
          "T2 a faulted WhenAll is observed instead of being dropped")
    check("GD.PrintErr" not in fuse, "T2 the fuse never calls Godot directly (pools on another thread)")

    # =========================== T3 static contract ===========================
    vote = slice_method(duo, "public static bool TryEnsureActTransitionVotedByP2()", "private static CardModel ExtractCardModelFromHolder(")
    check(bool(vote), "T3 TryEnsureActTransitionVotedByP2 is locatable")
    check("LocalSquadManager5_209.GetManagedBotPlayers(rs)" in vote,
          "T3 the loopback vote enumerates every managed bot (P2/P3/P4)")
    check("SelectActTransitionVoterSlots(readyPlayers, botSlots, p1Ready)" in vote,
          "T3 the vote decision goes through the pure slot selector")
    check("sync.OnPlayerReady(bot, actIdx)" in vote and "sync.OnPlayerReady(p2, actIdx)" not in vote,
          "T3 OnPlayerReady is invoked per managed bot, no longer hard-coded on P2")
    check("if (bots.Count == 0 && p2 != null) bots.Add(p2);" in vote,
          "T3 the legacy P2 fallback only runs when the squad manager returns no bot")
    check("rs.GetPlayerSlotIndex(bots[i])" in vote,
          "T3 each bot is addressed through RunState.GetPlayerSlotIndex")
    check("HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(actIdx)" in vote,
          "T3 the hybrid branch still delegates to TryVoteActChangeForAllHybridBots")
    check(vote.find("HasHybridRealMultiplayerBots()") < vote.find("GetManagedBotPlayers(rs)"),
          "T3 the hybrid branch stays ahead of the loopback roster loop")

    selector = slice_method(duo, "public static int[] SelectActTransitionVoterSlots(", "private static bool ReadActReadyFlag(")
    check(bool(selector), "T3 SelectActTransitionVoterSlots is locatable")
    check("if (!p1Ready || readyPlayers == null" in selector,
          "T3 the selector refuses to vote whenever P1 is not ready")
    check("ShouldVoteActTransition(p1Ready, ready)" in selector,
          "T3 the selector reuses the #5.162 predicate (p1Ready && !botReady)")
    check("if (slot < 0 || slot >= readyPlayers.Count) continue;" in selector,
          "T3 an out-of-range slot is skipped instead of throwing")

    # =========================== T1 patch installation ===========================
    check('AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.RestSiteRoom), "Exit", new Type[] { typeof(MegaCrit.Sts2.Core.Runs.IRunState) })' in mod,
          "T1 Harmony patch is installed on RestSiteRoom.Exit at init")
    check('AccessTools.Method(typeof(MegaCrit.Sts2.Core.Rooms.EventRoom), "Exit", new Type[] { typeof(MegaCrit.Sts2.Core.Runs.IRunState) })' in mod,
          "T1 Harmony patch is installed on EventRoom.Exit at init")
    check('AccessTools.Method(eventSyncType, "AwaitPendingOptionTasks", Type.EmptyTypes)' in mod,
          "T1 Harmony patch is installed on EventSynchronizer.AwaitPendingOptionTasks at init")

    # =========================== D6 observation ===========================
    enter_prefix = slice_method(flow, "public static void AbstractRoomEnterPrefix(AbstractRoom __instance, bool isRestoringRoomStackBase)",
                               "public static void AbstractRoomEnterPostfix(")
    check("bool isRestoringRoomStackBase" in enter_prefix,
          "D6 the restore flag is read where it really exists (AbstractRoom.Enter(IRunState, bool))")
    check("if (isRestoringRoomStackBase)" in enter_prefix and "LogRoomStackRestoreUnsupported(__instance);" in enter_prefix,
          "D6 the restore path only logs")
    warn = slice_method(flow, "public static bool IsRoomStackRestoreUnsupportedRoom(AbstractRoom room)", "public static class RoomEnterLifecyclePatches")
    check('"[AiTeammate][Flow] room-stack-restore-unsupported room={0}"' in warn,
          "D6 mandated log 'room-stack-restore-unsupported room={0}' is printed")
    check("(room is CombatRoom) || (room is RestSiteRoom) || (room is MerchantRoom)" in warn,
          "D6 only Combat/RestSite/Merchant rooms are reported")
    check("__result" not in enter_prefix and "__runOriginal" not in enter_prefix,
          "D6 the observation never alters the vanilla control flow")

    # =========================== red lines ===========================
    def strip_comments(text: str) -> str:
        out = []
        for line in text.splitlines():
            stripped = line.lstrip()
            if stripped.startswith("//"):
                continue
            out.append(line)
        return "\n".join(out)

    for name, text in (("FlowAndRoomPatches.cs", flow), ("LocalDuoHost.cs", duo), ("RestSiteOptionPatches.cs", rest)):
        code_only = strip_comments(text)
        for tok in ("?.", "??=", "nameof(", "out var ", "$\""):
            check(tok not in code_only, f"RED {name} C# 5 safe (no '{tok}' outside comments)")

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
          "RED dual-side AiTeammate.dll SHA256 identical (repo mod/ == game mods/)")

    # =========================== compiled runtime harness ===========================
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    # The harness lives in scratch/bin, so the CLR probes that directory before our resolver:
    # make sure the copy there is the freshly built assembly (build.ps1 can abort early).
    stale_dll = scratch_bin / "AiTeammate.dll"
    if REPO_DLL.exists() and (not stale_dll.exists() or sha256_file(stale_dll) != sha256_file(REPO_DLL)):
        stale_dll.write_bytes(REPO_DLL.read_bytes())
    check(stale_dll.exists() and sha256_file(stale_dll) == sha256_file(REPO_DLL),
          "scratch/bin/AiTeammate.dll matches mod/AiTeammate.dll (harness probes the app dir first)")

    cs_path = scratch_bin / "Test5299Runner.cs"
    exe_path = scratch_bin / "Test5299Runner.exe"
    rc_path = scratch_bin / "Test5299Runner.runtimeconfig.json"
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
    check(build.returncode == 0, f"C# Test5299Runner compiles against AiTeammate.dll + sts2.dll (rc={build.returncode})")
    if build.returncode == 0:
        rc_path.write_text(
            json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
            encoding="utf-8",
        )
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, check=False)
        print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5299Runner exited rc={proc.returncode}")
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_299_restsite_and_event_exit_barriers] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
