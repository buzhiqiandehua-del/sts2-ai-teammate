#!/usr/bin/env python3
"""Directive v1.6.1-PR1-SyncPlayerData offline verification suite:
1. Double-send suppression (Host vs remote human forwarded SyncPlayerDataMessage).
2. Packet intercept + CombatStateStartSyncPostfix idempotency (both "combat-sync" and "combat-sync-retry",
   plus post-flush round dedup via _lastRepliedCombatSyncRound).
3. Multi-round on same TotalFloor never falsely suppressed (blackscreen regression guard).
4. Late retry cancellation (Hybrid TryDrainPendingCombatSyncRetries + LocalDuo DrainPendingCombatSyncRetries
   + PendingCombatSyncRetryQueue.EnqueueOrKeep roomGen/syncRoundId replacement).
5. CombatStateStartSyncPrefix defensive cleanup of stale virtual bot _syncData entries when
   _syncCompletionSource == null, without touching human NetIds.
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
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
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

        Type runnerType = typeof(Program).Assembly.GetType("TestV161SyncPlayerDataRunner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class TestV161SyncPlayerDataRunner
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

    private static object GetField(object obj, string name)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(obj);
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
        if (!catMap.ContainsKey("CHARACTER")) { catMap["CHARACTER"] = 0; catList.Add("CHARACTER"); }
        var entMap = (Dictionary<string, int>)t.GetField("_entryNameToNetIdMap", bf).GetValue(null);
        var entList = (List<string>)t.GetField("_netIdToEntryNameMap", bf).GetValue(null);
        if (!entMap.ContainsKey("IRONCLAD")) { entMap["IRONCLAD"] = 0; entList.Add("IRONCLAD"); }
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

    private static CombatStateSynchronizer MakeFakeCss(TaskCompletionSource tcs, Dictionary<ulong, SerializablePlayer> syncData)
    {
        CombatStateSynchronizer css = Uninit<CombatStateSynchronizer>();
        SetField(css, "_syncCompletionSource", tcs);
        SetField(css, "_syncData", syncData ?? new Dictionary<ulong, SerializablePlayer>());
        return css;
    }

    private static LocalLoopbackTestNetHost MakeFakeLocalDuoHost(ulong hostId, ulong botId)
    {
        LocalLoopbackTestNetHost host = Uninit<LocalLoopbackTestNetHost>();
        SetField(host, "_isConnected", true);
        SetField(host, "_hostNetId", hostId);
        SetField(host, "_botNetIds", new List<ulong> { botId });
        SetField(host, "_queueLock", new object());
        FieldInfo outboundField = typeof(LocalLoopbackTestNetHost).GetField("_outboundBotToHost", BindingFlags.Instance | BindingFlags.NonPublic);
        object outboundQueue = Activator.CreateInstance(outboundField.FieldType);
        outboundField.SetValue(host, outboundQueue);
        SetField(host, "_pendingCombatSyncRetries", new PendingCombatSyncRetryQueue());
        return host;
    }

    private static int GetLocalDuoOutboundCount(LocalLoopbackTestNetHost host)
    {
        object q = GetField(host, "_outboundBotToHost");
        PropertyInfo pCount = q.GetType().GetProperty("Count");
        return (int)pCount.GetValue(q, null);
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
            NetHostGameService fakeHostSvc = MakeFakeHostSvc(hostSteam);

            RunState fakeRun = Uninit<RunState>();
            Player pHost = MakePlayer(hostSteam);
            Player pRemote = MakePlayer(remoteSteam);
            Player pBot1 = MakePlayer(bot1);
            Player pBot2 = MakePlayer(bot2);
            SetField(fakeRun, "_players", new List<Player> { pHost, pRemote, pBot1, pBot2 });

            SyncPlayerDataMessage hostSyncMsg = new SyncPlayerDataMessage();
            hostSyncMsg.player = pHost.ToSerializable();
            byte[] hostSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(hostSyncMsg, hostSteam);

            SyncPlayerDataMessage remoteSyncMsg = new SyncPlayerDataMessage();
            remoteSyncMsg.player = pRemote.ToSerializable();
            byte[] remoteSyncPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(remoteSyncMsg, remoteSteam);
            byte[] spoofedHostSenderRemotePayloadPkt = HybridVirtualPeerPump.SerializeBotMessagePacket(remoteSyncMsg, hostSteam);

            // =========================================================================
            // S1: Double-send suppression (Host vs remote human forwarded packet)
            // =========================================================================
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s1-double-send");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            CombatStateSynchronizer cssS1 = MakeFakeCss(null, new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS1);

            bool r1Host = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.0);
            bool r1Remote = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, remoteSyncPkt, remoteSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.01);
            bool r1Spoof = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, spoofedHostSenderRemotePayloadPkt, spoofedHostSenderRemotePayloadPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.02);
            bool r1HostDup = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 10.03);

            Check(r1Host && !r1Remote && !r1Spoof && !r1HostDup && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "S1.1 Host SyncPlayerDataMessage replies strictly once; remote human & mismatched payload & duplicate Host packet all suppressed");

            // Reverse order: remote arrives before Host
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS1);
            HybridVirtualPeerPump.Clear();
            bool r1bRemote = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, remoteSyncPkt, remoteSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 11.0);
            bool r1bHost = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 11.01);
            Check(!r1bRemote && r1bHost && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "S1.2 Remote human packet arriving first does not trigger reply; subsequent Host packet triggers strictly 1 reply");

            // =========================================================================
            // S2: Packet intercept + CombatStateStartSyncPostfix idempotency
            // =========================================================================
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s2-idempotent");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            CombatStateSynchronizer cssS2 = MakeFakeCss(null, new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS2);
            bool s2Intercept = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 20.0);
            SetField(cssS2, "_syncCompletionSource", new TaskCompletionSource());
            HybridMultiplayerHostBridge.CombatStateStartSyncPostfix(cssS2);
            Check(s2Intercept && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "S2.1 StartSyncPrefix -> intercept (combat-sync) -> StartSyncPostfix does not enqueue a second packet");

            // Even if the pump was flushed between intercept and Postfix, _lastRepliedCombatSyncRound blocks duplicate reply
            HybridVirtualPeerPump.Clear();
            bool s2PostFlushRetry = HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 20.05, fakeRun);
            HybridMultiplayerHostBridge.CombatStateStartSyncPostfix(cssS2);
            Check(!s2PostFlushRetry && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "S2.2 Same round after pump flush is still blocked by _lastRepliedCombatSyncRound");

            // Tag "combat-sync-retry" is recognized as high-priority and blocks both intercept & Postfix
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS2);
            HybridVirtualPeerPump.Clear();
            Check(HybridVirtualPeerPump.IsHighPriorityBarrierMessage(null, "combat-sync-retry"),
                "S2.3 IsHighPriorityBarrierMessage includes combat-sync-retry tag");
            bool enqRetryTag = HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, hostSyncMsg, "combat-sync-retry");
            bool s2InterceptWithRetryQueued = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 21.0);
            HybridMultiplayerHostBridge.CombatStateStartSyncPostfix(cssS2);
            Check(enqRetryTag && !s2InterceptWithRetryQueued && HybridVirtualPeerPump.HighPriorityPendingCount == 1,
                "S2.4 Queued combat-sync-retry blocks duplicate enqueue in both packet intercept and StartSyncPostfix");

            // =========================================================================
            // S3: Multi-round on same TotalFloor never falsely suppressed
            // =========================================================================
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s3-same-floor");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            CombatStateSynchronizer cssS3 = MakeFakeCss(null, new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS3);
            bool s3Round1 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 30.0);
            HybridVirtualPeerPump.Clear(); // simulate round 1 flushed & completed

            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssS3);
            bool s3Round2 = HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacketWithContext(
                bot1, hostSyncPkt, hostSyncPkt.Length, fakeHostSvc, fakeRun, hostSteam, 31.0);
            Check(s3Round1 && s3Round2 && HybridVirtualPeerPump.HighPriorityPendingCount == 1
                && HybridMultiplayerHostBridge.CurrentCombatSyncRoundId == 2L,
                "S3.1 Two StartSyncPrefix rounds on identical TotalFloor each reply strictly once (no blackscreen regression)");

            // =========================================================================
            // S4: Late retry cancellation (Hybrid + LocalDuo)
            // =========================================================================
            ReloadGenerationWatchdog5_262.ResetForTests();
            object fakeRoomA = new object();
            object fakeRoomB = new object();
            bool rc1, rmc1, cc1;
            ReloadGenerationWatchdog5_262.ObserveState(fakeRun, fakeRoomA, null, -1, out rc1, out rmc1, out cc1, false);

            // S4.1 Hybrid: RoomGen bump discards stale retry
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s4-hybrid-roomgen");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            CombatStateSynchronizer cssActive = MakeFakeCss(new TaskCompletionSource(), new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssActive);
            // Queue delayed retry (runState == null)
            bool s4q1 = HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 40.0, null);
            Check(!s4q1 && HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 1,
                "S4.1a Hybrid queues delayed retry when RunState is null");
            // Bump RoomGen
            ReloadGenerationWatchdog5_262.ObserveState(fakeRun, fakeRoomB, null, -1, out rc1, out rmc1, out cc1, false);
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(40.25, fakeRun, fakeHostSvc, cssActive);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0 && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "S4.1b Hybrid drops stale retry when RoomGen changed (0 packets sent)");

            // S4.2 Hybrid: syncRoundId bump discards stale retry
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s4-hybrid-round");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssActive); // round 1
            HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 41.0, null);
            // Simulate round increment without clearing queue (direct field bump) to test CapturedSyncRoundId guard
            FieldInfo fRound = typeof(HybridMultiplayerHostBridge).GetField("_combatSyncRoundId", BindingFlags.Static | BindingFlags.NonPublic);
            fRound.SetValue(null, 2L);
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(41.25, fakeRun, fakeHostSvc, cssActive);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0 && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "S4.2 Hybrid drops stale retry when _combatSyncRoundId changed (0 packets sent)");

            // S4.3 Hybrid: _syncCompletionSource == null discards late retry
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s4-hybrid-tcs-null");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssActive);
            HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 42.0, null);
            CombatStateSynchronizer cssNullTcs = MakeFakeCss(null, new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(42.25, fakeRun, fakeHostSvc, cssNullTcs);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0 && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "S4.3 Hybrid drops late retry when _syncCompletionSource == null (0 packets sent)");

            // S4.4 Hybrid: _syncCompletionSource.Task.IsCompleted == true discards late retry
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s4-hybrid-tcs-done");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssActive);
            HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 43.0, null);
            TaskCompletionSource doneTcs = new TaskCompletionSource();
            doneTcs.SetResult();
            CombatStateSynchronizer cssDoneTcs = MakeFakeCss(doneTcs, new Dictionary<ulong, SerializablePlayer>());
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(43.25, fakeRun, fakeHostSvc, cssDoneTcs);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0 && HybridVirtualPeerPump.HighPriorityPendingCount == 0,
                "S4.4 Hybrid drops late retry when _syncCompletionSource.Task.IsCompleted == true (0 packets sent)");

            // S4.5 Hybrid: Valid active sync drains retry once & marks round replied
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s4-hybrid-valid");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssActive);
            HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 44.0, null);
            HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(44.25, fakeRun, fakeHostSvc, cssActive);
            bool dupAfterRetryDrain = HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(fakeHostSvc, bot1, 44.30, fakeRun);
            Check(HybridMultiplayerHostBridge.PendingCombatSyncRetryCount == 0
                && HybridVirtualPeerPump.HighPriorityPendingCount == 1
                && !dupAfterRetryDrain,
                "S4.5 Hybrid drains valid retry once and records _lastRepliedCombatSyncRound");

            // S4.6 LocalDuo: PendingCombatSyncRetryQueue.EnqueueOrKeep preserves on same roomGen/roundId, replaces on change
            PendingCombatSyncRetryQueue lq = new PendingCombatSyncRetryQueue();
            lq.EnqueueOrKeep(2UL, 1, 1, 10.0, 5L);
            lq.EnqueueOrKeep(2UL, 1, 1, 10.05, 5L);
            PendingCombatSyncRetryItem snapSame;
            lq.TryGetItemSnapshot(2UL, out snapSame);
            Check(snapSame != null && Math.Abs(snapSame.EnqueuedAtSec - 10.0) < 1e-6 && snapSame.CapturedRoomGen == 1 && snapSame.CapturedSyncRoundId == 5L,
                "S4.6a EnqueueOrKeep keeps original entry when runGen/roomGen/syncRoundId match");
            lq.EnqueueOrKeep(2UL, 1, 2, 10.50, 5L);
            PendingCombatSyncRetryItem snapRoomChanged;
            lq.TryGetItemSnapshot(2UL, out snapRoomChanged);
            Check(snapRoomChanged != null && Math.Abs(snapRoomChanged.EnqueuedAtSec - 10.50) < 1e-6 && snapRoomChanged.CapturedRoomGen == 2,
                "S4.6b EnqueueOrKeep replaces entry when roomGen changes (no silent stale overwrite)");
            lq.EnqueueOrKeep(2UL, 1, 2, 11.00, 6L);
            PendingCombatSyncRetryItem snapRoundChanged;
            lq.TryGetItemSnapshot(2UL, out snapRoundChanged);
            Check(snapRoundChanged != null && Math.Abs(snapRoundChanged.EnqueuedAtSec - 11.00) < 1e-6 && snapRoundChanged.CapturedSyncRoundId == 6L,
                "S4.6c EnqueueOrKeep replaces entry when syncRoundId changes");

            // S4.7 LocalDuo: DrainPendingCombatSyncRetries drops stale RoomGen, null TCS, completed TCS, already-synced bot
            RunState localRun = Uninit<RunState>();
            Player lp1 = MakePlayer(1UL);
            Player lp2 = MakePlayer(2UL);
            SetField(localRun, "_players", new List<Player> { lp1, lp2 });

            LocalLoopbackTestNetHost localHost = MakeFakeLocalDuoHost(1UL, 2UL);
            PendingCombatSyncRetryQueue localQ = (PendingCombatSyncRetryQueue)GetField(localHost, "_pendingCombatSyncRetries");

            // RoomGen mismatch -> 0 packets
            localQ.EnqueueOrKeep(2UL, ReloadGenerationWatchdog5_262.RunGen, ReloadGenerationWatchdog5_262.RoomGen - 1, 50.0);
            localHost.DrainPendingCombatSyncRetries(50.25, localRun, cssActive);
            Check(localQ.Count == 0 && GetLocalDuoOutboundCount(localHost) == 0,
                "S4.7a LocalDuo DrainPendingCombatSyncRetries drops stale RoomGen retry (0 packets sent)");

            // TCS == null -> 0 packets
            localQ.EnqueueOrKeep(2UL, ReloadGenerationWatchdog5_262.RunGen, ReloadGenerationWatchdog5_262.RoomGen, 51.0);
            localHost.DrainPendingCombatSyncRetries(51.25, localRun, cssNullTcs);
            Check(localQ.Count == 0 && GetLocalDuoOutboundCount(localHost) == 0,
                "S4.7b LocalDuo DrainPendingCombatSyncRetries drops retry when _syncCompletionSource == null");

            // TCS.IsCompleted -> 0 packets
            localQ.EnqueueOrKeep(2UL, ReloadGenerationWatchdog5_262.RunGen, ReloadGenerationWatchdog5_262.RoomGen, 52.0);
            localHost.DrainPendingCombatSyncRetries(52.25, localRun, cssDoneTcs);
            Check(localQ.Count == 0 && GetLocalDuoOutboundCount(localHost) == 0,
                "S4.7c LocalDuo DrainPendingCombatSyncRetries drops retry when _syncCompletionSource.Task.IsCompleted == true");

            // Already in _syncData -> 0 packets
            var syncedDict = new Dictionary<ulong, SerializablePlayer>();
            syncedDict[2UL] = lp2.ToSerializable();
            CombatStateSynchronizer cssAlreadySynced = MakeFakeCss(new TaskCompletionSource(), syncedDict);
            localQ.EnqueueOrKeep(2UL, ReloadGenerationWatchdog5_262.RunGen, ReloadGenerationWatchdog5_262.RoomGen, 53.0);
            localHost.DrainPendingCombatSyncRetries(53.25, localRun, cssAlreadySynced);
            Check(localQ.Count == 0 && GetLocalDuoOutboundCount(localHost) == 0,
                "S4.7d LocalDuo DrainPendingCombatSyncRetries drops retry when _syncData already contains bot");

            // Valid active sync -> 1 packet emitted
            localQ.EnqueueOrKeep(2UL, ReloadGenerationWatchdog5_262.RunGen, ReloadGenerationWatchdog5_262.RoomGen, 54.0);
            localHost.DrainPendingCombatSyncRetries(54.25, localRun, cssActive);
            Check(localQ.Count == 0 && GetLocalDuoOutboundCount(localHost) == 1,
                "S4.7e LocalDuo DrainPendingCombatSyncRetries sends 1 packet when RoomGen & active sync match");

            // =========================================================================
            // S5: CombatStateStartSyncPrefix defensive cleanup of stale _syncData
            // =========================================================================
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("s5-defensive-clean");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);
            HybridRoomRoster.RegisterVirtualBot(bot2, 2, null, fakeHostSvc, false);

            var staleDict = new Dictionary<ulong, SerializablePlayer>();
            staleDict[hostSteam] = pHost.ToSerializable();
            staleDict[remoteSteam] = pRemote.ToSerializable();
            staleDict[bot1] = pBot1.ToSerializable();
            staleDict[bot2] = pBot2.ToSerializable();
            CombatStateSynchronizer cssStale = MakeFakeCss(null, staleDict);

            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssStale);
            Check(!staleDict.ContainsKey(bot1) && !staleDict.ContainsKey(bot2)
                && staleDict.ContainsKey(hostSteam) && staleDict.ContainsKey(remoteSteam),
                "S5.1 StartSyncPrefix removes stale virtual bot keys when _syncCompletionSource == null and preserves all human keys");

            // When _syncCompletionSource != null, do NOT strip _syncData
            var activeDict = new Dictionary<ulong, SerializablePlayer>();
            activeDict[hostSteam] = pHost.ToSerializable();
            activeDict[bot1] = pBot1.ToSerializable();
            CombatStateSynchronizer cssInProgress = MakeFakeCss(new TaskCompletionSource(), activeDict);
            HybridMultiplayerHostBridge.CombatStateStartSyncPrefix(cssInProgress);
            Check(activeDict.ContainsKey(bot1) && activeDict.ContainsKey(hostSteam),
                "S5.2 StartSyncPrefix leaves _syncData untouched when _syncCompletionSource != null");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("v161-done");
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
    print("=== Directive v1.6.1-PR1-SyncPlayerData Verification ===")

    # 1. 3-way DLL SHA-256 verification
    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "All 3 AiTeammate.dll locations exist (repo/mod, game/mods, scratch/bin)")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch, f"3-way DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 audit on modified files
    for p in [
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "LocalDuoHost.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "??=" not in txt
              and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "TestV161SyncPlayerDataRunner.cs"
    exe_dll = bin_dir / "TestV161SyncPlayerDataRunner.exe"
    rc_path = bin_dir / "TestV161SyncPlayerDataRunner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.Linq.dll",
        "System.Threading.Tasks.dll", "System.Threading.dll",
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
    check(comp.returncode == 0, "TestV161SyncPlayerDataRunner compiles cleanly under csc.exe (C# 5)")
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
    check(run.returncode == 0, "TestV161SyncPlayerDataRunner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
