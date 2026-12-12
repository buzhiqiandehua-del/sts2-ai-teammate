#!/usr/bin/env python3
"""Directive v1.2.0-M2.2 verification suite (test_5_287_hybrid_lobby_sync_and_progression):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5287Runner against real AiTeammate.dll + sts2.dll):
   - T1 (Map follow & re-vote): 2 humans + bot wait, cancel-vote null guard, stale Host GetVote guard,
     disagreement follows Host, and continuous re-vote (4,1)->(2,1)->(4,1).
   - T2 (Shared event host-dead fallback): host alive -> only host mirrors; host dead -> living remote human mirrors;
     managed bot never mirrors itself.
   - T3 (Core INetMessage wire roundtrip): PacketWriter -> PacketReader lossless check across core hybrid messages.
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
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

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

        Type runnerType = typeof(Program).Assembly.GetType("Test5287Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5287Runner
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

    private static Player MakePlayer(ulong netId, bool alive)
    {
        Player p = Uninit<Player>();
        SetField(p, "<NetId>k__BackingField", netId);
        Creature c = Uninit<Creature>();
        SetField(c, "_currentHp", alive ? 60 : 0);
        SetField(c, "_maxHp", 80);
        SetField(p, "<Creature>k__BackingField", c);
        return p;
    }

    private static MapVote MakeVote(int col, int row, int gen)
    {
        MapVote mv = new MapVote();
        mv.coord = new MapCoord(col, row);
        mv.mapGenerationCount = gen;
        return mv;
    }

    private static INetMessage RoundTrip(INetMessage msg, ulong senderId, out ulong outSender, out int outMsgId)
    {
        byte[] pkt = HybridVirtualPeerPump.SerializeBotMessagePacket(msg, senderId);
        Check(pkt != null && pkt.Length >= 9, "Serialize " + msg.GetType().Name + " non-empty");
        PacketReader reader = new PacketReader();
        reader.Reset(pkt);
        outMsgId = (int)reader.ReadByte(8);
        outSender = reader.ReadULong(64);
        Type msgType;
        if (!MessageTypes.TryGetMessageType(outMsgId, out msgType) || msgType == null) return null;
        INetMessage decoded = (INetMessage)Activator.CreateInstance(msgType);
        decoded.Deserialize(reader);
        return decoded;
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            ulong hostId = 76561198000000001UL;
            ulong friendId = 76561198000000002UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);

            Player pHost = MakePlayer(hostId, true);
            Player pFriend = MakePlayer(friendId, true);
            List<Player> livingHumans = new List<Player> { pHost, pFriend };

            // T1: Multi-human map follow + defences + re-vote
            var votes = new Dictionary<ulong, MapVote?>();
            Func<Player, MapVote?> getVote = delegate(Player p)
            {
                MapVote? mv;
                return (p != null && votes.TryGetValue(p.NetId, out mv)) ? mv : null;
            };

            // T1.1: Friend votes (4,1) first, Host has not voted -> returns false, waiting on Host
            votes[friendId] = MakeVote(4, 1, 1);
            MapVote targetVote;
            ulong waitingId;
            bool ok1 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, friendId, votes[friendId], hostId, out targetVote, out waitingId);
            Check(!ok1 && waitingId == hostId,
                "T1.1 Friend votes first -> waits on Host (" + waitingId + ")");

            // T1.2: Host votes (4,1) -> returns true, targetVote == (4,1)
            votes[hostId] = MakeVote(4, 1, 1);
            bool ok2 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, hostId, votes[hostId], hostId, out targetVote, out waitingId);
            Check(ok2 && targetVote.coord.col == 4 && targetVote.coord.row == 1,
                "T1.2 Host also votes (4,1) -> bots follow (4,1)");

            // T1.3: Cancel vote (voterVote == null) -> returns false
            bool okCancel = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, hostId, null, hostId, out targetVote, out waitingId);
            Check(!okCancel && waitingId == hostId,
                "T1.3 Cancel vote (voterVote==null) returns false cleanly");

            // T1.4: Stale GetVote(host) defence -> hostId == voterNetId uses voterVote (4,1) even if getVote(host) still has (2,1)
            votes[hostId] = MakeVote(2, 1, 1);
            MapVote freshHostVote = MakeVote(4, 1, 1);
            bool okStale = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, hostId, freshHostVote, hostId, out targetVote, out waitingId);
            Check(okStale && targetVote.coord.col == 4 && targetVote.coord.row == 1,
                "T1.4 Stale GetVote(host) defence uses voterVote=(4,1) instead of stale (2,1)");

            // T1.5: Disagreement (Friend=(2,1), Host=(4,1)) -> follows Host (4,1)
            votes[friendId] = MakeVote(2, 1, 1);
            votes[hostId] = MakeVote(4, 1, 1);
            bool okDisagree = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, friendId, votes[friendId], hostId, out targetVote, out waitingId);
            Check(okDisagree && targetVote.coord.col == 4 && targetVote.coord.row == 1,
                "T1.5 Disagreement follows Host (4,1)");

            // T1.6: Continuous re-vote (4,1) -> (2,1) -> (4,1)
            votes[hostId] = MakeVote(2, 1, 1);
            bool okRev1 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, hostId, votes[hostId], hostId, out targetVote, out waitingId);
            Check(okRev1 && targetVote.coord.col == 2 && targetVote.coord.row == 1,
                "T1.6a Re-vote to (2,1) resolves (2,1)");
            votes[hostId] = MakeVote(4, 1, 1);
            bool okRev2 = FlowPatches.MapSelectionVotePatch.TryResolveHybridMapFollowTarget(
                livingHumans, getVote, hostId, votes[hostId], hostId, out targetVote, out waitingId);
            Check(okRev2 && targetVote.coord.col == 4 && targetVote.coord.row == 1,
                "T1.6b Re-vote back to (4,1) resolves (4,1) without fuse block");

            // T2: SharedEventVotedPostfix host-dead fallback
            Check(!LocalDuoHost.ShouldMirrorSharedEventVote(true, friendId, hostId, true, false),
                "T2.1 Host alive -> remote human shared event vote ignored");
            Check(LocalDuoHost.ShouldMirrorSharedEventVote(true, hostId, hostId, true, false),
                "T2.2 Host alive -> host shared event vote mirrored");
            Check(LocalDuoHost.ShouldMirrorSharedEventVote(true, friendId, hostId, false, false),
                "T2.3 Host dead in hybrid -> living remote human shared event vote mirrored");
            Check(!LocalDuoHost.ShouldMirrorSharedEventVote(true, bot1, hostId, false, true),
                "T2.4 Managed bot vote never mirrored recursively");
            Check(!LocalDuoHost.ShouldMirrorSharedEventVote(false, friendId, hostId, false, false),
                "T2.5 Non-hybrid keeps host-only rule");

            // T3: Core INetMessage wire roundtrip
            ulong rs;
            int mid;
            var hb = new HeartbeatResponseMessage { counter = 9, isLoading = true };
            var hbDec = (HeartbeatResponseMessage)RoundTrip(hb, bot1, out rs, out mid);
            Check(hbDec != null && rs == bot1 && hbDec.counter == 9 && hbDec.isLoading,
                "T3.1 HeartbeatResponseMessage roundtrip lossless");

            var joinLobby = new ClientLobbyJoinRequestMessage
            {
                unlockState = UnlockState.none.ToSerializable(),
                maxStandardAscension = 15,
                maxBlitzAscension = 3
            };
            var joinLobbyDec = (ClientLobbyJoinRequestMessage)RoundTrip(joinLobby, bot1, out rs, out mid);
            Check(rs == bot1 && joinLobbyDec.maxStandardAscension == 15 && joinLobbyDec.maxBlitzAscension == 3,
                "T3.2 ClientLobbyJoinRequestMessage roundtrip lossless");

            var joinLoadDec = RoundTrip(new ClientLoadJoinRequestMessage(), bot1, out rs, out mid);
            Check(joinLoadDec is ClientLoadJoinRequestMessage && rs == bot1,
                "T3.3 ClientLoadJoinRequestMessage roundtrip lossless");

            var readyDec = (LobbyPlayerSetReadyMessage)RoundTrip(new LobbyPlayerSetReadyMessage { ready = true }, bot1, out rs, out mid);
            Check(rs == bot1 && readyDec.ready,
                "T3.4 LobbyPlayerSetReadyMessage roundtrip lossless");

            RunLocation loc = new RunLocation(1, new MapCoord(3, 5), null);
            var restDec = (RestSiteSkippedMessage)RoundTrip(new RestSiteSkippedMessage { Location = loc }, bot1, out rs, out mid);
            Check(rs == bot1 && restDec.Location.mapLocation.actIndex == 1,
                "T3.5 RestSiteSkippedMessage roundtrip lossless");

            var rewDec = (RewardSetSkippedMessage)RoundTrip(new RewardSetSkippedMessage { location = loc, setId = 42 }, bot1, out rs, out mid);
            Check(rewDec != null && rs == bot1 && rewDec.setId == 42 && rewDec.location.mapLocation.actIndex == 1,
                "T3.6 RewardSetSkippedMessage roundtrip lossless");

            var evDec = (VotedForSharedEventOptionMessage)RoundTrip(new VotedForSharedEventOptionMessage { location = loc, optionIndex = 2U }, bot1, out rs, out mid);
            Check(rs == bot1 && evDec.optionIndex == 2U,
                "T3.7 VotedForSharedEventOptionMessage roundtrip lossless");

            var actReq = new RequestEnqueueActionMessage
            {
                location = loc,
                action = new NetVoteToMoveToNextActAction { currentActIndex = 1 }
            };
            var actDec = (RequestEnqueueActionMessage)RoundTrip(actReq, bot1, out rs, out mid);
            Check(rs == bot1 && (actDec.action is NetVoteToMoveToNextActAction)
                && ((NetVoteToMoveToNextActAction)actDec.action).currentActIndex == 1,
                "T3.8 RequestEnqueueActionMessage(NetVoteToMoveToNextActAction) roundtrip lossless");

            var enemyReq = new RequestEnqueueActionMessage
            {
                location = loc,
                action = new NetReadyToBeginEnemyTurnAction()
            };
            var enemyDec = (RequestEnqueueActionMessage)RoundTrip(enemyReq, bot1, out rs, out mid);
            Check(rs == bot1 && (enemyDec.action is NetReadyToBeginEnemyTurnAction),
                "T3.9 RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) roundtrip lossless");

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
    print("=== Static Contracts & C# 5 Audit (test_5_287_hybrid_lobby_sync_and_progression) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files
    for p in [
        REPO / "src" / "FlowAndRoomPatches.cs",
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "LocalDuoHost.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Static contracts
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check("TryResolveHybridMapFollowTarget(" in cs_flow and "map-vote all-humans-voted" in cs_flow,
          "FlowAndRoomPatches implements TryResolveHybridMapFollowTarget and multi-human vote log")

    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("[AiTeammate][HybridLobbyWire] SendToRemoteHuman" in cs_bridge,
          "HybridMultiplayerHostBridge logs passive [HybridLobbyWire] remote human sends without modifying return")

    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    check("ShouldMirrorSharedEventVote(" in cs_duo,
          "LocalDuoHost SharedEventVotedPostfix uses ShouldMirrorSharedEventVote host-dead fallback")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5287Runner.cs"
    exe_dll = bin_dir / "Test5287Runner.exe"
    rc_path = bin_dir / "Test5287Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, "Offline Test5287Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "Test5287Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
