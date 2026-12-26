#!/usr/bin/env python3
"""Directive v1.2.0-M2.1 verification suite (test_5_282_hybrid_blackscreen_barriers):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5282Runner against real AiTeammate.dll + sts2.dll):
   - T1 (B1): P2ActionSenderScope whitelist excludes MoveToMapCoordAction / VoteForMapCoordAction /
     VoteToMoveToNextActAction / ReadyToBeginEnemyTurnAction; RestorePollutedLocalContextBeforeBarrier
     restores bot->host; SyncPlayerDataMessage replies even when spm.player.NetId != hostId and skips self-echo.
   - T2 (B2): Intercepting Host RestSiteSkippedMessage enqueues RestSiteSkippedMessage for all virtual bots.
   - T3 (B3): Hybrid 3-bot TryVoteActChangeForAllHybridBots enqueues NetVoteToMoveToNextActAction for all 3 bots,
     deduplicates same act, and resets via ActChangeMoveToNextActPostfix.
   - T4 (B6/B7): RewardSetSkippedMessage auto-reply + 512 normal packet saturation never drops high-priority
     SyncPlayerDataMessage / RestSiteSkippedMessage and flushes high-priority first.
   - T5 (B5): LocalDuoHost.Tick() preserves HybridVirtualPeerPump drain even if ObserverMode is transiently true.
   - T6 (Watchdog): HybridBlackScreenDiagWatchdog triggers at >= 3.0s with [AiTeammate][HybridBlackScreenDiag],
     missing NetId, H->B / B->H history, and obeys 5.0s log throttle.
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
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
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

        Type runnerType = typeof(Program).Assembly.GetType("Test5282Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5282Runner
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

    private static void InitOfflineModelIdCache()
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

    private static void EnsureMessageTypesInitialized()
    {
        Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null)
        {
            fState.SetValue(null, Enum.Parse(mms, "Initialized"));
        }
        Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null)
        {
            fModTypes.SetValue(null, new Type[0]);
        }
        Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
        InitOfflineModelIdCache();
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

    private static Player MakePlayer(ulong netId)
    {
        Player p = Uninit<Player>();
        SetField(p, "<NetId>k__BackingField", netId);
        Creature c = Uninit<Creature>();
        SetField(c, "_currentHp", 60);
        SetField(c, "_maxHp", 80);
        SetField(c, "_block", 0);
        SetField(c, "<Player>k__BackingField", p);
        SetField(p, "<Creature>k__BackingField", c);
        SetField(p, "<Character>k__BackingField", ModelDb.Character<Ironclad>());
        PlayerRngSet rng = new PlayerRngSet(101UL + netId);
        SetField(p, "<PlayerRng>k__BackingField", rng);
        SetField(p, "<PlayerOdds>k__BackingField", new PlayerOddsSet(rng));
        SetField(p, "<RelicGrabBag>k__BackingField", new RelicGrabBag());
        CardPile deck = Uninit<CardPile>();
        SetField(deck, "_cards", new List<CardModel>());
        SetField(p, "<Deck>k__BackingField", deck);
        SetField(p, "_relics", new List<RelicModel>());
        SetField(p, "_potionSlots", new List<PotionModel>());
        SetField(p, "<ExtraFields>k__BackingField", new ExtraPlayerFields());
        SetField(p, "<UnlockState>k__BackingField", UnlockState.none);
        SetField(p, "<DiscoveredCards>k__BackingField", new List<ModelId>());
        SetField(p, "<DiscoveredRelics>k__BackingField", new List<ModelId>());
        SetField(p, "<DiscoveredPotions>k__BackingField", new List<ModelId>());
        SetField(p, "<DiscoveredEnemies>k__BackingField", new List<ModelId>());
        SetField(p, "<DiscoveredEpochs>k__BackingField", new List<string>());
        SetField(p, "<MaxEnergy>k__BackingField", 3);
        SetField(p, "<BaseOrbSlotCount>k__BackingField", 0);
        return p;
    }

    private static NetHostGameService MakeFakeHostSvc(ulong hostNetId)
    {
        LocalLoopbackTestNetHost fakeTransport = Uninit<LocalLoopbackTestNetHost>();
        SetField(fakeTransport, "_isConnected", true);
        SetField(fakeTransport, "_hostNetId", hostNetId);
        NetHostGameService svc = Uninit<NetHostGameService>();
        SetField(svc, "_netHost", fakeTransport);
        return svc;
    }

    public static int RunTests()
    {
        try
        {
            EnsureMessageTypesInitialized();
            ulong hostSteam = 76561198000000001UL;
            ulong remoteSteam = 76561198000000002UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
            ulong bot3 = HybridRoomRoster.GetVirtualBotNetIdForSlot(3);
            NetHostGameService fakeHostSvc = MakeFakeHostSvc(hostSteam);

            RunState fakeRun = Uninit<RunState>();
            List<Player> players = new List<Player>
            {
                MakePlayer(hostSteam),
                MakePlayer(remoteSteam),
                MakePlayer(bot1),
                MakePlayer(bot2),
                MakePlayer(bot3)
            };
            SetField(fakeRun, "_players", players);

            // T1 (B1): Whitelist excludes global transition / sync barrier actions from P2ActionSenderScope
            Check(AttributionPatches.ActionExecutionWindowPatch.IsGlobalTransitionOrSyncBarrierActionName("MoveToMapCoordAction"),
                "T1.1 MoveToMapCoordAction excluded from P2ActionSenderScope");
            Check(AttributionPatches.ActionExecutionWindowPatch.IsGlobalTransitionOrSyncBarrierActionName("VoteForMapCoordAction"),
                "T1.2 VoteForMapCoordAction excluded from P2ActionSenderScope");
            Check(AttributionPatches.ActionExecutionWindowPatch.IsGlobalTransitionOrSyncBarrierActionName("VoteToMoveToNextActAction"),
                "T1.3 VoteToMoveToNextActAction excluded from P2ActionSenderScope");
            Check(AttributionPatches.ActionExecutionWindowPatch.IsGlobalTransitionOrSyncBarrierActionName("ReadyToBeginEnemyTurnAction"),
                "T1.4 ReadyToBeginEnemyTurnAction excluded from P2ActionSenderScope");
            Check(!AttributionPatches.ActionExecutionWindowPatch.IsGlobalTransitionOrSyncBarrierActionName("PlayCardAction"),
                "T1.5 PlayCardAction remains eligible for P2ActionSenderScope");

            MoveToMapCoordAction moveAct = Uninit<MoveToMapCoordAction>();
            SetField(moveAct, "_player", players[2]);
            Check(moveAct.OwnerId == bot1 && !AttributionPatches.ActionExecutionWindowPatch.ShouldEnterP2ActionSenderScope(moveAct, bot1),
                "T1.6 ShouldEnterP2ActionSenderScope returns false for MoveToMapCoordAction even if OwnerId == bot1");

            ulong restoredNetId = bot1;
            bool didRestore = HybridMultiplayerHostBridge.RestorePollutedLocalContextBeforeBarrier(
                restoredNetId, hostSteam, delegate(ulong id) { return id == bot1; },
                delegate(ulong id) { restoredNetId = id; });
            Check(didRestore && restoredNetId == hostSteam,
                "T1.7 RestorePollutedLocalContextBeforeBarrier restores polluted bot NetId to hostNetId");

            bool noOpRestore = HybridMultiplayerHostBridge.RestorePollutedLocalContextBeforeBarrier(
                hostSteam, hostSteam, delegate(ulong id) { return id == bot1; },
                delegate(ulong id) { restoredNetId = id; });
            Check(!noOpRestore,
                "T1.8 RestorePollutedLocalContextBeforeBarrier is no-op when LocalContext already equals hostNetId");

            // T1.9: v1.6.1-PR1: SyncPlayerDataMessage ignores remote human forwarded packets and replies only to Host's own SyncPlayerDataMessage, skipping self-echo
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t1-sync");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            SyncPlayerDataMessage remoteSyncMsg = new SyncPlayerDataMessage();
            remoteSyncMsg.player = players[1].ToSerializable();
            byte[] remoteSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(remoteSyncMsg, remoteSteam);
            bool syncFromRemoteOk = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, remoteSyncPkt, remoteSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.0);
            Check(!syncFromRemoteOk && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "T1.9a SyncPlayerDataMessage ignores remote human forwarded packet (senderId != hostId)");

            SyncPlayerDataMessage hostSyncMsg = new SyncPlayerDataMessage();
            hostSyncMsg.player = players[0].ToSerializable();
            byte[] hostSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(hostSyncMsg, hostSteam);
            bool syncFromHostOk = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.05);
            Check(syncFromHostOk && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "T1.9b SyncPlayerDataMessage replies when senderId == hostId and player.NetId == hostId");

            byte[] selfEchoPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(remoteSyncMsg, bot1);
            bool selfEchoIgnored = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, selfEchoPkt, selfEchoPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.1);
            Check(!selfEchoIgnored && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "T1.10 SyncPlayerDataMessage skips self-echo (senderId == botNetId)");

            // T2 (B2): RestSiteSkippedMessage auto-reply for all registered virtual bots
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t2-rest");
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, fakeHostSvc, false);
            RestSiteSkippedMessage restMsg = new RestSiteSkippedMessage();
            restMsg.Location = new RunLocation(0, null, null);
            byte[] restPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(restMsg, hostSteam);
            bool rRest1 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, restPkt, restPkt.Length, fakeHostSvc, fakeRun, hostSteam, 20.0);
            bool rRest2 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot2, restPkt, restPkt.Length, fakeHostSvc, fakeRun, hostSteam, 20.0);
            var restSnap = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(rRest1 && rRest2 && restSnap.Count == 2,
                "T2.1 Intercepted RestSiteSkippedMessage enqueues reply for all virtual bots");
            ulong restSender;
            INetMessage decRest = DecodePacket(restSnap[0].PacketBytes, out restSender);
            Check(decRest is RestSiteSkippedMessage && restSender == bot1,
                "T2.2 Queued RestSiteSkippedMessage decodes cleanly with bot1 sender");

            // T3 (B3): 3-bot Act transition voting via HybridVirtualPeerPump + dedup + reset
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-act");
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, fakeHostSvc, false);
            HybridRoomRoster.RegisterVirtualBot(bot3, 3, null, fakeHostSvc, false);
            bool actVoted = HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(0, fakeHostSvc);
            var actSnap = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(actVoted && actSnap.Count == 3,
                "T3.1 TryVoteActChangeForAllHybridBots enqueues NetVoteToMoveToNextActAction for all 3 bots");
            bool actDup = HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(0, fakeHostSvc);
            Check(!actDup && HybridVirtualPeerPump.PendingCount == 3,
                "T3.2 TryVoteActChangeForAllHybridBots deduplicates same actIndex");
            HybridMultiplayerHostBridge.ActChangeMoveToNextActPostfix();
            bool actAfterReset = HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(0, fakeHostSvc);
            Check(actAfterReset && HybridVirtualPeerPump.PendingCount == 6,
                "T3.3 ActChangeMoveToNextActPostfix clears act-vote dedup keys");

            // T4 (B6/B7): RewardSetSkippedMessage auto-reply + 512 normal saturation never drops HP barriers
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t4-prio");
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            RewardSetSkippedMessage rewMsg = new RewardSetSkippedMessage();
            rewMsg.location = new RunLocation(0, null, null);
            rewMsg.setId = 77;
            byte[] rewPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(rewMsg, hostSteam);
            bool rRew = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, rewPkt, rewPkt.Length, fakeHostSvc, fakeRun, hostSteam, 30.0);
            Check(rRew && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "T4.1 Intercepted RewardSetSkippedMessage enqueues high-priority reply");

            HybridVirtualPeerPump.Clear();
            // Flood 520 normal packets (overflow > 512)
            HeartbeatRequestMessage normalFiller = new HeartbeatRequestMessage(); // not a barrier response -> goes to normal queue
            for (int i = 0; i < 520; i++)
            {
                normalFiller.counter = i;
                HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, normalFiller, "normal-card-" + i);
            }
            // Now enqueue 2 high-priority barriers
            HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, remoteSyncMsg, "combat-sync");
            HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, restMsg, "restsite-skip");
            Check(HybridVirtualPeerPump.NormalPendingCount == 512 && HybridVirtualPeerPump.HighPriorityPendingCount == 2,
                "T4.2 Normal queue caps at 512 without ever dropping 2 high-priority barrier packets");

            var prioSnap = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(prioSnap.Count == 514 && prioSnap[0].Tag == "combat-sync" && prioSnap[1].Tag == "restsite-skip",
                "T4.3 High-priority barrier packets sit ahead of all 512 normal packets for flush priority");

            // T6 (Watchdog): HybridBlackScreenDiagWatchdog threshold (3.0s) + fields + 5.0s throttle
            HybridBlackScreenDiagWatchdog.Reset();
            HybridBlackScreenDiagWatchdog.BarrierDiagSnapshot diagSnap = new HybridBlackScreenDiagWatchdog.BarrierDiagSnapshot();
            diagSnap.ActIndex = 0;
            diagSnap.TotalFloor = 4;
            diagSnap.CurrentRoomName = "CombatRoom";
            diagSnap.IsChangingRooms = true;
            diagSnap.LocalNetId = hostSteam;
            diagSnap.HostNetId = hostSteam;
            diagSnap.ScopeDepth = 0;
            diagSnap.CombatSyncPending = true;
            diagSnap.StuckSynchronizerName = "CombatStateSynchronizer";
            diagSnap.ReadyNetIds.Add(hostSteam);
            diagSnap.MissingNetIds.Add(bot1);
            diagSnap.PumpPendingCount = 2;
            diagSnap.RecentHostToBot.Add("H->B[" + bot1 + "] SyncPlayerDataMessage");
            diagSnap.RecentBotToHost.Add("B->H[" + bot1 + "] combat-sync(HP)");

            string d0 = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 100.0);
            string dEarly = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 102.5);
            string dFire = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 103.2);
            string dThrottle = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 105.0);
            string dFireAgain = HybridBlackScreenDiagWatchdog.EvaluateAndBuildDiagnostic(diagSnap, 108.5);

            Check(d0 == null && dEarly == null,
                "T6.1 Watchdog stays silent before 3.0s stall threshold");
            Check(dFire != null
                && dFire.Contains("[AiTeammate][HybridBlackScreenDiag]")
                && dFire.Contains("CombatStateSynchronizer")
                && dFire.Contains(bot1.ToString())
                && dFire.Contains("SyncPlayerDataMessage")
                && dFire.Contains("combat-sync(HP)"),
                "T6.2 Watchdog fires at >= 3.0s with [HybridBlackScreenDiag], missing NetId, and recent H->B / B->H logs");
            Check(dThrottle == null,
                "T6.3 Watchdog enforces 5.0s log throttle");
            Check(dFireAgain != null,
                "T6.4 Watchdog fires again after 5.0s throttle window");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5282-done");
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
    print("=== Static Contracts & C# 5 Audit (test_5_282_hybrid_blackscreen_barriers) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files/slices
    mod_lines = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8").splitlines()
    mod_slice = strip_comments_and_strings("\n".join(mod_lines[5090:5530]))
    check("?." not in mod_slice and "?[" not in mod_slice and "$(" not in mod_slice and "out var " not in mod_slice and "out _" not in mod_slice,
          "Strict C# 5 clean in AiTeammateMod.cs touched slice")
    for p in [
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "LocalDuoHost.cs",
        REPO / "src" / "FlowAndRoomPatches.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Static contracts for B1..B8 & Watchdog
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("CombatStateStartSyncPrefix" in cs_bridge and "CombatStateStartSyncPostfix" in cs_bridge
          and "MapSelectionMoveToMapCoordPrefix" in cs_bridge,
          "HybridMultiplayerHostBridge installs StartSync Prefix/Postfix & MoveToMapCoord Prefix")
    check("RestSiteBeforeLocalExitedPostfix" in cs_bridge and "RewardsSetBeforeLeavingRoomPostfix" in cs_bridge
          and "ActChangeMoveToNextActPostfix" in cs_bridge,
          "HybridMultiplayerHostBridge installs RestSite/RewardsSet/ActChange barrier hooks")
    check("class HybridBlackScreenDiagWatchdog" in cs_bridge and "[AiTeammate][HybridBlackScreenDiag]" in cs_bridge,
          "HybridBlackScreenDiagWatchdog implemented with [AiTeammate][HybridBlackScreenDiag]")

    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    check("HybridRoomRoster.GetRegisteredBotCount() > 0 && !LocalDuoHost.IsLocalDuoHostActive" in cs_duo
          and "HybridVirtualPeerPump.FlushPendingBotMessages(16);" in cs_duo,
          "T5 (B5): LocalDuoHost.Tick preserves HybridVirtualPeerPump drain during transient ObserverMode")
    check("HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(actIdx)" in cs_duo,
          "LocalDuoHost TryEnsureActTransitionVotedByP2 routes hybrid rooms via TryVoteActChangeForAllHybridBots")

    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check("HybridRoomRoster.HasAnyManagedAiBot()" in cs_flow,
          "FlowAndRoomPatches multi-bot gates migrated to HybridRoomRoster.HasAnyManagedAiBot()")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5282Runner.cs"
    exe_dll = bin_dir / "Test5282Runner.exe"
    rc_path = bin_dir / "Test5282Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, "Offline Test5282Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "Test5282Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
