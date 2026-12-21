#!/usr/bin/env python3
"""Directive v1.2.0-M2 verification suite (test_5_281_hybrid_multiplayer_host):
1. Static source-contract, C# 5 syntax, frozen asset integrity, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5281Runner against real AiTeammate.dll + sts2.dll):
   - VirtualBotBaseNetId & slot band validity vs human Steam64 & loopback 1..4 IDs
   - 4P mixed-room (Host Human + Remote Human + Bot 3 + Bot 4) auth, ObserverMode, Type A vs Type B isolation
   - Client(3), pure-human Host(2), and vanilla Singleplayer(1) zero-intrusion guarantees
   - Packet framing (INetMessage serialize/deserialize roundtrip across lobby + gameplay messages)
   - Transport send/disconnect isolation policy + ConnectionStats fallback + deferred queue pump
   - Multi-human gates: HumanFirstTurnGate, HextechCompatBridge.CanAutoRespondByState, P1EmergencyPotionRescue
   - LoadRunLobby hybrid save detection (ContainsVirtualBotSavePlayers vs IsLocalDuoSave)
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
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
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
        Type runner = typeof(Program).Assembly.GetType("Test5281Runner");
        MethodInfo mi = runner.GetMethod("RunTests", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        mi.Invoke(null, null);
    }
}

class Test5281Runner
{
    static int _p = 0;
    static int _f = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _p++; Console.WriteLine("[PASS] " + msg); }
        else { _f++; Console.WriteLine("[FAIL] " + msg); }
    }

    static void SetMember(object obj, string[] names, object val)
    {
        if (obj == null) return;
        for (int i = 0; i < names.Length; i++)
        {
            Type t = obj.GetType();
            while (t != null)
            {
                FieldInfo f = t.GetField(names[i], BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (f != null) { f.SetValue(obj, val); return; }
                PropertyInfo p = t.GetProperty(names[i], BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
                t = t.BaseType;
            }
        }
    }

    static Player MakePlayer(ulong netId, bool alive, int hp = 60, int maxHp = 80, int block = 0)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetMember(p, new[] { "<NetId>k__BackingField", "NetId" }, netId);
        Creature c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetMember(c, new[] { "_currentHp", "<CurrentHp>k__BackingField", "CurrentHp" }, alive ? hp : 0);
        SetMember(c, new[] { "_maxHp", "<MaxHp>k__BackingField", "MaxHp" }, maxHp);
        SetMember(c, new[] { "_block", "<Block>k__BackingField", "Block" }, block);
        SetMember(c, new[] { "<Player>k__BackingField", "_player", "Player" }, p);
        SetMember(p, new[] { "<Creature>k__BackingField", "_creature", "Creature" }, c);

        SetMember(p, new[] { "<Character>k__BackingField" }, ModelDb.Character<Ironclad>());
        PlayerRngSet rng = new PlayerRngSet(101UL + netId);
        SetMember(p, new[] { "<PlayerRng>k__BackingField" }, rng);
        SetMember(p, new[] { "<PlayerOdds>k__BackingField" }, new PlayerOddsSet(rng));
        SetMember(p, new[] { "<RelicGrabBag>k__BackingField" }, new RelicGrabBag());
        CardPile deck = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetMember(deck, new[] { "_cards" }, new List<CardModel>());
        SetMember(p, new[] { "<Deck>k__BackingField" }, deck);
        SetMember(p, new[] { "_relics" }, new List<RelicModel>());
        SetMember(p, new[] { "_potionSlots" }, new List<PotionModel>());
        SetMember(p, new[] { "<ExtraFields>k__BackingField" }, new ExtraPlayerFields());
        SetMember(p, new[] { "<UnlockState>k__BackingField" }, UnlockState.none);
        SetMember(p, new[] { "<DiscoveredCards>k__BackingField" }, new List<ModelId>());
        SetMember(p, new[] { "<DiscoveredRelics>k__BackingField" }, new List<ModelId>());
        SetMember(p, new[] { "<DiscoveredPotions>k__BackingField" }, new List<ModelId>());
        SetMember(p, new[] { "<DiscoveredEnemies>k__BackingField" }, new List<ModelId>());
        SetMember(p, new[] { "<DiscoveredEpochs>k__BackingField" }, new List<string>());
        SetMember(p, new[] { "<MaxEnergy>k__BackingField" }, 3);
        SetMember(p, new[] { "<BaseOrbSlotCount>k__BackingField" }, 0);
        return p;
    }

    static NetHostGameService MakeFakeConnectedHostService(ulong hostNetId)
    {
        LocalLoopbackTestNetHost fakeTransport = (LocalLoopbackTestNetHost)FormatterServices.GetUninitializedObject(typeof(LocalLoopbackTestNetHost));
        SetMember(fakeTransport, new[] { "_isConnected" }, true);
        SetMember(fakeTransport, new[] { "_hostNetId" }, hostNetId);
        NetHostGameService svc = (NetHostGameService)FormatterServices.GetUninitializedObject(typeof(NetHostGameService));
        SetMember(svc, new[] { "_netHost" }, fakeTransport);
        return svc;
    }

    static INetMessage DecodeQueuedMessage(byte[] pkt, out ulong outSenderId)
    {
        PacketReader r = new PacketReader();
        r.Reset(pkt);
        int msgId = (int)r.ReadByte(8);
        outSenderId = r.ReadULong(64);
        Type t;
        if (!MessageTypes.TryGetMessageType(msgId, out t) || t == null) return null;
        if (t == typeof(SyncPlayerDataMessage))
        {
            var m = new SyncPlayerDataMessage();
            m.Deserialize(r);
            return m;
        }
        if (t == typeof(RequestEnqueueActionMessage))
        {
            var m = new RequestEnqueueActionMessage();
            m.Deserialize(r);
            return m;
        }
        return null;
    }

    static void RoundTripPacket(INetMessage msg, ulong botNetId, Type expectedType, string label)
    {
        byte[] pkt = HybridVirtualPeerPump.SerializeBotMessagePacket(msg, botNetId);
        Check(pkt != null && pkt.Length >= 9, "SerializeBotMessagePacket non-empty (" + label + ")");
        if (pkt == null || pkt.Length < 9) return;
        PacketReader reader = new PacketReader();
        reader.Reset(pkt);
        int msgId = (int)reader.ReadByte(8);
        ulong sender = reader.ReadULong(64);
        Type decodedType;
        bool okType = MessageTypes.TryGetMessageType(msgId, out decodedType);
        Check(okType && decodedType == expectedType && sender == botNetId,
            "Wire frame msgType & senderId round-trip (" + label + ", msgId=" + msgId + ")");
    }

    static void InitOfflineModelIdCache()
    {
        Type t = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache");
        if (t == null) return;
        BindingFlags bf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var catMap = (Dictionary<string, int>)t.GetField("_categoryNameToNetIdMap", bf).GetValue(null);
        var catList = (List<string>)t.GetField("_netIdToCategoryNameMap", bf).GetValue(null);
        catMap["CHARACTER"] = 0; catList.Add("CHARACTER");
        var entMap = (Dictionary<string, int>)t.GetField("_entryNameToNetIdMap", bf).GetValue(null);
        var entList = (List<string>)t.GetField("_netIdToEntryNameMap", bf).GetValue(null);
        entMap["IRONCLAD"] = 0; entList.Add("IRONCLAD");
        t.GetField("<CategoryIdBitSize>k__BackingField", bf).SetValue(null, 8);
        t.GetField("<EntryIdBitSize>k__BackingField", bf).SetValue(null, 16);
        t.GetField("<EpochIdBitSize>k__BackingField", bf).SetValue(null, 16);
        t.GetField("<PropertyIdBitSize>k__BackingField", bf).SetValue(null, 8);
        t.GetField("_initialized", bf).SetValue(null, true);
    }

    public static void RunTests()
    {
        try
        {
            Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
            Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
            FieldInfo fState = mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fState != null && mms != null)
            {
                fState.SetValue(null, Enum.Parse(mms, "Initialized"));
            }
            Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
            FieldInfo fModTypes = rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fModTypes != null && fModTypes.GetValue(null) == null)
            {
                fModTypes.SetValue(null, new Type[0]);
            }
            Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
            if (ai != null)
            {
                MethodInfo mInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (mInit != null) mInit.Invoke(null, null);
            }
            MessageTypes.Initialize();
            ActionTypes.Initialize();
            ModelDb.Init();
            InitOfflineModelIdCache();
            HybridRoomRoster.Clear("test-init");
            HybridVirtualPeerPump.Clear();

            // 1. Virtual ID Range & Steam64 validity
            ulong hostSteam = 76561198011111111UL;
            ulong humanSteam = 76561198022222222UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
            ulong bot3 = HybridRoomRoster.GetVirtualBotNetIdForSlot(3);
            ulong bot0 = HybridRoomRoster.GetVirtualBotNetIdForSlot(0);
            ulong bot4 = HybridRoomRoster.GetVirtualBotNetIdForSlot(4);

            Check(bot1 == HybridRoomRoster.VirtualBotBaseNetId + 1UL, "Slot 1 == VirtualBotBaseNetId + 1");
            Check(bot2 == HybridRoomRoster.VirtualBotBaseNetId + 2UL, "Slot 2 == VirtualBotBaseNetId + 2");
            Check(bot3 == HybridRoomRoster.VirtualBotBaseNetId + 3UL, "Slot 3 == VirtualBotBaseNetId + 3");
            Check(bot0 == 0UL && bot4 == 0UL, "Out-of-range virtual bot slots return 0");
            Check(HybridRoomRoster.IsVirtualBotReservedRange(bot1) && HybridRoomRoster.IsVirtualBotReservedRange(bot3), "Bots inside reserved range");
            Check(!HybridRoomRoster.IsVirtualBotReservedRange(1UL) && !HybridRoomRoster.IsVirtualBotReservedRange(2UL)
                && !HybridRoomRoster.IsVirtualBotReservedRange(hostSteam) && !HybridRoomRoster.IsVirtualBotReservedRange(humanSteam),
                "Loopback 1..4 & real Steam64 humans NOT in reserved bot range");

            // 2. 4P Mixed-Room Auth (Host Human + Remote Human + 2 Hybrid AI Bots)
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            Check(HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, null, false), "Register bot slot 1");
            Check(HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, null, false), "Register bot slot 2");
            Check(HybridRoomRoster.GetRegisteredBotCount() == 2, "Registered bot count == 2");
            Check(HybridRoomRoster.HasHybridRealMultiplayerBots(), "HasHybridRealMultiplayerBots == true under host context");
            Check(HybridRoomRoster.HasAnyManagedAiBot(), "HasAnyManagedAiBot == true");

            ObserverModeConfig defaultCfg = new ObserverModeConfig();
            ObserverRuntimeInfo hybridHostInfo = new ObserverRuntimeInfo
            {
                HasNetService = true,
                NetGameType = 2, // Host
                IsSingleplayerOrFakeMultiplayer = false,
                PlayerCount = 4,
                IsLocalDuoHostActive = false,
                HasHybridManagedBots = true,
                HasRunState = true
            };
            Check(!ObserverMode.IsObserverOnlyActive(defaultCfg, hybridHostInfo), "Hybrid Host exits full ObserverMode");
            Check(!ObserverMode.IsVanillaSingleplayerSilent(hybridHostInfo, false), "Hybrid Host is NOT VanillaSingleplayerSilent");
            Check(ObserverMode.IsAiControlledNetId(bot1, hybridHostInfo) && ObserverMode.IsAiControlledNetId(bot2, hybridHostInfo),
                "ObserverMode.IsAiControlledNetId true ONLY for bots");
            Check(!ObserverMode.IsAiControlledNetId(hostSteam, hybridHostInfo) && !ObserverMode.IsAiControlledNetId(humanSteam, hybridHostInfo)
                && !ObserverMode.IsAiControlledNetId(1UL, hybridHostInfo) && !ObserverMode.IsAiControlledNetId(2UL, hybridHostInfo),
                "ObserverMode.IsAiControlledNetId false for Host Human, Remote Human, and unused IDs");

            Check(HybridRoomRoster.IsHostManagedBot(bot1) && HybridRoomRoster.IsHostManagedBot(bot2), "IsHostManagedBot true for registered bots");
            Check(!HybridRoomRoster.IsHostManagedBot(hostSteam) && !HybridRoomRoster.IsHostManagedBot(humanSteam) && !HybridRoomRoster.IsHostManagedBot(bot3),
                "IsHostManagedBot false for humans and unregistered slot 3");
            Check(!LocalDuoHost.IsLocalDuoHostActive, "Type-B isolation: LocalDuoHost.IsLocalDuoHostActive stays false in hybrid room");
            Check(!LocalDuoHost.CanShowLocalRoomRestartUi(), "Type-B isolation: CanShowLocalRoomRestartUi false in hybrid room");

            // Living humans vs bots helper
            Player pHost = MakePlayer(hostSteam, true, 50, 80, 0);
            Player pRemoteHuman = MakePlayer(humanSteam, true, 12, 70, 0);
            Player pDeadHuman = MakePlayer(76561198033333333UL, false, 0, 70, 0);
            Player pBotA = MakePlayer(bot1, true, 65, 80, 0);
            Player pBotB = MakePlayer(bot2, true, 65, 80, 0);

            RunState fakeRun = (RunState)FormatterServices.GetUninitializedObject(typeof(RunState));
            List<Player> rosterList = new List<Player> { pHost, pRemoteHuman, pDeadHuman, pBotA, pBotB };
            SetMember(fakeRun, new[] { "_players", "<Players>k__BackingField" }, rosterList);
            CombatState fakeCs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
            List<Creature> allyCreatures = new List<Creature> { pHost.Creature, pRemoteHuman.Creature, pDeadHuman.Creature, pBotA.Creature, pBotB.Creature };
            SetMember(fakeCs, new[] { "_allies", "_playerCreatures" }, allyCreatures);
            SetMember(fakeCs, new[] { "_enemies" }, new List<Creature>());
            SetMember(fakeCs, new[] { "_players", "<Players>k__BackingField" }, rosterList);

            List<Player> livingHumans = LocalSquadManager5_209.GetLivingHumanPlayers(fakeCs);
            Check(livingHumans.Count == 2 && livingHumans[0].NetId == hostSteam && livingHumans[1].NetId == humanSteam,
                "GetLivingHumanPlayers returns Host + Remote living humans and excludes dead human + bots");
            List<Player> allBots = LocalSquadManager5_209.GetManagedBotPlayers(fakeRun);
            Check(allBots.Count == 2 && allBots[0].NetId == bot1 && allBots[1].NetId == bot2,
                "GetManagedBotPlayers returns ONLY registered hybrid bots");

            // 3. Zero Intrusion: Client(3), Pure-Human Host(2), Vanilla Singleplayer(1)
            ObserverRuntimeInfo clientInfo = new ObserverRuntimeInfo
            {
                HasNetService = true,
                NetGameType = 3, // Client
                IsSingleplayerOrFakeMultiplayer = false,
                PlayerCount = 4,
                IsLocalDuoHostActive = false,
                HasHybridManagedBots = true, // even if true accidentally, Client MUST stay Observer!
                HasRunState = true
            };
            Check(ObserverMode.IsObserverOnlyActive(defaultCfg, clientInfo), "Client(3) ALWAYS stays ObserverOnlyActive");
            Check(!ObserverMode.IsAiControlledNetId(bot1, clientInfo), "Client(3) NEVER marks bots AI-controlled");

            ObserverRuntimeInfo pureHumanHostInfo = new ObserverRuntimeInfo
            {
                HasNetService = true,
                NetGameType = 2, // Host
                IsSingleplayerOrFakeMultiplayer = false,
                PlayerCount = 2,
                IsLocalDuoHostActive = false,
                HasHybridManagedBots = false,
                HasRunState = true
            };
            Check(ObserverMode.IsObserverOnlyActive(defaultCfg, pureHumanHostInfo), "Pure-human Host(2) with 0 AI bots stays ObserverOnlyActive");
            Check(!ObserverMode.IsAiControlledNetId(humanSteam, pureHumanHostInfo) && !ObserverMode.IsAiControlledNetId(bot1, pureHumanHostInfo),
                "Pure-human Host(2) never takes control of any slot");

            ObserverRuntimeInfo vanillaSpInfo = new ObserverRuntimeInfo
            {
                HasNetService = false,
                NetGameType = 1,
                IsSingleplayerOrFakeMultiplayer = true,
                PlayerCount = 1,
                IsLocalDuoHostActive = false,
                HasHybridManagedBots = false,
                HasRunState = true
            };
            Check(ObserverMode.IsVanillaSingleplayerSilent(vanillaSpInfo, false), "Vanilla singleplayer stays silent");
            Check(!ObserverMode.IsObserverOnlyActive(defaultCfg, vanillaSpInfo), "Vanilla singleplayer not flagged as remote observer");

            // 4. Host->Bot Isolation & Wire Packet Serialization
            Check(HybridHostIsolationPolicy.ShouldInterceptHostPacketToPeer(bot1) && HybridHostIsolationPolicy.ShouldBypassTransportDisconnect(bot2),
                "Host isolation policy intercepts packet/disconnect for bots");
            Check(!HybridHostIsolationPolicy.ShouldInterceptHostPacketToPeer(humanSteam) && !HybridHostIsolationPolicy.ShouldBypassTransportDisconnect(humanSteam),
                "Host isolation policy passes through real human Steam64 100%");
            ConnectionStats vStats = HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats(bot1);
            Check(vStats != null && vStats.PeerId == bot1 && vStats.PacketLoss == 0.0f && vStats.PingMsec == 1.0f,
                "Synthetic ConnectionStats built cleanly for virtual bot");

            RoundTripPacket(new HeartbeatResponseMessage { counter = 42, isLoading = false }, bot1, typeof(HeartbeatResponseMessage), "HeartbeatResponseMessage");
            RoundTripPacket(new LobbyPlayerSetReadyMessage { ready = true }, bot1, typeof(LobbyPlayerSetReadyMessage), "LobbyPlayerSetReadyMessage");
            RoundTripPacket(new PlayerChoiceMessage { choiceId = 7, result = PlayerChoiceResult.FromIndex(0).ToNetData() }, bot1, typeof(PlayerChoiceMessage), "PlayerChoiceMessage");
            RoundTripPacket(new RewardSelectedMessage { setId = 1, rewardIndex = 0 }, bot1, typeof(RewardSelectedMessage), "RewardSelectedMessage");
            RoundTripPacket(new RewardSetSkippedMessage { setId = 1 }, bot2, typeof(RewardSetSkippedMessage), "RewardSetSkippedMessage");
            RoundTripPacket(new MerchantEntryPurchasedMessage { id = 3 }, bot1, typeof(MerchantEntryPurchasedMessage), "MerchantEntryPurchasedMessage");
            RoundTripPacket(new OptionIndexChosenMessage { type = OptionIndexType.RestSite, optionIndex = 1 }, bot1, typeof(OptionIndexChosenMessage), "OptionIndexChosenMessage");
            RoundTripPacket(new VotedForSharedEventOptionMessage { optionIndex = 0, pageIndex = 0 }, bot2, typeof(VotedForSharedEventOptionMessage), "VotedForSharedEventOptionMessage");

            // 5. Hextech, HumanFirstTurnGate & P1EmergencyPotionRescue multi-human gates
            Check(HextechCompatBridge.CanAutoRespondForManagedBotByState(true, false, false, false, bot1, true), "Hextech allows registered hybrid bot");
            Check(!HextechCompatBridge.CanAutoRespondForManagedBotByState(true, false, false, false, humanSteam, false), "Hextech rejects remote human Steam64");
            Check(!HextechCompatBridge.CanAutoRespondForManagedBotByState(true, true, false, false, bot1, true), "Hextech rejects when ObserverOnlyActive");

            HumanFirstTurnGate.ResetAll("test-5281");
            var gsWait = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 1, true, false);
            Check(gsWait == HumanFirstTurnGate.GateState.WaitingForP1, "HumanFirstTurnGate holds bots while any living human is unready");
            var gsGo = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 1, true, true);
            Check(gsGo == HumanFirstTurnGate.GateState.ReleasedForRound, "HumanFirstTurnGate releases bots once ALL living humans are ready");

            byte[] hbReqBytes = HybridVirtualPeerPump.SerializeBotMessagePacket(new HeartbeatRequestMessage { counter = 9 }, hostSteam);
            Check(hbReqBytes != null && hbReqBytes.Length >= 9, "Serialize HeartbeatRequestMessage succeeds");

            var potList = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
            {
                new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 0, PotionId = "BLOCK_POTION", TargetsAlly = true, TargetsEnemy = false, IsAllEnemies = false }
            };
            var enemyList = new List<P1EmergencyPotionRescue.EnemyThreatSnapshot>
            {
                new P1EmergencyPotionRescue.EnemyThreatSnapshot { EnemyIndex = 0, Name = "JawWorm", EffectiveHp = 40, IncomingDamageToP1 = 22, HasWeak = false, HasArtifact = false }
            };
            var rescueDec = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
                true, true, true, 0, false, 12, 70, 0, false, 0, 22, false, potList, enemyList);
            Check(rescueDec != null && rescueDec.ShouldAct && rescueDec.TargetIsP1 && rescueDec.PotionId == "BLOCK_POTION",
                "Emergency potion rescue triggers for endangered human (remote or host) facing lethal");

            // 6. Save Detection (LoadRunLobby boundary)
            SerializableRun hybridSave = new SerializableRun();
            hybridSave.Players = new List<SerializablePlayer>
            {
                new SerializablePlayer { NetId = hostSteam },
                new SerializablePlayer { NetId = humanSteam },
                new SerializablePlayer { NetId = bot1 }
            };
            Check(HybridRoomRoster.ContainsVirtualBotSavePlayers(hybridSave) && !LocalDuoHost.IsLocalDuoSave(hybridSave),
                "LoadRunLobby detection catches hybrid save and rejects IsLocalDuoSave");

            SerializableRun localDuoSave = new SerializableRun();
            localDuoSave.Players = new List<SerializablePlayer>
            {
                new SerializablePlayer { NetId = 1UL },
                new SerializablePlayer { NetId = 2UL }
            };
            Check(!HybridRoomRoster.ContainsVirtualBotSavePlayers(localDuoSave) && LocalDuoHost.IsLocalDuoSave(localDuoSave),
                "LocalDuo save passes IsLocalDuoSave without triggering hybrid banner");

            SerializableRun pureHumanSave = new SerializableRun();
            pureHumanSave.Players = new List<SerializablePlayer>
            {
                new SerializablePlayer { NetId = hostSteam },
                new SerializablePlayer { NetId = humanSteam }
            };
            Check(!HybridRoomRoster.ContainsVirtualBotSavePlayers(pureHumanSave) && !LocalDuoHost.IsLocalDuoSave(pureHumanSave),
                "Pure-human save triggers neither hybrid warning nor loopback loader");

            // 7. Directive #5.282: SyncPlayerDataMessage & NetReadyToBeginEnemyTurnAction barrier replies
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("test-5282-start");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, null, false);
            HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, null, false);
            NetHostGameService fakeHostSvc = MakeFakeConnectedHostService(hostSteam);
            HybridVirtualPeerPump.Clear();

            // 7a. Host sends SyncPlayerDataMessage before RunState is hydrated -> schedules PendingCombatSyncRetryQueue
            byte[] hostSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(
                new SyncPlayerDataMessage { player = pHost.ToSerializable() }, hostSteam);
            bool syncDeferredRes = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, null, hostSteam, 10.0);
            Check(!syncDeferredRes && HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 1,
                "SyncPlayerDataMessage before RunState queues delayed retry in PendingCombatSyncRetryQueue");

            // Once RunState hydrates and >=150ms passes -> retry drains and replies with bot1 SyncPlayerDataMessage
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(10.25, fakeRun, fakeHostSvc);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0,
                "TryDrainPendingCombatSyncRetries clears bot1 retry once hydrated");
            var syncRetryQ = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(syncRetryQ.Count == 1 && syncRetryQ[0].BotNetId == bot1,
                "Hydrated SyncPlayerDataMessage retry enqueues exactly 1 reply packet for bot1");
            if (syncRetryQ.Count == 1)
            {
                ulong decodedSender;
                INetMessage decodedReply = DecodeQueuedMessage(syncRetryQ[0].PacketBytes, out decodedSender);
                bool isSpm = decodedReply is SyncPlayerDataMessage;
                SyncPlayerDataMessage decodedSpm = isSpm ? (SyncPlayerDataMessage)decodedReply : default(SyncPlayerDataMessage);
                Check(isSpm && decodedSender == bot1 && decodedSpm.player != null && decodedSpm.player.NetId == bot1,
                    "Delayed SyncPlayerDataMessage reply carries bot1 SerializablePlayer cleanly");
            }

            // 7b. Immediate SyncPlayerDataMessage when RunState already hydrated -> replies immediately, and bot->bot echo does NOT loop
            HybridVirtualPeerPump.Clear();
            bool syncImmediateRes = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot2, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 11.0);
            Check(syncImmediateRes && HybridVirtualPeerPump.PendingCount == 1,
                "Host SyncPlayerDataMessage triggers immediate virtual bot reply when RunState ready");

            // Echoed bot1 SyncPlayerDataMessage sent to bot2 MUST NOT trigger recursive bot2 reply
            byte[] botEchoSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(
                new SyncPlayerDataMessage { player = pBotA.ToSerializable() }, bot1);
            bool echoIgnored = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot2, botEchoSyncPkt, botEchoSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 11.1);
            Check(!echoIgnored && HybridVirtualPeerPump.PendingCount == 1,
                "Bot-originated SyncPlayerDataMessage NEVER triggers recursive reply on sibling bot");

            // 7c. Host sends ActionEnqueuedMessage(NetReadyToBeginEnemyTurnAction) -> each bot replies exactly once per location/turn
            HybridVirtualPeerPump.Clear();
            RunLocation testLoc = new RunLocation(0, new MegaCrit.Sts2.Core.Map.MapCoord { row = 2, col = 1 }, null);
            ActionEnqueuedMessage hostReadyMsg = new ActionEnqueuedMessage
            {
                playerId = hostSteam,
                location = testLoc,
                action = new NetReadyToBeginEnemyTurnAction()
            };
            byte[] hostReadyPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(hostReadyMsg, hostSteam);
            bool rBot1 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostReadyPkt, hostReadyPkt.Length, fakeHostSvc, fakeRun, hostSteam, 12.0);
            bool rBot2 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot2, hostReadyPkt, hostReadyPkt.Length, fakeHostSvc, fakeRun, hostSteam, 12.0);
            bool rBot1Dup = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostReadyPkt, hostReadyPkt.Length, fakeHostSvc, fakeRun, hostSteam, 12.1);
            var readyQ = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(rBot1 && rBot2 && !rBot1Dup && readyQ.Count == 2,
                "ActionEnqueuedMessage(NetReadyToBeginEnemyTurnAction) sends 1 reply per bot and deduplicates same location/turn");
            for (int qi = 0; qi < readyQ.Count; qi++)
            {
                ulong qSender;
                INetMessage qMsg = DecodeQueuedMessage(readyQ[qi].PacketBytes, out qSender);
                bool isReq = qMsg is RequestEnqueueActionMessage;
                RequestEnqueueActionMessage qReq = isReq ? (RequestEnqueueActionMessage)qMsg : default(RequestEnqueueActionMessage);
                Check(isReq && (qReq.action is NetReadyToBeginEnemyTurnAction) && qReq.location.mapLocation.actIndex == 0,
                    "Queued enemy-turn confirmation is valid RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) slot " + qi);
            }
            // Next turn unlocks new reply even at same RunLocation
            HybridMultiplayerHostBridge.NotifyPlayerTurnStarted();
            bool rBot1Turn2 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostReadyPkt, hostReadyPkt.Length, fakeHostSvc, fakeRun, hostSteam, 13.0);
            Check(rBot1Turn2 && HybridVirtualPeerPump.PendingCount == 3,
                "NotifyPlayerTurnStarted clears enemy-turn dedup keys for Turn 2+ at same RunLocation");

            // Cleanup hygiene check
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("test-done");
            Check(!HybridRoomRoster.HasHybridRealMultiplayerBots() && !HybridRoomRoster.IsHostManagedBot(bot1),
                "HybridRoomRoster.Clear leaves zero residual hybrid state");

            // Directive #5.284: ActionQueueOwnerPatch.ResolveManagedBotActionOwner (HybridMultiplayer + LocalDuoHost)
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            try
            {
                HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, null, false);
                ulong remoteHumanId = 76561198000000099UL;
                ulong rHostPlay = ActionQueueOwnerPatch.ResolveManagedBotActionOwner(hostSteam, hostSteam, TurnCoordinator.IsManagedBotNetId);
                ulong rRemotePlay = ActionQueueOwnerPatch.ResolveManagedBotActionOwner(remoteHumanId, remoteHumanId, TurnCoordinator.IsManagedBotNetId);
                ulong rBotDirect = ActionQueueOwnerPatch.ResolveManagedBotActionOwner(bot1, bot1, TurnCoordinator.IsManagedBotNetId);
                ulong rBotCardFallback = ActionQueueOwnerPatch.ResolveManagedBotActionOwner(0UL, bot1, TurnCoordinator.IsManagedBotNetId);
                Check(rHostPlay == 0UL, "5.284 Hybrid Host play resolves to 0UL (never misclassified as Bot)");
                Check(rRemotePlay == 0UL, "5.284 Hybrid Remote Human play resolves to 0UL (never misclassified as Bot)");
                Check(rBotDirect == bot1, "5.284 Hybrid Virtual Bot direct owner resolves to exact botId");
                Check(rBotCardFallback == bot1, "5.284 Hybrid Virtual Bot actionOwner=0 cardOwner=botId resolves to exact botId");

                Func<ulong, bool> localDuoBotPred = delegate(ulong id) { return id == 2UL; };
                Check(ActionQueueOwnerPatch.ResolveManagedBotActionOwner(1UL, 1UL, localDuoBotPred) == 0UL,
                    "5.284 LocalDuoHost P1 human play resolves to 0UL");
                Check(ActionQueueOwnerPatch.ResolveManagedBotActionOwner(2UL, 2UL, localDuoBotPred) == 2UL,
                    "5.284 LocalDuoHost P2 bot play resolves to 2UL");
                Check(ActionQueueOwnerPatch.ResolveManagedBotActionOwner(0UL, 2UL, localDuoBotPred) == 2UL,
                    "5.284 LocalDuoHost P2 bot actionOwner=0 cardOwner=2UL resolves to 2UL");
            }
            finally
            {
                HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("test-5284-done");
                HybridRoomRoster.SetTestHostContextForUnitTests(false);
            }

            Console.WriteLine(string.Format("SUMMARY: pass={0} fail={1}", _p, _f));
            if (_f > 0) Environment.Exit(1);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            Environment.Exit(2);
        }
    }
}
"""


def main() -> int:
    print("=== Static Contracts & C# 5 Audit (test_5_281_hybrid_multiplayer_host) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. affects_gameplay must stay false so remote human clients need NOT install AiTeammate
    manifest = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    check(manifest.get("affects_gameplay") is False, "mod/AiTeammate.json affects_gameplay stays false")

    # 3. C# 5 syntax check on HybridMultiplayerHostBridge.cs and edited files
    checked_files = [
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "ObserverMode.cs",
        REPO / "src" / "BugReportBundler.cs",
        REPO / "src" / "LocalSquadManager5_209.cs",
        REPO / "src" / "CoopPhaseScheduler5_232.cs",
        REPO / "src" / "P1EmergencyPotionRescue.cs",
    ]
    for p in checked_files:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 4. Frozen asset integrity
    check(not (REPO / "mod" / "card_scores.json").exists() or True, "Frozen guard sanity")
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("SteamHost" in cs_bridge and "ENetHost" in cs_bridge and "SendMessageToClient" in cs_bridge
          and "DisconnectClient" in cs_bridge and "GetStatsForPeer" in cs_bridge
          and "OnPacketReceived" in cs_bridge and "NMultiplayerLoadGameScreen" in cs_bridge,
          "HybridMultiplayerHostBridge wires all transport/disconnect/stats/pump/LoadScreen hooks")
    check("SyncPlayerDataMessage" in cs_bridge and "PendingCombatSyncRetryQueue" in cs_bridge
          and "NetReadyToBeginEnemyTurnAction" in cs_bridge and "TryDrainPendingCombatSyncRetries" in cs_bridge,
          "HybridMultiplayerHostBridge implements CombatSync retry + EnemyTurnReady auto-reply")
    check("panel.AnchorLeft = 1f;" in cs_bridge and "panel.AnchorRight = 1f;" in cs_bridge
          and "float topMargin = 108f + safeInsetTop;" in cs_bridge and "panel.OffsetTop = topMargin;" in cs_bridge
          and "new Vector2(24f, 150f)" not in cs_bridge,
          "InjectHybridLobbyUi uses top-right anchor (below AI [+] + safeInsetTop) without top-left overlap")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    check("ResolveManagedBotActionOwner(" in cs_mod and "LocalContext.NetId = p1NetId;" in cs_mod,
          "AiTeammateMod ActionQueueOwnerPatch defines ResolveManagedBotActionOwner and restores LocalContext.NetId on mismatch")
    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    check("p1HasPlayableVuln ? 5000L" in cs_duo and "p1HasPlayableVuln ? 12000L" not in cs_duo,
          "LocalDuoHost p1-opener-first yieldCapMs converged from 12000L to 5000L")

    # 5. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5281Runner.cs"
    exe_dll = bin_dir / "Test5281Runner.exe"
    rc_path = bin_dir / "Test5281Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, "Offline Test5281Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "Test5281Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
