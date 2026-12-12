#!/usr/bin/env python3
"""Directive v1.2.0-M2.5 verification suite (test_5_285_hybrid_load_run_lobby):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5285Runner against real AiTeammate.dll + sts2.dll):
   - T1 (Save extraction): Pure-human save -> empty; 2-bot + 2-human hybrid save -> exact 2 bots in order.
   - T2 (Reconnect wire flow): ClientLoadJoinRequestMessage + TickPendingLobbyBotProfiles -> LobbyPlayerSetReadyMessage(ready=true)
     with senderId == botNetId and one-shot dedup.
   - T3 (CleanUp vs StartRun): disconnectSession=false preserves HybridRoomRoster & clears _activeLoadLobby;
     disconnectSession=true clears HybridRoomRoster & HybridVirtualPeerPump.
   - T4 (ObserverMode gate): With RunManager.NetService == null & _activeHostService.IsConnected == true,
     HasHybridRealMultiplayerBots() == true and ObserverMode.IsObserverOnlyActive() == false.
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
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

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

        Type runnerType = typeof(Program).Assembly.GetType("Test5285Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5285Runner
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

    private static INetMessage DecodePacket(byte[] bytes, out ulong senderId)
    {
        PacketReader reader = new PacketReader();
        reader.Reset(bytes);
        int msgId = (int)reader.ReadByte(8);
        senderId = reader.ReadULong(64);
        Type msgType;
        if (!MessageTypes.TryGetMessageType(msgId, out msgType) || msgType == null) return null;
        INetMessage msg = (INetMessage)Activator.CreateInstance(msgType);
        msg.Deserialize(reader);
        return msg;
    }

    private static NetHostGameService MakeFakeHostSvc(ulong hostNetId)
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
            ulong hostSteam = 76561198000000001UL;
            ulong remoteSteam = 76561198000000002UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
            NetHostGameService fakeHostSvc = MakeFakeHostSvc(hostSteam);

            // T1: Save extraction
            SerializableRun pureHumanSave = new SerializableRun();
            pureHumanSave.Players = new List<SerializablePlayer>
            {
                new SerializablePlayer { NetId = hostSteam, CharacterId = new ModelId("CHARACTER", "IRONCLAD") },
                new SerializablePlayer { NetId = remoteSteam, CharacterId = new ModelId("CHARACTER", "SILENT") }
            };
            List<SerializablePlayer> pureExtracted = HybridRoomRoster.ExtractVirtualBotPlayersFromSave(pureHumanSave);
            Check(pureExtracted.Count == 0, "T1.1 Pure-human multiplayer save yields 0 virtual bots");

            SerializableRun hybridSave = new SerializableRun();
            hybridSave.Players = new List<SerializablePlayer>
            {
                new SerializablePlayer { NetId = hostSteam, CharacterId = new ModelId("CHARACTER", "IRONCLAD") },
                new SerializablePlayer { NetId = bot1, CharacterId = new ModelId("CHARACTER", "SILENT") },
                new SerializablePlayer { NetId = remoteSteam, CharacterId = new ModelId("CHARACTER", "DEFECT") },
                new SerializablePlayer { NetId = bot2, CharacterId = new ModelId("CHARACTER", "NECROBINDER") }
            };
            List<SerializablePlayer> hybridExtracted = HybridRoomRoster.ExtractVirtualBotPlayersFromSave(hybridSave);
            Check(hybridExtracted.Count == 2
                && hybridExtracted[0].NetId == bot1 && hybridExtracted[0].CharacterId.Entry == "SILENT"
                && hybridExtracted[1].NetId == bot2 && hybridExtracted[1].CharacterId.Entry == "NECROBINDER",
                "T1.2 Hybrid save extracts exact 2 virtual bots preserving NetId and CharacterId");

            // T2: Reconnect message flow (ClientLoadJoinRequestMessage + LobbyPlayerSetReadyMessage)
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t2-load-init");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);

            LoadRunLobby fakeLoadLobby = Uninit<LoadRunLobby>();
            List<LoadRunLobbyPlayer> lobbyPlayers = new List<LoadRunLobbyPlayer>();
            SetField(fakeLoadLobby, "<Players>k__BackingField", lobbyPlayers);

            HybridRoomRoster.SetActiveLoadLobbyContext(fakeHostSvc, fakeLoadLobby);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, true);
            HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, fakeHostSvc, true);

            HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, new ClientLoadJoinRequestMessage(), "HybridLoadJoinReq");
            HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot2, new ClientLoadJoinRequestMessage(), "HybridLoadJoinReq");

            // Before LoadRunLobby.Players includes bots, TickPendingLobbyBotProfiles must NOT emit ready yet
            MethodInfo mTickProfiles = typeof(HybridMultiplayerHostBridge).GetMethod(
                "TickPendingLobbyBotProfiles", BindingFlags.NonPublic | BindingFlags.Static);
            Check(mTickProfiles != null, "T2.1 TickPendingLobbyBotProfiles method found");
            mTickProfiles.Invoke(null, null);
            Check(HybridVirtualPeerPump.PendingCount == 2,
                "T2.2 Ready message deferred until bots appear in LoadRunLobby.Players");

            // Now simulate LoadRunLobby admitting bot1 and bot2 into Players
            LoadRunLobbyPlayer lp1 = default(LoadRunLobbyPlayer);
            lp1.id = bot1;
            LoadRunLobbyPlayer lp2 = default(LoadRunLobbyPlayer);
            lp2.id = bot2;
            lobbyPlayers.Add(lp1);
            lobbyPlayers.Add(lp2);

            mTickProfiles.Invoke(null, null);
            var q = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(q.Count == 4, "T2.3 TickPendingLobbyBotProfiles enqueues LobbyPlayerSetReadyMessage for both bots (total=4)");

            // Repeat tick must deduplicate (no duplicate ready packets)
            mTickProfiles.Invoke(null, null);
            Check(HybridVirtualPeerPump.PendingCount == 4,
                "T2.4 TickPendingLobbyBotProfiles deduplicates ready packets after first emit");

            ulong s0, s1, s2, s3;
            INetMessage m0 = DecodePacket(q[0].PacketBytes, out s0);
            INetMessage m1 = DecodePacket(q[1].PacketBytes, out s1);
            INetMessage m2 = DecodePacket(q[2].PacketBytes, out s2);
            INetMessage m3 = DecodePacket(q[3].PacketBytes, out s3);
            Check(m0 is ClientLoadJoinRequestMessage && s0 == bot1
                && m1 is ClientLoadJoinRequestMessage && s1 == bot2,
                "T2.5 ClientLoadJoinRequestMessage wire packets decode cleanly with bot NetIds");
            Check(m2 is LobbyPlayerSetReadyMessage && ((LobbyPlayerSetReadyMessage)m2).ready && s2 == bot1
                && m3 is LobbyPlayerSetReadyMessage && ((LobbyPlayerSetReadyMessage)m3).ready && s3 == bot2,
                "T2.6 LobbyPlayerSetReadyMessage(ready=true) wire packets decode cleanly with bot NetIds");

            // T4: ObserverMode gate while RunManager.Instance == null & _activeHostService.IsConnected == true
            Check(HybridRoomRoster.HasHybridRealMultiplayerBots(),
                "T4.1 HasHybridRealMultiplayerBots() == true in LoadRunLobby when RunManager.NetService == null");
            Check(!ObserverMode.IsObserverOnlyActive(),
                "T4.2 ObserverMode.IsObserverOnlyActive() == false during LoadRunLobby with active hybrid bots");
            Check(ObserverMode.DetectRuntime().HasHybridManagedBots,
                "T4.3 ObserverMode.DetectRuntime().HasHybridManagedBots == true when RunManager.Instance == null");

            // T3: CleanUp(disconnectSession=false) preserves roster; CleanUp(disconnectSession=true) clears all
            HybridMultiplayerHostBridge.LoadRunLobbyCleanUpPostfix(false);
            Check(HybridRoomRoster.HasHybridRealMultiplayerBots()
                && HybridRoomRoster.GetRegisteredBotCount() == 2
                && HybridRoomRoster.GetActiveLoadLobby() == null,
                "T3.1 LoadRunLobbyCleanUpPostfix(false) preserves virtual bots and clears _activeLoadLobby");

            HybridMultiplayerHostBridge.LoadRunLobbyCleanUpPostfix(true);
            Check(!HybridRoomRoster.HasHybridRealMultiplayerBots()
                && HybridRoomRoster.GetRegisteredBotCount() == 0
                && HybridVirtualPeerPump.PendingCount == 0,
                "T3.2 LoadRunLobbyCleanUpPostfix(true) clears HybridRoomRoster and pump queue");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5285-done");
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
    print("=== Static Contracts & C# 5 Audit (test_5_285_hybrid_load_run_lobby) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files
    for p in [REPO / "src" / "HybridMultiplayerHostBridge.cs", REPO / "src" / "ObserverMode.cs"]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Static contracts for M2.5
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("ExtractVirtualBotPlayersFromSave" in cs_bridge
          and "SetActiveLoadLobbyContext" in cs_bridge
          and "LoadRunLobbyCleanUpPostfix" in cs_bridge
          and "TryReconnectVirtualBotsInLoadLobby" in cs_bridge
          and "CustomRunLoadInitHostPostfix" in cs_bridge,
          "HybridMultiplayerHostBridge implements LoadRunLobby reconnect, cleanup, and custom run hooks")
    check("ClientLoadJoinRequestMessage" in cs_bridge and "LobbyPlayerSetReadyMessage" in cs_bridge,
          "HybridMultiplayerHostBridge sends ClientLoadJoinRequestMessage and LobbyPlayerSetReadyMessage in LoadRunLobby")
    check("已自动重连 {0} 名 AI 队友" in cs_bridge,
          "LoadGameInitHostPostfix replaces M2.0 warning with M2.5 auto-reconnect status banner")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5285Runner.cs"
    exe_dll = bin_dir / "Test5285Runner.exe"
    rc_path = bin_dir / "Test5285Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, "Offline Test5285Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "Test5285Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
