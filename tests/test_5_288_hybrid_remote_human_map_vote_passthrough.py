#!/usr/bin/env python3
"""Directive v1.2.0-M2.3 verification suite (test_5_288_hybrid_remote_human_map_vote_passthrough):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5288Runner against real AiTeammate.dll + sts2.dll):
   - T1: ShouldBypassLocalRewardGateInSyncAction(true)==true vs (false)==false; hybrid rooms never swallow
         remote human or host sync actions on local reward gate.
   - T2: Full flow: Friend votes (2,1) while Host has card reward open -> recorded, waits on Host;
         Host finishes reward and votes (2,1) -> TryResolveHybridMapFollowTarget resolves (2,1) immediately.
   - T3: ShouldAutoReplyRewardSetSkip & TryReplyRewardSetSkippedForVirtualBot dual gate:
         no matching setId -> false; remaining unclaimed rewards -> false; matching set & 0 remaining -> true.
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
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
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

        Type runnerType = typeof(Program).Assembly.GetType("Test5288Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5288Runner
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

    private static Player MakePlayer(ulong netId)
    {
        Player p = Uninit<Player>();
        SetField(p, "<NetId>k__BackingField", netId);
        Creature c = Uninit<Creature>();
        SetField(c, "_currentHp", 60);
        SetField(c, "_maxHp", 80);
        SetField(p, "<Creature>k__BackingField", c);
        return p;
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

            // T1: Hybrid sync reward gate bypass vs LocalDuo retention
            Check(FlowCoordinator.ShouldBypassLocalRewardGateInSyncAction(true),
                "T1.1 ShouldBypassLocalRewardGateInSyncAction(true) == true in hybrid room");
            Check(!FlowCoordinator.ShouldBypassLocalRewardGateInSyncAction(false),
                "T1.2 ShouldBypassLocalRewardGateInSyncAction(false) == false in local loopback room");

            // T2: Friend votes (2,1) while Host has card reward open -> Host later votes (2,1)
            ulong hostId = 76561198000000001UL;
            ulong friendId = 76561198000000002UL;
            Player pHost = MakePlayer(hostId);
            Player pFriend = MakePlayer(friendId);
            List<Player> humans = new List<Player> { pHost, pFriend };
            var votes = new Dictionary<ulong, MapVote?>();
            Func<Player, MapVote?> getVote = delegate(Player p)
            {
                MapVote? mv;
                return (p != null && votes.TryGetValue(p.NetId, out mv)) ? mv : null;
            };

            MapVote friendVote = new MapVote { coord = new MapCoord(2, 1), mapGenerationCount = 1 };
            votes[friendId] = friendVote;
            MapVote targetVote;
            ulong waitingId;
            bool step1 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                humans, getVote, friendId, friendVote, hostId, out targetVote, out waitingId);
            Check(!step1 && waitingId == hostId && votes[friendId].HasValue,
                "T2.1 Friend vote (2,1) accepted into _votes while waiting on Host");

            MapVote hostVote = new MapVote { coord = new MapCoord(2, 1), mapGenerationCount = 1 };
            votes[hostId] = hostVote;
            bool step2 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                humans, getVote, hostId, hostVote, hostId, out targetVote, out waitingId);
            Check(step2 && targetVote.coord.col == 2 && targetVote.coord.row == 1,
                "T2.2 After Host closes reward and votes (2,1), bots immediately follow (2,1)");

            // T3: RewardSetSkippedMessage dual gate
            Check(!HybridMultiplayerHostBridge.ShouldAutoReplyRewardSetSkip(false, false),
                "T3.1 No matching setId -> returns false (never buffers/pollutes next room)");
            Check(!HybridMultiplayerHostBridge.ShouldAutoReplyRewardSetSkip(true, true),
                "T3.2 Matching setId with remaining unclaimed rewards -> returns false (never skips AI reward)");
            Check(HybridMultiplayerHostBridge.ShouldAutoReplyRewardSetSkip(true, false),
                "T3.3 Matching setId with 0 remaining unclaimed rewards -> returns true");

            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            NetHostGameService fakeHostSvc = MakeFakeHostSvc();
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-rew");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            RunLocation loc = new RunLocation(0, new MapCoord(0, 0), null);
            bool rNoSet = HybridMultiplayerHostBridge.TryReplyRewardSetSkippedForVirtualBot(fakeHostSvc, bot1, loc, 0, false, false);
            bool rHasRem = HybridMultiplayerHostBridge.TryReplyRewardSetSkippedForVirtualBot(fakeHostSvc, bot1, loc, 1, true, true);
            bool rClean = HybridMultiplayerHostBridge.TryReplyRewardSetSkippedForVirtualBot(fakeHostSvc, bot1, loc, 1, true, false);
            Check(!rNoSet && !rHasRem && rClean && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "T3.4 TryReplyRewardSetSkippedForVirtualBot enforces dual gate end-to-end (only 1 packet queued)");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-done");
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
    print("=== Static Contracts & C# 5 Audit (test_5_288_hybrid_remote_human_map_vote_passthrough) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files
    for p in [
        REPO / "src" / "FlowAndRoomPatches.cs",
        REPO / "src" / "RewardBackendFlow.cs",
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Static contracts across all 4 sync gates + RewardSetSkipped dual gate
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check(cs_flow.count("ShouldBypassLocalRewardGateInSyncAction(") >= 4,
          "FlowAndRoomPatches wires ShouldBypassLocalRewardGateInSyncAction across BeforeMoveToMapCoord, BeforeMapVote, and MapSelectionVotePatch")

    cs_rew = (REPO / "src" / "RewardBackendFlow.cs").read_text(encoding="utf-8")
    check(cs_rew.count("ShouldBypassLocalRewardGateInSyncAction(") >= 2,
          "RewardBackendFlow wires ShouldBypassLocalRewardGateInSyncAction in MapMoveProducerPrefix & MoveEnqueuePrefix")

    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("ShouldAutoReplyRewardSetSkip(" in cs_bridge and "ProbeBotRewardSetState(" in cs_bridge,
          "HybridMultiplayerHostBridge enforces ShouldAutoReplyRewardSetSkip & ProbeBotRewardSetState")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5288Runner.cs"
    exe_dll = bin_dir / "Test5288Runner.exe"
    rc_path = bin_dir / "Test5288Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, "Offline Test5288Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "Test5288Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
