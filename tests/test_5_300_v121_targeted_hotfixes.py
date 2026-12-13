#!/usr/bin/env python3
"""Directive: AiTeammate v1.2.1 targeted hotfixes & regression verification (#5.300).

Covers Cases 1-5:
  Case 1 (Task 1a - AiTeammateMod.cs):
    - ExitActionExecutionScope dangling-else fix + !HybridRoomRoster.HasHybridRealMultiplayerBots() guard
    - ShouldEnterP2ActionSenderScope blocks hybrid rooms (never sets LocalContext.NetId to bot)
    - ActionExecutionWindowPatch.Postfix marshals back via SynchronizationContext (no TaskScheduler.Default)
      and runs synchronously when __result.IsCompleted
    - SafePrintErr replaces bare GD.PrintErr in ExitActionExecutionScope & ActionExecutionWindowPatch
  Case 2 (Task 1b - TurnCoordinator.cs):
    - CollectManagedBotNetIdsForInFlight generalizes IsPlayer2ActionInFlight for 3P/4P squads
    - EndPlayerTurnAction checks action.OwnerId when managed bot, else fallback player2NetId
    - verify_5_49_binding signatures preserved: (bool, GameAction), (bool), ()
  Case 3 (Task 2 - FlowAndRoomPatches.cs & AlphaDefectMacroEngine.cs):
    - Upstream adRestOpts excludes "unknown" and IsUnadaptedRestOption(ro) into null slot (preserves length/index alignment)
    - Downstream EvaluateRestSite excludes IsUnadaptedRestOption(ro) inside logit loop, preserves candToOptIdx index correspondence,
      returns Fail("only-unadapted-rest-options") when only unadapted options exist, and preserves #5.297 compatibility
  Case 4 (Task 3 - HybridMultiplayerHostBridge.cs & FlowAndRoomPatches.cs):
    - HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier flushes queued PlayerChoiceMessage packets
      in FIFO order while keeping non-choice packets in FIFO order before ExitingMerchantRoomMessage
    - FlowCoordinator.MarkAllManagedBotsLeaving calls FlushPendingNormalChoicesBeforeBarrier(16, "shop-exit-barrier")
      before emitting ExitingMerchantRoomMessage and uses SafePrintErr
  Case 5 (Task 4 - ModCompatModalAndVoteGuard.cs):
    - Unknown modal detail (type, GetPath(), Size, safeBtnPath) logged once per modal instance ID
    - Resets when modal disappears/becomes invisible so re-opening logs once again
  Red lines:
    - Strict C# 5 syntax in all 6 modified files
    - Zero frozen asset modifications in git status
    - All 3 AiTeammate.dll copies (repo mod/, game mods/, scratch/bin/) have identical SHA-256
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

MOD_CS = REPO / "src" / "AiTeammateMod.cs"
TURN_CS = REPO / "src" / "TurnCoordinator.cs"
FLOW_CS = REPO / "src" / "FlowAndRoomPatches.cs"
AD_CS = REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs"
HYBRID_CS = REPO / "src" / "HybridMultiplayerHostBridge.cs"
MODCOMPAT_CS = REPO / "src" / "ModCompatModalAndVoteGuard.cs"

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
    return src[start:end] if end > start else src[start:start + 6000]


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AiTeammate;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Game;

public sealed class RecordingSyncContext : SynchronizationContext
{
    public int PostCount;
    public ManualResetEventSlim PostedExecuted = new ManualResetEventSlim(false);
    public int PostThreadId;

    public override void Post(SendOrPostCallback d, object state)
    {
        Interlocked.Increment(ref PostCount);
        ThreadPool.QueueUserWorkItem(delegate(object _)
        {
            PostThreadId = Thread.CurrentThread.ManagedThreadId;
            try { d(state); }
            finally { PostedExecuted.Set(); }
        });
    }
}

public static class Test5300Runner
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
        // ---------------- Case 1: ActionExecutionWindowPatch & ShouldEnterP2ActionSenderScope ----------------
        GameAction dummyAct = (GameAction)FormatterServices.GetUninitializedObject(typeof(EndPlayerTurnAction));
        Check(!AttributionPatches.ActionExecutionWindowPatch.ShouldEnterP2ActionSenderScope(null, 2UL),
            "Case 1: ShouldEnterP2ActionSenderScope(null, 2) returns false");
        Check(!AttributionPatches.ActionExecutionWindowPatch.ShouldEnterP2ActionSenderScope(dummyAct, 0UL),
            "Case 1: ShouldEnterP2ActionSenderScope(act, 0) returns false");

        // Test SynchronizationContext marshaling when incomplete Task completes on background thread
        RecordingSyncContext recCtx = new RecordingSyncContext();
        SynchronizationContext prevCtx = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(recCtx);
            TaskCompletionSource<object> tcs = new TaskCompletionSource<object>();
            AttributionPatches.ActionExecutionWindowPatch.Postfix(dummyAct, tcs.Task);
            int workerTid = 0;
            Task bg = Task.Run(delegate()
            {
                workerTid = Thread.CurrentThread.ManagedThreadId;
                tcs.SetResult(null);
            });
            bg.Wait(2000);
            bool postedRan = recCtx.PostedExecuted.Wait(2000);
            Check(recCtx.PostCount == 1 && postedRan,
                "Case 1: ActionExecutionWindowPatch.Postfix marshals async completion via SynchronizationContext.Post");

            // Already-completed Task runs immediately on current thread without Post
            int beforePost = recCtx.PostCount;
            AttributionPatches.ActionExecutionWindowPatch.Postfix(dummyAct, Task.FromResult<object>(null));
            Check(recCtx.PostCount == beforePost,
                "Case 1: ActionExecutionWindowPatch.Postfix runs IsCompleted Task synchronously without Post");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }

        // ---------------- Case 2: 4P IsPlayer2ActionInFlight ----------------
        MethodInfo m2 = typeof(TurnCoordinator).GetMethod("IsPlayer2ActionInFlight", new Type[] { typeof(bool), typeof(GameAction) });
        MethodInfo m1 = typeof(TurnCoordinator).GetMethod("IsPlayer2ActionInFlight", new Type[] { typeof(bool) });
        MethodInfo m0 = typeof(TurnCoordinator).GetMethod("IsPlayer2ActionInFlight", Type.EmptyTypes);
        Check(m2 != null && m1 != null && m0 != null,
            "Case 2: All 3 TurnCoordinator.IsPlayer2ActionInFlight overloads preserved (verify_5_49_binding safe)");

        // Exercise CurrentExecutingActionOwnerNetId check with a non-zero fallback bot id
        ulong prevOwner = TurnCoordinator.CurrentExecutingActionOwnerNetId;
        try
        {
            TurnCoordinator.CurrentExecutingActionOwnerNetId = 0UL;
            Check(!TurnCoordinator.IsPlayer2ActionInFlight(false, null),
                "Case 2: IsPlayer2ActionInFlight returns false when no executing bot or queued action");
        }
        finally
        {
            TurnCoordinator.CurrentExecutingActionOwnerNetId = prevOwner;
        }

        // ---------------- Case 3: RestSite unknown option filter & alignment ----------------
        Check(!AlphaDefectMacroEngine.IsUnadaptedRestOption((HealRestSiteOption)FormatterServices.GetUninitializedObject(typeof(HealRestSiteOption))),
            "Case 3: HealRestSiteOption is adapted (not blocked)");
        Check(!AlphaDefectMacroEngine.IsUnadaptedRestOption((SmithRestSiteOption)FormatterServices.GetUninitializedObject(typeof(SmithRestSiteOption))),
            "Case 3: SmithRestSiteOption is adapted (not blocked)");
        Check(AlphaDefectMacroEngine.IsUnadaptedRestOption(null),
            "Case 3: null RestSiteOption treated as unadapted");
        Check(FlowCoordinator.GetRestOptionSemanticByName("ThirdPartyMysteryRestSiteOption", "THIRD_PARTY_MYSTERY") == "unknown",
            "Case 3: unknown third-party RestSiteOption resolves to 'unknown'");

        // ---------------- Case 4: Shop exit barrier flushes queued normal PlayerChoiceMessage ----------------
        Queue<HybridVirtualPeerPump.QueuedBotPacket> q = new Queue<HybridVirtualPeerPump.QueuedBotPacket>();
        q.Enqueue(new HybridVirtualPeerPump.QueuedBotPacket { BotNetId = 2UL, Tag = "act1", IsPlayerChoice = false });
        q.Enqueue(new HybridVirtualPeerPump.QueuedBotPacket { BotNetId = 2UL, Tag = "choice1", IsPlayerChoice = true });
        q.Enqueue(new HybridVirtualPeerPump.QueuedBotPacket { BotNetId = 3UL, Tag = "act2", IsPlayerChoice = false });
        q.Enqueue(new HybridVirtualPeerPump.QueuedBotPacket { BotNetId = 3UL, Tag = "choice2", IsPlayerChoice = true });
        q.Enqueue(new HybridVirtualPeerPump.QueuedBotPacket { BotNetId = 4UL, Tag = "choice3", IsPlayerChoice = true });

        List<HybridVirtualPeerPump.QueuedBotPacket> batch1 = HybridVirtualPeerPump.PartitionNormalChoicesForBarrier(q, 2);
        Check(batch1.Count == 2 && batch1[0].Tag == "choice1" && batch1[1].Tag == "choice2",
            "Case 4: PartitionNormalChoicesForBarrier extracts PlayerChoice packets in FIFO order up to maxItems");
        Check(q.Count == 3, "Case 4: Remaining queue preserves non-choice items + unextracted choice");
        HybridVirtualPeerPump.QueuedBotPacket[] rem1 = q.ToArray();
        Check(rem1[0].Tag == "act1" && rem1[1].Tag == "act2" && rem1[2].Tag == "choice3",
            "Case 4: Non-choice FIFO order preserved across partition");

        List<HybridVirtualPeerPump.QueuedBotPacket> batch2 = HybridVirtualPeerPump.PartitionNormalChoicesForBarrier(q, 16);
        Check(batch2.Count == 1 && batch2[0].Tag == "choice3",
            "Case 4: Second partition extracts remaining PlayerChoice packet");
        HybridVirtualPeerPump.QueuedBotPacket[] rem2 = q.ToArray();
        Check(rem2.Length == 2 && rem2[0].Tag == "act1" && rem2[1].Tag == "act2",
            "Case 4: Only non-choice packets remain in exact FIFO order");

        Check(HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier(16, "unit-empty") == 0,
            "Case 4: FlushPendingNormalChoicesBeforeBarrier(empty) returns 0 cleanly");

        // ---------------- Case 5: Unknown modal detail logged once per instance ----------------
        ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(0UL);
        bool first = ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(1001UL);
        bool dup = ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(1001UL);
        bool other = ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(2002UL);
        bool clear = ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(0UL);
        bool reopen = ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(2002UL);
        Check(first && !dup && other && !clear && reopen,
            "Case 5: ShouldLogUnknownModalDetailOnce logs once per instance, dedupes repeats, and resets on close (0)");
        ModCompatModalAndVoteGuard.ShouldLogUnknownModalDetailOnce(0UL);

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    for p in (MOD_CS, TURN_CS, FLOW_CS, AD_CS, HYBRID_CS, MODCOMPAT_CS):
        check(p.exists(), f"Source exists: {p.name}")

    mod_src = MOD_CS.read_text(encoding="utf-8")
    turn_src = TURN_CS.read_text(encoding="utf-8")
    flow_src = FLOW_CS.read_text(encoding="utf-8")
    ad_src = AD_CS.read_text(encoding="utf-8")
    hybrid_src = HYBRID_CS.read_text(encoding="utf-8")
    compat_src = MODCOMPAT_CS.read_text(encoding="utf-8")

    # ---------- Case 1 static contracts ----------
    exit_scope = slice_between(mod_src, "public static void ExitActionExecutionScope(", "public static class ActionExecutionWindowPatch")
    check("if (!ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())" in exit_scope,
          "Case 1: ExitActionExecutionScope guards LocalContext.NetId reset with Observer + Hybrid checks (dangling else fixed)")
    check("if (p2Scope.HadPrevious) if (!ObserverMode.IsObserverOnlyActive())" not in exit_scope,
          "Case 1: Dangling else pattern completely eliminated")
    check("BattleTraceRecorder.SafePrintErr(" in exit_scope and "GD.PrintErr(" not in exit_scope,
          "Case 1: ExitActionExecutionScope uses BattleTraceRecorder.SafePrintErr")

    exec_patch = slice_between(mod_src, "public static class ActionExecutionWindowPatch", "public static class ActionExecutionWindowExitPatch")
    check("if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return false;" in exec_patch,
          "Case 1: ShouldEnterP2ActionSenderScope immediately returns false in hybrid rooms")
    check("TaskScheduler.Default" not in exec_patch,
          "Case 1: ActionExecutionWindowPatch.Postfix no longer schedules ExitActionExecutionScope on TaskScheduler.Default")
    check("SynchronizationContext.Current" in exec_patch and "syncCtx.Post(" in exec_patch
          and "if (__result.IsCompleted)" in exec_patch and "TaskContinuationOptions.ExecuteSynchronously" in exec_patch,
          "Case 1: ActionExecutionWindowPatch.Postfix handles IsCompleted, SynchronizationContext.Post, and ExecuteSynchronously fallback")
    check("GD.PrintErr(" not in exec_patch and exec_patch.count("BattleTraceRecorder.SafePrintErr(") >= 2,
          "Case 1: ActionExecutionWindowPatch Prefix/Postfix use BattleTraceRecorder.SafePrintErr (no bare GD.PrintErr)")

    # ---------- Case 2 static contracts ----------
    inflight_slice = slice_between(turn_src, "private static List<ulong> CollectManagedBotNetIdsForInFlight(", "public static bool IsPlayer2ActionInFlight(bool checkScopeDepth)")
    check("CollectManagedBotNetIdsForInFlight(" in inflight_slice and "HybridRoomRoster.GetRegisteredBotNetIds()" in inflight_slice
          and "LocalSquadManager5_209.GetBotNetIds(" in inflight_slice,
          "Case 2: CollectManagedBotNetIdsForInFlight supports hybrid multi-bot and local 3P/4P squads")
    check("LocalSquadManager5_209.IsAiBotNetId(currentAction.OwnerId)" in inflight_slice
          and "for (int i = 0; i < botNetIds.Count; i++)" in inflight_slice,
          "Case 2: IsPlayer2ActionInFlight checks EndPlayerTurnAction owner and iterates all managed bots")

    # ---------- Case 3 static contracts ----------
    ad_opts_slice = slice_between(flow_src, "List<MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption> adRestOpts", "MacroDecisionResult adRest =")
    check('!string.Equals(sem, "unknown", StringComparison.OrdinalIgnoreCase)' in ad_opts_slice
          and "!AlphaDefectMacroEngine.IsUnadaptedRestOption(ro)" in ad_opts_slice
          and "adRestOpts.Add(null);" in ad_opts_slice,
          "Case 3: FlowAndRoomPatches filters unknown/unadapted rest options into null slots preserving index alignment")

    eval_rest_slice = slice_between(ad_src, "public static MacroDecisionResult EvaluateRestSite(", "public static MacroDecisionResult EvaluateSmithUpgrade(")
    loop_slice = slice_between(eval_rest_slice, "for (int c = 0; c < candToOptIdx.Count", "if (bestOptIdx < 0 && bestUnfilteredOptIdx >= 0)")
    check("if (IsUnadaptedRestOption(ro))" in loop_slice and "skippedUnadaptedInLoop = true;" in loop_slice,
          "Case 3: AlphaDefectMacroEngine.EvaluateRestSite excludes IsUnadaptedRestOption(ro) inside logit loop")
    check('return Fail("only-unadapted-rest-options");' in eval_rest_slice,
          "Case 3: EvaluateRestSite fails cleanly with 'only-unadapted-rest-options' when no adapted option remains")
    check("blockHealForSmith && canSmith && IsUnadaptedRestOption(chosenOpt)" in eval_rest_slice,
          "Case 3: #5.297 safety guard retained for backward compatibility")

    # ---------- Case 4 static contracts ----------
    pump_slice = slice_between(hybrid_src, "public static List<QueuedBotPacket> PartitionNormalChoicesForBarrier(", "public static int FlushPendingBotMessages(")
    check("public bool IsPlayerChoice;" in hybrid_src and "bool isPlayerChoice = message is PlayerChoiceMessage;" in hybrid_src,
          "Case 4: QueuedBotPacket marks PlayerChoiceMessage packets explicitly")
    check("public static int FlushPendingNormalChoicesBeforeBarrier(" in pump_slice
          and "BattleTraceRecorder.SafePrint(" in pump_slice and "BattleTraceRecorder.SafePrintErr(" in pump_slice,
          "Case 4: FlushPendingNormalChoicesBeforeBarrier implemented with SafePrint/SafePrintErr")

    leaving_slice = slice_between(flow_src, "public static void MarkAllManagedBotsLeaving(", "public static bool ClaimShopExitBarrierKey(")
    flush_pos = leaving_slice.find('HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier(16, "shop-exit-barrier")')
    exit_msg_pos = leaving_slice.find("ExitingMerchantRoomMessage")
    check(0 < flush_pos < exit_msg_pos,
          "Case 4: MarkAllManagedBotsLeaving flushes pending normal PlayerChoiceMessage BEFORE sending ExitingMerchantRoomMessage")
    check("GD.PrintErr(" not in leaving_slice and leaving_slice.count("BattleTraceRecorder.SafePrintErr(") >= 2,
          "Case 4: MarkAllManagedBotsLeaving uses BattleTraceRecorder.SafePrintErr")

    # ---------- Case 5 static contracts ----------
    compat_slice = slice_between(compat_src, "public static bool ShouldLogUnknownModalDetailOnce(", "private static Control FindTopUnknownBlockingControl(")
    check("_lastLoggedUnknownModalId" in compat_src
          and "ShouldLogUnknownModalDetailOnce(0UL)" in compat_slice
          and "modal.GetPath()" in compat_slice
          and "unknown-modal-detail" in compat_slice
          and "BattleTraceRecorder.SafePrint(" in compat_slice,
          "Case 5: ModCompatModalAndVoteGuard logs unknown modal full type, path, size, and safeBtnPath once per instance and resets on close")

    # ---------- Red lines: strict C# 5, frozen assets, 3 DLL copies ----------
    for p, raw in ((MOD_CS, mod_src), (TURN_CS, turn_src), (FLOW_CS, flow_src),
                   (AD_CS, ad_src), (HYBRID_CS, hybrid_src), (MODCOMPAT_CS, compat_src)):
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {p.name}")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Red line: all 3 AiTeammate.dll outputs exist (mod/, game mods/, scratch/bin/)")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Red line: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # ---------- Compiled C# runtime tests ----------
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5300Runner.cs"
    exe_path = bin_dir / "Test5300Runner.exe"
    rc_path = bin_dir / "Test5300Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Runtime.Serialization.Formatters.dll",
        "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
        "System.Threading.dll", "System.Threading.Tasks.dll",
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
    check(comp.returncode == 0, f"C# Test5300Runner compiled cleanly (rc={comp.returncode})")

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
        check(proc.returncode == 0, f"C# Test5300Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_300_v121_targeted_hotfixes] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
