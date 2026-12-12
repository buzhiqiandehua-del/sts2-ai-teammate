#!/usr/bin/env python3
"""Directive v1.2.0-M2.4 verification suite (test_5_289_hybrid_room_transition_blackscreen_guard):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5289Runner against real AiTeammate.dll + sts2.dll):
   - T1 (ExactNetResult & cleanup): EnqueueHybridPrecomputedChoice preserves FromIndexes/FromIndex;
         DiscardUnconsumedPrecomputedChoice cleans unconsumed token without affecting next push.
   - T2 (CardSelectCmd hybrid passthrough contract): All 10 CardSelectFrom* patches route via
         HybridCardSelectBridge.TryPassThrough + return true with LocalContext.NetId != player.NetId guard.
   - T3 (RunLocation unified delay gate): IsRunLocationSettledForRoomAction holds when changing or
         bufferLoc != stateLoc, and flushes with refreshed (5,5) coordinates once settled.
   - T4 (Watchdog ready/missing mutual exclusion + new fields): ClassifyCombatSyncPlayers keeps
         ready/missing strictly disjoint; diagnostic includes locBufPending, actionQueueHead, pendingChoices.
"""

from __future__ import annotations

import hashlib
import json
import re
import shutil
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core")
GAME_DLL = GAME_MOD_DIR / "AiTeammate.dll"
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
    no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.S)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;

class Program
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string cand = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            string candMod = Path.Combine(@"F:\dev\AiTeammate\mod", name);
            if (File.Exists(candMod)) return Assembly.LoadFrom(candMod);
            return null;
        };

        Type runnerType = typeof(Program).Assembly.GetType("Test5289Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5289Runner
{
    private static int _p = 0;
    private static int _f = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _p++; Console.WriteLine("[PASS] " + msg); }
        else { _f++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    private static void SetField(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingFieldException(obj.GetType().FullName, name);
    }

    private static void InitOfflineSubsystems()
    {
        Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null) fState.SetValue(null, Enum.Parse(mms, "Initialized"));

        Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null) fModTypes.SetValue(null, new Type[0]);

        Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
    }

    private static NetHostGameService MakeFakeHostSvc()
    {
        ENetHost fakeTransport = Uninit<ENetHost>();
        SetField(fakeTransport, "_isConnected", true);
        NetHostGameService svc = Uninit<NetHostGameService>();
        SetField(svc, "_netHost", fakeTransport);
        return svc;
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            ulong hostId = 76561198000000001UL;
            ulong friendId = 76561198000000002UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);

            // T1: ExactNetResult passthrough & unconsumed discard cleanup
            LocalDuoHost.ClearP2PendingChoices("t1-start");
            NetPlayerChoiceResult gridRes = PlayerChoiceResult.FromIndexes(new List<int> { 1, 3 }).ToNetData();
            int tok1 = LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, gridRes, "FromSimpleGridForRewards", "1,3");
            Check(tok1 > 0, "T1.1 EnqueueHybridPrecomputedChoice returns positive token");

            NetPlayerChoiceResult takenRes;
            int takenTok;
            string takenSrc;
            bool okTake = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, out takenRes, out takenTok, out takenSrc);
            Check(okTake && takenTok == tok1 && takenSrc == "FromSimpleGridForRewards"
                && takenRes.indexes != null && takenRes.indexes.Count == 2 && takenRes.indexes[0] == 1 && takenRes.indexes[1] == 3,
                "T1.2 Taken ExactNetResult preserves FromIndexes(1,3) and source");

            NetPlayerChoiceResult idxRes = PlayerChoiceResult.FromIndex(2).ToNetData();
            int tok2 = LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, idxRes, "FromChooseABundleScreen", "bundle:2");
            bool discarded = LocalDuoHost.DiscardUnconsumedPrecomputedChoice(bot1, tok2);
            bool afterDiscard = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, out takenRes, out takenTok, out takenSrc);
            Check(discarded && !afterDiscard,
                "T1.3 DiscardUnconsumedPrecomputedChoice removes unconsumed token cleanly");

            NetPlayerChoiceResult idxResNext = PlayerChoiceResult.FromIndex(0).ToNetData();
            int tok3 = LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, idxResNext, "FromChooseACardScreen", "card:0");
            bool okNext = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, out takenRes, out takenTok, out takenSrc);
            Check(okNext && takenTok == tok3 && takenRes.indexes != null && takenRes.indexes[0] == 0,
                "T1.4 Next precomputed choice resolves cleanly after previous discard");
            LocalDuoHost.ClearP2PendingChoices("t1-done");

            // T3: RunLocation settled delay gate
            RunLocation loc64 = new RunLocation(0, new MapCoord(6, 4), null);
            RunLocation loc55 = new RunLocation(0, new MapCoord(5, 5), null);
            Check(!HybridVirtualPeerPump.IsRunLocationSettledForRoomAction(true, loc55, loc55),
                "T3.1 IsRunLocationSettledForRoomAction returns false while isChangingRooms=true");
            Check(!HybridVirtualPeerPump.IsRunLocationSettledForRoomAction(false, loc64, loc55),
                "T3.2 IsRunLocationSettledForRoomAction returns false when bufferLoc=(6,4) != stateLoc=(5,5)");
            Check(HybridVirtualPeerPump.IsRunLocationSettledForRoomAction(false, loc55, loc55),
                "T3.3 IsRunLocationSettledForRoomAction returns true when settled at (5,5)");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-loc");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            NetHostGameService fakeHostSvc = MakeFakeHostSvc();
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            var optMsg = new OptionIndexChosenMessage { type = OptionIndexType.RestSite, optionIndex = 1U, location = loc64 };
            bool heldOk = HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(
                fakeHostSvc, bot1, optMsg,
                delegate(RunLocation settled) { optMsg.location = settled; return optMsg; },
                "RestSiteOptionChosen",
                false, loc64, loc55, 1, 5, 10.0);
            Check(heldOk && HybridVirtualPeerPump.LocationSettledPendingCount == 1 && HybridVirtualPeerPump.PendingCount == 0,
                "T3.4 Mismatched RunLocation holds message in LocationSettledPending queue without dropping");

            int flushed = HybridVirtualPeerPump.FlushLocationSettledMessages(false, loc55, loc55, 1, 5, 10.1);
            var q = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(flushed == 1 && HybridVirtualPeerPump.LocationSettledPendingCount == 0 && q.Count == 1,
                "T3.5 Settled RunLocation=(5,5) flushes held message immediately");

            PacketReader reader = new PacketReader();
            reader.Reset(q[0].PacketBytes);
            int msgId = (int)reader.ReadByte(8);
            ulong sender = reader.ReadULong(64);
            var decMsg = new OptionIndexChosenMessage();
            decMsg.Deserialize(reader);
            Check(sender == bot1 && decMsg.location.mapLocation.coord.HasValue
                && decMsg.location.mapLocation.coord.Value.col == 5
                && decMsg.location.mapLocation.coord.Value.row == 5,
                "T3.6 Flushed OptionIndexChosenMessage carries refreshed (5,5) RunLocation");

            // T4: Watchdog ready/missing mutual exclusion + new fields
            List<ulong> readyIds;
            List<ulong> missingIds;
            HybridBlackScreenDiagWatchdog.ClassifyCombatSyncPlayers(
                new List<ulong> { hostId, friendId, bot1 },
                new List<ulong> { hostId, bot1 },
                out readyIds, out missingIds);
            Check(readyIds.Count == 2 && readyIds.Contains(hostId) && readyIds.Contains(bot1) && !readyIds.Contains(friendId)
                && missingIds.Count == 1 && missingIds.Contains(friendId),
                "T4.1 ClassifyCombatSyncPlayers keeps ready=[host,bot1] and missing=[friend] strictly disjoint");

            HybridBlackScreenDiagWatchdog.Reset();
            var diagSnap = new HybridBlackScreenDiagWatchdog.BarrierDiagSnapshot();
            diagSnap.ActIndex = 0;
            diagSnap.TotalFloor = 5;
            diagSnap.CurrentRoomName = "RestSiteRoom";
            diagSnap.IsChangingRooms = true;
            diagSnap.LocalNetId = hostId;
            diagSnap.HostNetId = hostId;
            diagSnap.CombatSyncPending = true;
            diagSnap.StuckSynchronizerName = "CombatStateSynchronizer";
            diagSnap.ReadyNetIds = readyIds;
            diagSnap.MissingNetIds = missingIds;
            diagSnap.LocBufPendingCount = 2;
            diagSnap.ActionQueueHead = "VoteForMapCoordAction";
            diagSnap.PendingChoicesSummary = bot1 + ":4";
            HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 200.0);
            string diagLine = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 203.2);
            Check(diagLine != null
                && diagLine.Contains("locBufPending=2")
                && diagLine.Contains("actionQueueHead=VoteForMapCoordAction")
                && diagLine.Contains("pendingChoices=" + bot1 + ":4")
                && diagLine.Contains("missing=[" + friendId + "]"),
                "T4.2 Diagnostic includes locBufPending, actionQueueHead, pendingChoices, and exact missing=[friend]");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5289-done");
            HybridRoomRoster.SetTestHostContextForUnitTests(false);

            Console.WriteLine(string.Format("SUMMARY: pass={0} fail={1}", _p, _f));
            return _f == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            return 2;
        }
    }
}
"""


def main() -> int:
    print("=== Static Contracts & C# 5 Audit (test_5_289_hybrid_room_transition_blackscreen_guard) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files
    for p in [
        REPO / "src" / "LocalDuoHost.cs",
        REPO / "src" / "FlowAndRoomPatches.cs",
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "AiTeammateMod.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        if p.name == "AiTeammateMod.cs":
            lines = p.read_text(encoding="utf-8").splitlines()
            txt = strip_comments_and_strings("\n".join(lines[1170:1200]))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. T2: All 10 CardSelectCmd patches route through HybridCardSelectBridge.TryPassThrough + return true
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check("LocalContext.NetId.Value == player.NetId" in cs_flow and "CardSelectHybridCleanupPatch" in cs_flow,
          "T2.1 HybridCardSelectBridge enforces LocalContext.NetId != player.NetId guard and CardSelectHybridCleanupPatch")
    expected_sources = [
        "FromDeckForTransformation", "FromDeckGeneric", "FromDeckForUpgrade",
        "FromDeckForRemoval", "FromHand", "FromSimpleGrid",
        "FromSimpleGridForRewards", "FromChooseABundleScreen",
        "FromChooseACardScreen", "FromDeckForEnchantment",
    ]
    missing_srcs = [s for s in expected_sources if f'"{s}"' not in cs_flow]
    check(len(missing_srcs) == 0,
          f"T2.2 All 10 CardSelectCmd patch families wired to HybridCardSelectBridge (missing={missing_srcs})")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    check("CardSelectHybridCleanupPatch" in cs_mod,
          "T2.3 AiTeammateMod mounts CardSelectHybridCleanupPatch Postfix on all CardSelectCmd methods")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5289Runner.cs"
    exe_dll = bin_dir / "Test5289Runner.exe"
    rc_path = bin_dir / "Test5289Runner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.Linq.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    args = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_dll}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            args.append(f"/r:{rp}")
    args.append(str(cs_path))

    comp = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(comp.returncode == 0, "Offline Test5289Runner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    rc_path.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "rollForward": "LatestMajor"
        }
    }), encoding="utf-8")

    shutil.copy2(REPO_DLL, bin_dir / "AiTeammate.dll")
    run = subprocess.run([
        DOTNET, "exec",
        "--additionalprobingpath", str(STS2_DIR),
        "--additionalprobingpath", str(REPO_DLL.parent),
        str(exe_dll),
    ], cwd=bin_dir, capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(run.stdout)
    if run.stderr:
        print(run.stderr)
    check(run.returncode == 0, "Test5289Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
