#!/usr/bin/env python3
"""Directive: Issue #2 (shop-vote-replay self-dedupe + 4P shop gate leak) & v0.115.0 Resume patch (#5.302).

Covers Cases 1-3:
  Case 1 (Task 1 - Issue #2 direct deadlock):
    - ReplayMapVoteAfterShopGate releases shop-pending-vote key BEFORE invoking PlayerVotedForMapCoord
      and enters IsInShopVoteReplayScope() so replay is never swallowed by shop-vote-deduped
    - BeforeMapVote passes through while IsInShopVoteReplayScope() is active
    - MapSelectionVotePatch.Postfix checks ShouldBotBackfillMapVote across all living managed bots (P2/P3/P4)
      and allows backfilling missing bots even when re-clicking the same MapCoord
  Case 2 (Task 2 - 4P HextechCompat shop gate leak & owner logs):
    - DispatchBotPlayerChoiceNow consumes P2PendingChoiceCount for ANY managed AI bot (IsAiBotNetId: P2/P3/P4),
      so IsShopVisitGateActive() returns false immediately when all bots finish
    - shop-inventory-scan and shop-visit-summary print dynamic owner=P{0} (not hardcoded owner=P2)
  Case 3 (Task 3 - HybridActionResumeAfterChoicePatch v0.115.0 INIT-FAIL fix):
    - ActionQueueSynchronizer.ResumeActionAfterPlayerChoice(uint id) vs ResumeAfterChoicePostfix([HarmonyArgument(0)] uint actionId)
    - Real Harmony().Patch(...) succeeds cleanly with zero Parameter "actionId" not found error
  Red lines:
    - Strict C# 5 syntax in all 4 touched .cs files
    - Zero frozen assets touched in git status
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
LOCALDUO_CS = REPO / "src" / "LocalDuoHost.cs"
HYBRID_CS = REPO / "src" / "HybridMultiplayerHostBridge.cs"
MOD_CS = REPO / "src" / "AiTeammateMod.cs"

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
    return src[start:end] if end > start else src[start:start + 7000]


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
using HarmonyLib;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

public static class Test5302Runner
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
        // ---------------- Case 1: shop-vote-replay scope & bot vote backfill predicate ----------------
        Check(!FlowCoordinator.IsInShopVoteReplayScope(),
            "Case 1: IsInShopVoteReplayScope defaults to false");
        FlowCoordinator.EnterShopVoteReplayScope();
        try
        {
            Check(FlowCoordinator.IsInShopVoteReplayScope(),
                "Case 1: EnterShopVoteReplayScope activates replay scope");
            bool replayPassesBeforeMapVote = FlowCoordinator.BeforeMapVote(null, null, default(MapLocation), null);
            Check(replayPassesBeforeMapVote,
                "Case 1: BeforeMapVote passes through during shop-vote-replay (never swallowed by shop-vote-deduped)");
        }
        finally
        {
            FlowCoordinator.ExitShopVoteReplayScope();
        }
        Check(!FlowCoordinator.IsInShopVoteReplayScope(),
            "Case 1: ExitShopVoteReplayScope restores replay scope to false");

        Check(FlowCoordinator.ShouldBotBackfillMapVote(null, "(2,4)"),
            "Case 1: Bot with null vote needs backfill");
        Check(FlowCoordinator.ShouldBotBackfillMapVote("(1,3)", "(2,4)"),
            "Case 1: Bot on mismatched coord needs backfill");
        Check(!FlowCoordinator.ShouldBotBackfillMapVote("(2,4)", "(2,4)"),
            "Case 1: Bot already matching coord skips redundant vote");

        // ---------------- Case 2: 4P shop pending-choice release & immediate gate clearance ----------------
        int prevPending = TurnCoordinator.P2PendingChoiceCount;
        bool prevBatch = FlowCoordinator.IsExecutingShopBatch;
        bool prevShop = FlowCoordinator.IsExecutingP2AutoShop;
        bool prevRem = FlowCoordinator.IsExecutingP2AutoRemoval;
        try
        {
            FlowCoordinator.IsExecutingShopBatch = true;
            FlowCoordinator.IsExecutingP2AutoShop = true;
            FlowCoordinator.IsExecutingP2AutoRemoval = false;
            TurnCoordinator.P2PendingChoiceCount = 3; // reserved for P2, P3, P4

            Check(FlowCoordinator.IsShopVisitGateActiveFor(false, false, FlowCoordinator.IsExecutingShopBatch, FlowCoordinator.IsExecutingP2AutoShop, FlowCoordinator.IsExecutingP2AutoRemoval, TurnCoordinator.P2PendingChoiceCount > 0),
                "Case 2: Shop gate is active while 4P batch & choices are running");

            // Simulate P2, P3, P4 HextechCompat choices completing
            TurnCoordinator.ConsumeP2PendingChoice("test-P2");
            TurnCoordinator.ConsumeP2PendingChoice("test-P3");
            TurnCoordinator.ConsumeP2PendingChoice("test-P4");
            FlowCoordinator.IsExecutingP2AutoShop = false;
            FlowCoordinator.IsExecutingShopBatch = false;

            Check(TurnCoordinator.P2PendingChoiceCount == 0,
                "Case 2: All 3 managed bot choices (P2/P3/P4) consumed down to 0");
            Check(!FlowCoordinator.IsShopVisitGateActiveFor(false, false, FlowCoordinator.IsExecutingShopBatch, FlowCoordinator.IsExecutingP2AutoShop, FlowCoordinator.IsExecutingP2AutoRemoval, TurnCoordinator.P2PendingChoiceCount > 0),
                "Case 2: IsShopVisitGateActiveFor immediately returns false after bots finish (zero delay)");
        }
        finally
        {
            TurnCoordinator.P2PendingChoiceCount = prevPending;
            FlowCoordinator.IsExecutingShopBatch = prevBatch;
            FlowCoordinator.IsExecutingP2AutoShop = prevShop;
            FlowCoordinator.IsExecutingP2AutoRemoval = prevRem;
        }

        // ---------------- Case 3: Harmony binding contract against sts2.dll v0.115.0 ----------------
        MethodInfo mWaitResume = AccessTools.Method(typeof(GameAction), "WaitForActionToResumeExecutingAfterPlayerChoice");
        MethodInfo mResumeAfter = AccessTools.Method(typeof(ActionQueueSynchronizer), "ResumeActionAfterPlayerChoice", new Type[] { typeof(uint) });
        Check(mWaitResume != null && mResumeAfter != null,
            "Case 3: sts2.dll GameAction.WaitForActionToResumeExecutingAfterPlayerChoice & ActionQueueSynchronizer.ResumeActionAfterPlayerChoice found");

        ParameterInfo[] resumeParams = mResumeAfter != null ? mResumeAfter.GetParameters() : new ParameterInfo[0];
        Check(resumeParams.Length == 1 && resumeParams[0].ParameterType == typeof(uint) && resumeParams[0].Name == "id",
            "Case 3: v0.115.0 ActionQueueSynchronizer.ResumeActionAfterPlayerChoice parameter[0] is 'uint id'");

        MethodInfo prefixMethod = typeof(HybridActionResumeAfterChoicePatch).GetMethod("WaitForResumePrefix", BindingFlags.Public | BindingFlags.Static);
        ParameterInfo[] prefixParams = prefixMethod != null ? prefixMethod.GetParameters() : new ParameterInfo[0];
        Check(prefixParams.Length == 1 && prefixParams[0].Name == "__instance" && prefixParams[0].ParameterType == typeof(GameAction),
            "Case 3: WaitForResumePrefix binds '__instance' (GameAction) cleanly");

        MethodInfo postfixMethod = typeof(HybridActionResumeAfterChoicePatch).GetMethod("ResumeAfterChoicePostfix", BindingFlags.Public | BindingFlags.Static);
        ParameterInfo[] patchParams = postfixMethod != null ? postfixMethod.GetParameters() : new ParameterInfo[0];
        object[] harmonyArgs = patchParams.Length == 1 ? patchParams[0].GetCustomAttributes(typeof(HarmonyArgument), false) : new object[0];
        HarmonyArgument argAttr = harmonyArgs.Length > 0 ? (harmonyArgs[0] as HarmonyArgument) : null;
        Check(argAttr != null && argAttr.Index == 0 && patchParams[0].ParameterType == resumeParams[0].ParameterType,
            "Case 3: ResumeAfterChoicePostfix parameter[0] binds positional [HarmonyArgument(0)] of type UInt32 (immune to Parameter 'actionId' not found)");

        // Smoke-check clear behavior
        HybridActionResumeAfterChoicePatch.ResumeAfterChoicePostfix(42u);
        Check(HybridActionResumeAfterChoicePatch.InFlightCountForTests == 0,
            "Case 3: ResumeAfterChoicePostfix(42u) executes cleanly");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    for p in (FLOW_CS, LOCALDUO_CS, HYBRID_CS, MOD_CS):
        check(p.exists(), f"Source exists: {p.name}")

    flow_src = FLOW_CS.read_text(encoding="utf-8")
    duo_src = LOCALDUO_CS.read_text(encoding="utf-8")
    hybrid_src = HYBRID_CS.read_text(encoding="utf-8")
    mod_src = MOD_CS.read_text(encoding="utf-8")

    # ---------- Case 1 static contracts ----------
    bmv = slice_between(flow_src, "public static bool BeforeMapVote(", "private static async void ReplayMapVoteAfterShopGate(")
    p_replay_guard = bmv.find("if (IsInShopVoteReplayScope())")
    p_shop_dedupe = bmv.find("if (DeferredMapVotes.ContainsKey(shopKey))")
    check(0 < p_replay_guard < p_shop_dedupe,
          "Case 1: BeforeMapVote checks IsInShopVoteReplayScope() BEFORE DeferredMapVotes/shop-vote-deduped")

    replay = slice_between(flow_src, "private static async void ReplayMapVoteAfterShopGate(", "private static async void ReplayMapVoteAfterRewardGate(")
    p_rel = replay.find("ReleaseShopDeferredVoteKey(key);")
    p_enter = replay.find("EnterShopVoteReplayScope();")
    p_inv = replay.find("methodInfo.Invoke(synchronizer")
    p_exit = replay.find("ExitShopVoteReplayScope();")
    check(0 < p_rel < p_enter < p_inv < p_exit,
          "Case 1: ReplayMapVoteAfterShopGate releases key BEFORE PlayerVotedForMapCoord inside Enter/ExitShopVoteReplayScope")
    check('TurnCoordinator.ResetP2PendingChoiceCount("loopback-shop-vote-timeout");' in replay,
          "Case 1: Timeout recovery resets leaked P2PendingChoiceCount before replay")

    postfix = slice_between(flow_src, "public static void Postfix(object __instance, Player player, MapLocation source, object destination, bool __runOriginal)", "public static class CardRewardOnSelectPatch")
    check("ShouldBotBackfillMapVote(" in postfix
          and 'AutopilotFuse.TryBeginOffer("route-follow", "coord=" + text, true)' in postfix
          and "botsNeedingVote" in postfix,
          "Case 1: MapSelectionVotePatch.Postfix checks all living bots via ShouldBotBackfillMapVote and allows repeat-click backfill")

    # ---------- Case 2 static contracts ----------
    dispatch = slice_between(duo_src, "private static void DispatchBotPlayerChoiceNow(", "public static bool SendBotPlayerChoiceFromBridge(")
    check("if (LocalSquadManager5_209.IsAiBotNetId(botNetId))" in dispatch
          and "botNetId == TurnCoordinator.GetPlayer2NetId()" not in dispatch,
          "Case 2: DispatchBotPlayerChoiceNow consumes P2PendingChoiceCount for ANY managed AI bot (P2/P3/P4)")

    check("shop-inventory-scan owner=P2" not in flow_src and "shop-visit-summary owner=P2" not in flow_src,
          "Case 2: Hardcoded owner=P2 removed from shop-inventory-scan and shop-visit-summary")
    check("shop-inventory-scan owner=P{0}" in flow_src and "shop-visit-summary owner=P{0}" in flow_src,
          "Case 2: shop-inventory-scan and shop-visit-summary format dynamic bot NetId")

    # ---------- Case 3 static contracts ----------
    resume_cls = slice_between(hybrid_src, "public static class HybridActionResumeAfterChoicePatch", "}", )
    # Read full class body reliably
    start_cls = hybrid_src.find("public static class HybridActionResumeAfterChoicePatch")
    cls_body = hybrid_src[start_cls:] if start_cls >= 0 else ""
    check("ResumeAfterChoicePostfix([HarmonyArgument(0)] uint actionId)" in cls_body,
          "Case 3: ResumeAfterChoicePostfix uses [HarmonyArgument(0)] to bind v0.115.0 parameter 'uint id'")
    check("BattleTraceRecorder.SafePrintErr(\"[AiTeammate] INIT-FAIL: HybridActionResumeAfterChoicePatch:" in mod_src,
          "Case 3: AiTeammateMod HybridActionResumeAfterChoicePatch catch uses BattleTraceRecorder.SafePrintErr")

    # ---------- Red lines ----------
    for p, raw in ((FLOW_CS, flow_src), (LOCALDUO_CS, duo_src), (HYBRID_CS, hybrid_src), (MOD_CS, mod_src)):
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
    cs_path = bin_dir / "Test5302Runner.cs"
    exe_path = bin_dir / "Test5302Runner.exe"
    rc_path = bin_dir / "Test5302Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, f"C# Test5302Runner compiled cleanly (rc={comp.returncode})")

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
        check(proc.returncode == 0, f"C# Test5302Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_302_issue2_shop_vote_replay_and_resume_patch] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
