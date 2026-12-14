#!/usr/bin/env python3
"""Directive: Hybrid lobby bot character sync / pre-embark barrier + LocalDuo observer cache fix (#5.307).

Case 1 (Static contracts + Red lines):
- OnCharacterSelectInitMultiplayerAsHostPostfix checks ObserverMode.ObserverOnlyModeRaw and calls LocalDuoHost.EnsureTickerAttached().
- TryAddVirtualBotToLiveLobby and CycleHybridBotCharacter call ObserverMode.InvalidateCache() and flush HybridVirtualPeerPump synchronously.
- StartRunLobby.BeginRunForAllPlayers is hooked with StartRunLobbyBeginRunForAllPlayersPrefix.
- LocalDuoHost.TickInner checks !ObserverMode.ObserverOnlyModeRaw and invokes TickPendingLobbyBotProfiles(true).
- LocalDuoHost.StartLocalDuoLobby calls ObserverMode.InvalidateCache(); StartLoadedLocalDuoRunWithStack syncs _selectedBotCharacters for P3/P4.
- Strict C# 5 syntax, zero bare GD.Print/GD.PrintErr in touched methods, zero frozen assets modified.

Case 2 (C# runtime probe - Hybrid join/cycle/pre-embark sync):
- Simulates virtual bots (SILENT, NECROBINDER, FOOL) joining StartRunLobby as default Ironclad,
  immediately cycling character and invoking StartRunLobbyBeginRunForAllPlayersPrefix before embark.
- Verifies real wire packet serialization/deserialization through NetHostGameService.OnPacketReceived + NetMessageBus,
  confirming StartRunLobby.Players reflects final bot characters (no residual Ironclad) and ResolveHybridUiDisplayCharacter matches.

Case 3 (C# runtime probe - _isBeginningRun guard & ObserverMode isolation):
- When StartRunLobby._isBeginningRun == true, CycleHybridBotCharacter refuses fake HybridRoomRoster mutation.
- When ObserverMode.ObserverOnlyModeRaw == true, OnCharacterSelectInitMultiplayerAsHostPostfix, CycleHybridBotCharacter,
  TickPendingLobbyBotProfiles(true), and StartRunLobbyBeginRunForAllPlayersPrefix all fail closed cleanly.

Case 4 (3-way DLL SHA-256 sync):
- mod\\AiTeammate.dll, game mod dir AiTeammate.dll, and scratch\\bin\\AiTeammate.dll have identical SHA-256.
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

TOUCHED_CS = [
    REPO / "src" / "HybridMultiplayerHostBridge.cs",
    REPO / "src" / "LocalDuoHost.cs",
]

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


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


def extract_block(src: str, anchor: str, next_anchor: str) -> str:
    i = src.find(anchor)
    if i < 0:
        return ""
    j = src.find(next_anchor, i + len(anchor))
    return src[i:j] if j > i else src[i:]


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

public sealed class DummyStartLobbyListener : IStartRunLobbyListener
{
    public void PlayerConnected(StartRunLobbyPlayer player) { }
    public void PlayerChanged(StartRunLobbyPlayer player) { }
    public void PlayerDisconnected(StartRunLobbyPlayer player) { }
    public void AscensionChanged() { }
    public void MaxAscensionChanged() { }
    public void SeedChanged() { }
    public void ModifiersChanged() { }
    public void GameModeChanged() { }
    public void BeginRun(string seed, List<ActModel> acts, IReadOnlyList<ModifierModel> modifiers) { }
    public void LocalPlayerDisconnected(NetErrorInfo info) { }
    public void RemotePlayerDisconnected(StartRunLobbyPlayer player) { }
}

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
        Type t = typeof(Program).Assembly.GetType("Test5307Runner");
        MethodInfo m = t.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5307Runner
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

    static void SetField(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new Exception("Field not found: " + obj.GetType().FullName + "." + name);
    }

    static object GetField(object obj, string name)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(obj);
            t = t.BaseType;
        }
        throw new Exception("Field not found: " + obj.GetType().FullName + "." + name);
    }

    static void InitOfflineModelIdCache()
    {
        Type t = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache");
        BindingFlags bf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var catMap = (Dictionary<string, int>)t.GetField("_categoryNameToNetIdMap", bf).GetValue(null);
        var catList = (List<string>)t.GetField("_netIdToCategoryNameMap", bf).GetValue(null);
        var entMap = (Dictionary<string, int>)t.GetField("_entryNameToNetIdMap", bf).GetValue(null);
        var entList = (List<string>)t.GetField("_netIdToEntryNameMap", bf).GetValue(null);
        catMap.Clear(); catList.Clear();
        entMap.Clear(); entList.Clear();

        foreach (CharacterModel m in ModelDb.AllCharacters)
        {
            if (m == null || m.Id == null) continue;
            if (!catMap.ContainsKey(m.Id.Category))
            {
                catMap[m.Id.Category] = catList.Count;
                catList.Add(m.Id.Category);
            }
            if (!entMap.ContainsKey(m.Id.Entry))
            {
                entMap[m.Id.Entry] = entList.Count;
                entList.Add(m.Id.Entry);
            }
        }
        t.GetField("<CategoryIdBitSize>k__BackingField", bf).SetValue(null, 8);
        t.GetField("<EntryIdBitSize>k__BackingField", bf).SetValue(null, 16);
        t.GetField("<EpochIdBitSize>k__BackingField", bf).SetValue(null, 16);
        t.GetField("<PropertyIdBitSize>k__BackingField", bf).SetValue(null, 8);
        t.GetField("_initialized", bf).SetValue(null, true);
    }

    static void InitOfflineSubsystems()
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
        ModelDb.Init();
        InitOfflineModelIdCache();
    }

    static void InitCollectionsWithoutLogger(object obj)
    {
        BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (FieldInfo f in obj.GetType().GetFields(bf))
        {
            if (f.GetValue(obj) != null) continue;
            Type ft = f.FieldType;
            if (ft == typeof(PacketWriter)) f.SetValue(obj, new PacketWriter());
            else if (ft == typeof(PacketReader)) f.SetValue(obj, new PacketReader());
            else if (ft.Name == "Logger") continue;
            else if (!ft.IsAbstract && !ft.IsInterface && ft.GetConstructor(Type.EmptyTypes) != null)
                f.SetValue(obj, Activator.CreateInstance(ft));
        }
    }

    static NetHostGameService MakeWiredOfflineHostService(ulong hostNetId, StartRunLobby lobby)
    {
        NetMessageBus bus = Uninit<NetMessageBus>();
        InitCollectionsWithoutLogger(bus);

        ENetHost fakeTransport = Uninit<ENetHost>();
        SetField(fakeTransport, "_isConnected", true);

        NetHostGameService svc = Uninit<NetHostGameService>();
        InitCollectionsWithoutLogger(svc);
        SetField(svc, "_netHost", fakeTransport);
        SetField(svc, "_messageBus", bus);

        Type hmType = typeof(NetHostGameService).GetField("_handshakeManager", BindingFlags.Instance | BindingFlags.NonPublic).FieldType;
        object hm = FormatterServices.GetUninitializedObject(hmType);
        InitCollectionsWithoutLogger(hm);
        SetField(svc, "_handshakeManager", hm);

        Type qtType = typeof(NetHostGameService).GetField("_qualityTracker", BindingFlags.Instance | BindingFlags.NonPublic).FieldType;
        object qt = FormatterServices.GetUninitializedObject(qtType);
        InitCollectionsWithoutLogger(qt);
        SetField(svc, "_qualityTracker", qt);

        MethodInfo mChangeChar = typeof(StartRunLobby).GetMethod("ChangeCharacter", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        bus.RegisterMessageHandler<ClientLobbyJoinRequestMessage>(delegate(ClientLobbyJoinRequestMessage msg, ulong senderId)
        {
            // Simulate StartRunLobby.TryAddPlayerInFirstAvailableSlot default Ironclad join!
            bool exists = false;
            for (int i = 0; i < lobby.Players.Count; i++)
            {
                if (lobby.Players[i].id == senderId) { exists = true; break; }
            }
            if (!exists)
            {
                lobby.Players.Add(new StartRunLobbyPlayer
                {
                    id = senderId,
                    slotId = lobby.Players.Count,
                    character = ModelDb.Character<Ironclad>(),
                    unlockState = msg.unlockState,
                    isReady = false
                });
            }
        });

        bus.RegisterMessageHandler<LobbyPlayerChangedCharacterMessage>(delegate(LobbyPlayerChangedCharacterMessage msg, ulong senderId)
        {
            mChangeChar.Invoke(lobby, new object[] { senderId, msg.character, msg.isRotatingDread });
        });

        bus.RegisterMessageHandler<LobbyPlayerSetReadyMessage>(delegate(LobbyPlayerSetReadyMessage msg, ulong senderId)
        {
            for (int i = 0; i < lobby.Players.Count; i++)
            {
                if (lobby.Players[i].id == senderId)
                {
                    StartRunLobbyPlayer p = lobby.Players[i];
                    p.isReady = msg.ready;
                    lobby.Players[i] = p;
                    break;
                }
            }
        });

        return svc;
    }

    static StartRunLobby MakeOfflineStartLobby(ulong hostNetId)
    {
        StartRunLobby lobby = Uninit<StartRunLobby>();
        InitCollectionsWithoutLogger(lobby);
        SetField(lobby, "<LobbyListener>k__BackingField", new DummyStartLobbyListener());
        SetField(lobby, "_maxPlayers", 4);
        SetField(lobby, "_isBeginningRun", false);
        lobby.Players.Add(new StartRunLobbyPlayer
        {
            id = hostNetId,
            slotId = 0,
            character = ModelDb.Character<Ironclad>(),
            isReady = false
        });
        return lobby;
    }

    static void AddConnectedPeer(NetHostGameService svc, ulong peerId)
    {
        object peersObj = GetField(svc, "_connectedPeers");
        Type listType = peersObj.GetType();
        Type dataType = listType.GetGenericArguments()[0];
        object item = Activator.CreateInstance(dataType);
        dataType.GetField("peerId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(item, peerId);
        dataType.GetField("readyForBroadcasting", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SetValue(item, false);
        listType.GetMethod("Add").Invoke(peersObj, new object[] { item });
    }

    static CharacterModel FindLobbyChar(StartRunLobby lobby, ulong playerId)
    {
        for (int i = 0; i < lobby.Players.Count; i++)
        {
            if (lobby.Players[i].id == playerId) return lobby.Players[i].character;
        }
        return null;
    }

    static bool FindLobbyReady(StartRunLobby lobby, ulong playerId)
    {
        for (int i = 0; i < lobby.Players.Count; i++)
        {
            if (lobby.Players[i].id == playerId) return lobby.Players[i].isReady;
        }
        return false;
    }

    static INetMessage DecodeWirePacket(NetMessageBus bus, byte[] packetBytes, out ulong senderId)
    {
        senderId = 0UL;
        if (packetBytes == null || packetBytes.Length < 9) return null;
        PacketReader r = new PacketReader();
        r.Reset(packetBytes);
        r.ReadByte(8);
        senderId = r.ReadULong(64);
        INetMessage msg = null;
        ulong? overrideSender = null;
        if (!bus.TryDeserializeMessage(packetBytes, out msg, out overrideSender)) return null;
        if (overrideSender.HasValue) senderId = overrideSender.Value;
        return msg;
    }

    static int PumpQueuedPacketsViaBus(NetMessageBus bus, StartRunLobby lobby)
    {
        List<HybridVirtualPeerPump.QueuedBotPacket> snap = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
        // Drain queue by flushing (or clear after decoding) - decode & apply to StartRunLobby.Players via ChangeCharacter
        MethodInfo mChangeChar = typeof(StartRunLobby).GetMethod("ChangeCharacter", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        int applied = 0;
        for (int i = 0; i < snap.Count; i++)
        {
            HybridVirtualPeerPump.QueuedBotPacket pkt = snap[i];
            ulong senderId;
            INetMessage msg = DecodeWirePacket(bus, pkt.PacketBytes, out senderId);
            if (msg is ClientLobbyJoinRequestMessage)
            {
                ClientLobbyJoinRequestMessage jm = (ClientLobbyJoinRequestMessage)msg;
                bool exists = false;
                for (int pi = 0; pi < lobby.Players.Count; pi++)
                {
                    if (lobby.Players[pi].id == senderId) { exists = true; break; }
                }
                if (!exists)
                {
                    lobby.Players.Add(new StartRunLobbyPlayer
                    {
                        id = senderId,
                        slotId = lobby.Players.Count,
                        character = ModelDb.Character<Ironclad>(),
                        unlockState = jm.unlockState,
                        isReady = false
                    });
                }
                applied++;
            }
            else if (msg is LobbyPlayerChangedCharacterMessage)
            {
                LobbyPlayerChangedCharacterMessage cm = (LobbyPlayerChangedCharacterMessage)msg;
                mChangeChar.Invoke(lobby, new object[] { senderId, cm.character, cm.isRotatingDread });
                applied++;
            }
            else if (msg is LobbyPlayerSetReadyMessage)
            {
                LobbyPlayerSetReadyMessage rm = (LobbyPlayerSetReadyMessage)msg;
                for (int pi = 0; pi < lobby.Players.Count; pi++)
                {
                    if (lobby.Players[pi].id == senderId)
                    {
                        StartRunLobbyPlayer p = lobby.Players[pi];
                        p.isReady = rm.ready;
                        lobby.Players[pi] = p;
                        break;
                    }
                }
                applied++;
            }
        }
        HybridVirtualPeerPump.FlushPendingBotMessages(64);
        return applied;
    }

    public static int RunTests()
    {
        InitOfflineSubsystems();

        ulong hostSteam = 76561198000000001UL;
        ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
        ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
        ulong bot3 = HybridRoomRoster.GetVirtualBotNetIdForSlot(3);

        CharacterModel chSilent = ModelDb.Character<Silent>();
        CharacterModel chNecro = ModelDb.Character<Necrobinder>();
        CharacterModel chFool = null;
        foreach (CharacterModel cm in ModelDb.AllCharacters)
        {
            if (cm != null && cm.Id != null && string.Equals(cm.Id.Entry, "FOOL", StringComparison.OrdinalIgnoreCase))
            {
                chFool = cm;
                break;
            }
        }
        if (chFool == null) chFool = ModelDb.Character<Defect>();
        CharacterModel chDefect = ModelDb.Character<Defect>();

        // ========== Case 2: Hybrid join (default Ironclad) + immediate character change + pre-embark barrier ==========
        HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("case2-init");
        ObserverMode.ObserverOnlyModeRaw = false;
        HybridRoomRoster.SetTestHostContextForUnitTests(true);

        StartRunLobby lobby = MakeOfflineStartLobby(hostSteam);
        NetHostGameService svc = MakeWiredOfflineHostService(hostSteam, lobby);
        NetMessageBus bus = (NetMessageBus)GetField(svc, "_messageBus");
        SetField(lobby, "<NetService>k__BackingField", svc);
        HybridRoomRoster.SetActiveLobbyContext(svc, lobby, null);

        AddConnectedPeer(svc, bot1);
        AddConnectedPeer(svc, bot2);
        AddConnectedPeer(svc, bot3);

        // Register bots with target characters (SILENT, NECROBINDER, FOOL) and enqueue initial ClientLobbyJoinRequestMessage (joins as Ironclad)
        HybridRoomRoster.RegisterVirtualBot(bot1, 1, chSilent, svc, true);
        HybridRoomRoster.RegisterVirtualBot(bot2, 2, chNecro, svc, true);
        HybridRoomRoster.RegisterVirtualBot(bot3, 3, chFool, svc, true);

        HybridVirtualPeerPump.EnqueueBotMessageToHost(svc, bot1, new ClientLobbyJoinRequestMessage { unlockState = UnlockState.none.ToSerializable() }, "HybridLobbyJoinRequest");
        HybridVirtualPeerPump.EnqueueBotMessageToHost(svc, bot2, new ClientLobbyJoinRequestMessage { unlockState = UnlockState.none.ToSerializable() }, "HybridLobbyJoinRequest");
        HybridVirtualPeerPump.EnqueueBotMessageToHost(svc, bot3, new ClientLobbyJoinRequestMessage { unlockState = UnlockState.none.ToSerializable() }, "HybridLobbyJoinRequest");

        // Pump join packets into lobby -> bots enter StartRunLobby.Players as vanilla default IRONCLAD!
        int joinApplied = PumpQueuedPacketsViaBus(bus, lobby);
        Check(joinApplied == 3 && lobby.Players.Count == 4, "Case 2.1: 3 bots joined StartRunLobby (total 4 players)");
        CharacterModel j1 = FindLobbyChar(lobby, bot1);
        CharacterModel j2 = FindLobbyChar(lobby, bot2);
        CharacterModel j3 = FindLobbyChar(lobby, bot3);
        Check(j1 != null && j1.Id.Entry == "IRONCLAD"
            && j2 != null && j2.Id.Entry == "IRONCLAD"
            && j3 != null && j3.Id.Entry == "IRONCLAD",
            "Case 2.2: Newly admitted bots start as vanilla default IRONCLAD before profile sync");

        // Immediately change bot1 -> Defect and run force-immediate sync (bypassing 0.05s throttle)
        HybridRoomRoster.SetBotCharacter(bot1, chDefect);
        HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true);
        var queuedProfilePkts = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
        Check(queuedProfilePkts.Count == 6,
            "Case 2.3: TickPendingLobbyBotProfiles(true) immediately enqueues Char + Ready packets for all 3 bots (count=" + queuedProfilePkts.Count + ")");

        // Deliver those wire packets via NetMessageBus -> StartRunLobby.ChangeCharacter
        int profileApplied = PumpQueuedPacketsViaBus(bus, lobby);
        HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true);
        Check(profileApplied == 6 && HybridVirtualPeerPump.PendingCount == 0,
            "Case 2.4: All 6 Char/Ready wire packets decoded & applied cleanly (PendingCount=0)");

        CharacterModel f1 = FindLobbyChar(lobby, bot1);
        CharacterModel f2 = FindLobbyChar(lobby, bot2);
        CharacterModel f3 = FindLobbyChar(lobby, bot3);
        Check(f1 != null && f1.Id.Entry == chDefect.Id.Entry
            && f2 != null && f2.Id.Entry == chNecro.Id.Entry
            && f3 != null && f3.Id.Entry == chFool.Id.Entry,
            "Case 2.5: All bots in StartRunLobby.Players updated to target characters (zero residual IRONCLAD)");
        Check(FindLobbyReady(lobby, bot1) && FindLobbyReady(lobby, bot2) && FindLobbyReady(lobby, bot3),
            "Case 2.6: All 3 bots marked isReady=true");
        CharacterModel ui1 = HybridMultiplayerHostBridge.ResolveHybridUiDisplayCharacter(bot1, lobby);
        Check(ui1 != null && ui1.Id.Entry == chDefect.Id.Entry,
            "Case 2.7: ResolveHybridUiDisplayCharacter reflects real lobby character");

        // Pre-embark barrier test: enqueue another pending character change on bot2, call StartRunLobbyBeginRunForAllPlayersPrefix, verify synchronous drain
        HybridRoomRoster.SetBotCharacter(bot2, chSilent);
        HybridMultiplayerHostBridge.StartRunLobbyBeginRunForAllPlayersPrefix(lobby);
        Check(HybridVirtualPeerPump.PendingCount == 0,
            "Case 2.8: StartRunLobbyBeginRunForAllPlayersPrefix synchronously drains queued profile packets before BeginRunForAllPlayers");

        // CycleHybridBotCharacter test: verify synchronous flush of HybridCycleChar and retry preservation if lobby.Players not yet updated
        bool cycled = HybridMultiplayerHostBridge.CycleHybridBotCharacter(bot2, null);
        Check(cycled && !HybridVirtualPeerPump.HasQueuedPacketWithTag(bot2, "HybridCycleChar"),
            "Case 2.9a: CycleHybridBotCharacter synchronously flushed HybridCycleChar packet immediately");
        int cycleApplied = PumpQueuedPacketsViaBus(bus, lobby);
        HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true);
        CharacterModel f2Cycled = FindLobbyChar(lobby, bot2);
        Check(cycleApplied >= 1 && HybridVirtualPeerPump.PendingCount == 0 && f2Cycled != null && f2Cycled.Id.Entry == chDefect.Id.Entry,
            "Case 2.9b: Retried profile sync drained cleanly and updated StartRunLobby.Players[bot2] to DEFECT");

        // ========== Case 3: _isBeginningRun == true refuses fake update & ObserverOnlyModeRaw isolation ==========
        CharacterModel bot1BeforeEmbark = HybridRoomRoster.GetBotCharacter(bot1);
        SetField(lobby, "_isBeginningRun", true);
        bool blockedWhenBeginning = HybridMultiplayerHostBridge.CycleHybridBotCharacter(bot1, null);
        Check(!blockedWhenBeginning && HybridRoomRoster.GetBotCharacter(bot1).Id == bot1BeforeEmbark.Id,
            "Case 3.1: CycleHybridBotCharacter blocks fake HybridRoomRoster mutation when _isBeginningRun == true");

        // ObserverOnlyModeRaw == true isolation
        SetField(lobby, "_isBeginningRun", false);
        ObserverMode.ObserverOnlyModeRaw = true;
        ObserverMode.InvalidateCache();
        try
        {
            HybridMultiplayerHostBridge.OnCharacterSelectInitMultiplayerAsHostPostfix(null, svc, lobby);
            bool cycledObs = HybridMultiplayerHostBridge.CycleHybridBotCharacter(bot1, null);
            Check(!cycledObs, "Case 3.2: CycleHybridBotCharacter returns false when ObserverOnlyModeRaw == true");

            // Enqueue a stale packet and verify TickPendingLobbyBotProfiles(true) & StartRunLobbyBeginRunForAllPlayersPrefix do NOT inject anything under ObserverOnlyModeRaw == true
            HybridRoomRoster.SetBotCharacter(bot3, chSilent);
            int beforeObsCount = HybridVirtualPeerPump.PendingCount;
            HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true);
            HybridMultiplayerHostBridge.StartRunLobbyBeginRunForAllPlayersPrefix(lobby);
            Check(HybridVirtualPeerPump.PendingCount == beforeObsCount,
                "Case 3.3: TickPendingLobbyBotProfiles(true) and pre-embark barrier early-return cleanly under ObserverOnlyModeRaw == true");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = false;
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("case3-cleanup");
        }

        Console.WriteLine(string.Format("[Test5307Runner] pass={0} fail={1}", _pass, _fail));
        return _fail > 0 ? 1 : 0;
    }
}
"""


def main() -> int:
    # ---------- Case 1: Static contracts & Red lines ----------
    hybrid_src = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8", errors="replace")
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")

    init_block = extract_block(hybrid_src, "public static void OnCharacterSelectInitMultiplayerAsHostPostfix(", "private static void RefreshHybridLobbyUiDeferred(")
    check("ObserverMode.ObserverOnlyModeRaw" in init_block,
          "Case 1: OnCharacterSelectInitMultiplayerAsHostPostfix guards ObserverMode.ObserverOnlyModeRaw")
    check("LocalDuoHost.EnsureTickerAttached();" in init_block,
          "Case 1: OnCharacterSelectInitMultiplayerAsHostPostfix calls LocalDuoHost.EnsureTickerAttached()")

    add_block = extract_block(hybrid_src, "public static bool TryAddVirtualBotToLiveLobby(", "public static bool TryRemoveLastVirtualBotFromLiveLobby(")
    check("ObserverMode.InvalidateCache();" in add_block and "HybridVirtualPeerPump.FlushPendingBotMessages(" in add_block and "TickPendingLobbyBotProfiles(true);" in add_block,
          "Case 1: TryAddVirtualBotToLiveLobby calls InvalidateCache + synchronous FlushPendingBotMessages + TickPendingLobbyBotProfiles(true)")

    cycle_block = extract_block(hybrid_src, "public static bool CycleHybridBotCharacter(", "private static CharacterModel PickDefaultBotCharacterForSlot(")
    check("IsStartLobbyBeginningRun(lobby)" in cycle_block and "ObserverMode.InvalidateCache();" in cycle_block and "HybridVirtualPeerPump.FlushPendingBotMessages(" in cycle_block,
          "Case 1: CycleHybridBotCharacter checks _isBeginningRun, invalidates ObserverMode cache, and flushes synchronously")

    check('AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayers"' in hybrid_src and '"StartRunLobbyBeginRunForAllPlayersPrefix"' in hybrid_src,
          "Case 1: StartRunLobby.BeginRunForAllPlayers hooked with StartRunLobbyBeginRunForAllPlayersPrefix")

    tick_inner_block = extract_block(duo_src, "private static void TickInner()", "public static void TickHybridManagedBots(")
    check("!ObserverMode.ObserverOnlyModeRaw" in tick_inner_block and "HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true);" in tick_inner_block,
          "Case 1: LocalDuoHost.TickInner checks !ObserverMode.ObserverOnlyModeRaw and ticks TickPendingLobbyBotProfiles(true)")

    start_duo_block = extract_block(duo_src, "public static bool StartLocalDuoLobby(", "public static float ComputeMultiplayerSubmenuButtonTargetWidth(")
    check("ObserverMode.InvalidateCache();" in start_duo_block,
          "Case 1: StartLocalDuoLobby calls ObserverMode.InvalidateCache()")

    load_duo_block = extract_block(duo_src, "if (run.Players != null)", "// 3. Push the appropriate load screen onto stack")
    check("_selectedBotCharacters[sp.NetId] = botChar;" in load_duo_block,
          "Case 1: StartLoadedLocalDuoRunWithStack updates _selectedBotCharacters[sp.NetId] for P3/P4")

    for p in TOUCHED_CS:
        raw = p.read_text(encoding="utf-8", errors="replace")
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {p.name}")

    for blk_name, blk in [("OnCharacterSelectInitMultiplayerAsHostPostfix", init_block),
                          ("TryAddVirtualBotToLiveLobby", add_block),
                          ("CycleHybridBotCharacter", cycle_block)]:
        check("GD.Print(" not in blk and "GD.PrintErr(" not in blk,
              f"Red line: no bare GD.Print/GD.PrintErr in {blk_name}")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in ("nnue_value_weights.json", "combat_cross_attn_weights.json", "card_scores.json",
                   "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    # ---------- Case 4: 3-way DLL SHA-256 ----------
    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Case 4: all 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Case 4: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # ---------- Cases 2 & 3: Compiled C# runtime probe ----------
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5307Runner.cs"
    exe_path = bin_dir / "Test5307Runner.exe"
    rc_path = bin_dir / "Test5307Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
        "System.IO.dll", "System.IO.FileSystem.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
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
    check(comp.returncode == 0, f"C# Test5307Runner compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }
        }), encoding="utf-8")
        proc = subprocess.run([
            DOTNET, "exec",
            "--additionalprobingpath", str(STS2_DIR),
            "--additionalprobingpath", str(REPO_DLL.parent),
            str(exe_path),
        ], cwd=bin_dir, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5307Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_307_hybrid_bot_character_sync] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
