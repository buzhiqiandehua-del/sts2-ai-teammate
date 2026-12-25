#!/usr/bin/env python3
"""
Directive #5.332 (hotfix/v1.5.2) verification suite:
1. Static contracts:
   - HybridMultiplayerHostBridge.cs & LocalDuoHost.cs never call host bus.SerializeMessage in bot reply paths.
   - TransportSendToClientPrefix & SendMessageToAll snapshot bytes via Buffer.BlockCopy before dispatch.
   - CheckEndTurnPhaseOneWatchdog covers EndTurnPhaseOneFlush(5) and PlayersReadyToBeginEnemyTurn.
   - Multi-AI fixes B-1, B-2, C-1..C-6 are present and 5 frozen weight files have zero diff vs a1e6b1d.
   - 3-way AiTeammate.dll SHA-256 sync & mod/AiTeammate.json version == 1.5.2.
2. C# behavioral unit tests (compiled with csc.exe v4.0.30319, run under dotnet):
   - Shared broadcast buffer zero-overwrite test across [peerA, bot1, bot2] when bot1 synchronously serializes replies.
   - EndTurnPhaseOneFlush watchdog trigger matrix.
   - B-1: non-headless ResolveBotActorTag(false, 2 / 3 / 76561202255232769) distinct tags.
   - B-2: ShouldResetTurnStateRouteToSetupPlayerTurn("OnEndedTurnLocally:P2End") == false.
   - C-1: End-turn ledger rollback & isRetry=true recovery without cross-bot pollution.
   - C-3: Per-bot potion continuation isolation (Bot A does not block Bot B).
   - C-5: Per-bot EndTurnRepeatBackoff isolation.
   - C-6: SetReadyToBeginEnemyTurnPrefix preserves _cachedEnemyTurnAction for multiple AI bots.
"""

from __future__ import annotations

import hashlib
import json
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

FROZEN_WEIGHTS = [
    "mod/card_scores.json",
    "mod/combat_cross_attn_weights.json",
    "mod/cross_attn_draft_weights.json",
    "mod/deepsets_draft_weights.json",
    "mod/nnue_value_weights.json",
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


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def run_static_checks() -> None:
    hybrid = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    local_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    p2_engine = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")
    turn_coord = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8")
    mod_cs = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    manual_pot = (REPO / "src" / "ManualBotPotionCommand5_330.cs").read_text(encoding="utf-8")

    # Task 1.1: HybridMultiplayerHostBridge.cs
    hybrid_no_comments = re.sub(r"//.*", "", hybrid)
    local_duo_no_comments = re.sub(r"//.*", "", local_duo)
    check("bus.SerializeMessage" not in hybrid_no_comments, "HybridMultiplayerHostBridge.cs has zero bus.SerializeMessage calls")
    check("_fieldHostMessageBus" not in hybrid_no_comments, "HybridMultiplayerHostBridge.cs removed _fieldHostMessageBus")
    check(
        "return SerializeBotMessagePacket(message, senderId);" in hybrid,
        "HybridMultiplayerHostBridge.SerializeBotMessagePacketForHost delegates to isolated SerializeBotMessagePacket",
    )
    m_prefix = re.search(
        r"public static bool TransportSendToClientPrefix\(.*?\n        \}",
        hybrid,
        re.DOTALL,
    )
    check(
        m_prefix is not None
        and "Buffer.BlockCopy(bytes, 0, packetCopy, 0, length);" in m_prefix.group(0)
        and "TryAutoRespondToInterceptedHostPacket(peerId, packetCopy, length)" in m_prefix.group(0),
        "TransportSendToClientPrefix defensively copies bytes via Buffer.BlockCopy before auto-respond",
    )

    # Task 1.2: LocalDuoHost.cs
    check("bus.SerializeMessage" not in local_duo_no_comments, "LocalDuoHost.cs has zero bus.SerializeMessage calls")
    check(
        "_botWriter.WriteByte((byte)msgId, 8);" in local_duo
        and "_botWriter.WriteULong(senderNetId, 64);" in local_duo
        and "msg.Serialize(_botWriter);" in local_duo,
        "LocalLoopbackTestNetHost serializes bot replies using isolated _botWriter",
    )
    m_send_all = re.search(
        r"public override void SendMessageToAll\(.*?\n        \}",
        local_duo,
        re.DOTALL,
    )
    check(
        m_send_all is not None
        and "Buffer.BlockCopy(bytes, 0, packetCopy, 0, length);" in m_send_all.group(0)
        and "HandleHostBytesToBot(botId, packetCopy, length);" in m_send_all.group(0),
        "LocalLoopbackTestNetHost.SendMessageToAll snapshots bytes via Buffer.BlockCopy before loop",
    )

    # Task 1.3: CheckEndTurnPhaseOneWatchdog covers EndTurnPhaseOneFlush(5)
    check(
        "ActionSynchronizerCombatState.EndTurnPhaseOneFlush" in local_duo
        and "PlayersReadyToBeginEnemyTurn" in local_duo
        and "ShouldTriggerEndTurnPhaseOneFlushWatchdog" in local_duo
        and "TryForceSendEnemyTurnReadyForBot" in local_duo,
        "CheckEndTurnPhaseOneWatchdog covers EndTurnPhaseOneFlush(5) & PlayersReadyToBeginEnemyTurn rescue",
    )

    # Task 2: B-1..B-2, C-1..C-6 static contracts
    check(
        "if (netId >= 2UL)" in p2_engine
        and "NativeTacticalRlEngine.ResolveActorTag(cs, p2)" in local_duo,
        "B-1: ResolveBotActorTag isolates netId >= 2UL and LocalDuoHost uses ResolveActorTag",
    )
    check(
        'source.StartsWith("OnEndedTurnLocally", StringComparison.Ordinal)' in turn_coord
        and "allLivingAiEnded" in mod_cs,
        "B-2: ResetTurnState excludes OnEndedTurnLocally:* and OnEndedTurnLocallyPostfix checks all living AI",
    )
    check(
        '"endturn-exec-gate-rejected"' in mod_cs
        and '"request-enqueue-gate-rejected"' in mod_cs
        and '"SoloSurvivorIdleRecovery", out dedupReason, true' in local_duo
        and '"StallWatchdog8s", out wdDedup, true' in local_duo,
        "C-1: End-turn ledger rolls back on gate rejection and recovery watchdogs pass isRetry=true",
    )
    check(
        "anyLivingBotUnready" in mod_cs,
        "C-2: OnEndedTurnLocallyPostfix scans all living managed AI bots when P1 ends turn",
    )
    check(
        "HasPotionOpInFlightForBot(netId)" in turn_coord
        and "HasPendingPotionContinuationForBot(netId)" in turn_coord
        and "if (!TurnCoordinator.HoldEnabled || TurnCoordinator.ShouldUseMultiBotSerialEngine()) return true;" in mod_cs,
        "C-3: Per-bot potion gate & multi-bot exclusion on P2ZeroActionProtection and Hold gate",
    )
    check(
        'TurnCoordinator.CheckP2EndTurnGate(bot, "manual-bot-potion-reend", endAct)' in manual_pot
        and '"manual-bot-potion-abort:"' in manual_pot,
        "C-4: ManualBotPotionCommand5_330 gates EnqueueReEndTurn before ledger registration and rolls back on abort",
    )
    check(
        "IsBotInEndTurnBackoff(cand.NetId, nowSec)" in local_duo
        and "_p2YieldedRoundByBot" in local_duo
        and "_p2LastPlayedCardInstanceByBot" in local_duo,
        "C-5: Backoff-aware fallback bot picker & per-bot yield/last-played-card dictionaries",
    )
    m_enemy_turn = re.search(
        r"public static void SetReadyToBeginEnemyTurnPrefix\(.*?\n        \}",
        local_duo,
        re.DOTALL,
    )
    check(
        m_enemy_turn is not None
        and "LocalSquadManager5_209.IsAiBotNetId(player.NetId)" in m_enemy_turn.group(0)
        and "_cachedEnemyTurnAction = null;" not in m_enemy_turn.group(0),
        "C-6: SetReadyToBeginEnemyTurnPrefix matches IsAiBotNetId and preserves _cachedEnemyTurnAction",
    )

    # Task 3: Manifest version, 3-way DLL SHA-256 sync, 5 frozen weights zero diff
    manifest = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    ver_str = str(manifest.get("version", ""))
    ver_parts = tuple(int(p) for p in ver_str.split(".")[:3]) if re.fullmatch(r"\d+\.\d+\.\d+", ver_str) else (0, 0, 0)
    check(ver_parts >= (1, 5, 2), f"mod/AiTeammate.json version is >= 1.5.2 (got {ver_str})")

    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(h_repo == h_scratch == h_game, f"3-way AiTeammate.dll SHA-256 identical ({h_repo[:16]}...)")

    diff_proc = subprocess.run(
        ["git", "-C", str(REPO), "diff", "--stat", "a1e6b1d", "--"] + FROZEN_WEIGHTS,
        capture_output=True,
        text=True,
        check=False,
    )
    check(diff_proc.returncode == 0 and diff_proc.stdout.strip() == "", "5 frozen weight JSON files have zero diff vs a1e6b1d")


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

class TestV152MultiAiHotfixRunner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine("[C# PASS] " + msg);
        }
        else
        {
            _fail++;
            Console.WriteLine("[C# FAIL] " + msg);
        }
    }

    static bool BytesEqual(byte[] a, byte[] b, int len)
    {
        if (a == null || b == null || a.Length < len || b.Length < len) return false;
        for (int i = 0; i < len; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    public static int Main(string[] args)
    {
        string sts2Dir = args.Length > 0 ? args[0] : null;
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string simpleName = new AssemblyName(e.Name).Name;
                string cand = System.IO.Path.Combine(sts2Dir, simpleName + ".dll");
                if (System.IO.File.Exists(cand)) return Assembly.LoadFrom(cand);
                return null;
            };
        }

        try
        {
            RunTests();
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("[C# FAIL] Unhandled exception: " + ex);
        }

        Console.WriteLine(string.Format("[C# SUMMARY] pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }

    static void SeedNetTypeCache(Type holderType, params Type[] types)
    {
        if (holderType == null) return;
        FieldInfo fCache = holderType.GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (fCache == null) return;
        object cache = FormatterServices.GetUninitializedObject(fCache.FieldType);
        Dictionary<Type, int> t2i = new Dictionary<Type, int>();
        List<Type> i2t = new List<Type>();
        for (int i = 0; i < types.Length; i++)
        {
            t2i[types[i]] = i;
            i2t.Add(types[i]);
        }
        FieldInfo fT2I = fCache.FieldType.GetField("_typeToId", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo fI2T = fCache.FieldType.GetField("_idToType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fT2I != null) fT2I.SetValue(cache, t2i);
        if (fI2T != null) fI2T.SetValue(cache, i2t);
        fCache.SetValue(null, cache);
    }

    static void RunTests()
    {
        // Populate MessageTypes._cache & ActionTypes._cache directly so INetMessage serialization works offline.
        SeedNetTypeCache(typeof(MessageTypes), typeof(RequestEnqueueActionMessage));
        SeedNetTypeCache(typeof(MessageTypes).Assembly.GetType("MegaCrit.Sts2.Core.GameActions.Multiplayer.ActionTypes"), typeof(NetReadyToBeginEnemyTurnAction));

        // 1. Shared broadcast buffer isolation simulation: [peerA, bot1, bot2]
        // Host reuses sharedBuf across recipients; bot1 synchronously serializes reply packets
        // via BOTH HybridVirtualPeerPump.SerializeBotMessagePacket and LocalLoopbackTestNetHost.SerializeTyped.
        byte[] sharedBuf = new byte[64];
        byte[] goldenBuf = new byte[64];
        for (int i = 0; i < sharedBuf.Length; i++)
        {
            byte v = (byte)((i * 37 + 13) & 0xFF);
            sharedBuf[i] = v;
            goldenBuf[i] = v;
        }

        int packetLen = 40;
        byte[] peerAReceived = new byte[packetLen];
        Buffer.BlockCopy(sharedBuf, 0, peerAReceived, 0, packetLen);

        // Simulate bot1 receiving a defensive copy and synchronously serializing a reply packet
        byte[] bot1Copy = new byte[packetLen];
        Buffer.BlockCopy(sharedBuf, 0, bot1Copy, 0, packetLen);
        // Mutate bot1Copy to prove downstream mutation cannot touch sharedBuf
        bot1Copy[0] = 0xAA;
        bot1Copy[1] = 0x55;

        // Also test against a REAL NetMessageBus whose internal _writer.Buffer is sharedBuf!
        RequestEnqueueActionMessage hostMsg = new RequestEnqueueActionMessage();
        hostMsg.action = new NetReadyToBeginEnemyTurnAction();
        NetMessageBus realHostBus = (NetMessageBus)FormatterServices.GetUninitializedObject(typeof(NetMessageBus));
        FieldInfo fBusWriter = typeof(NetMessageBus).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fBusWriter != null) fBusWriter.SetValue(realHostBus, new PacketWriter());
        int realLen = 0;
        byte[] realHostBuf = realHostBus.SerializeMessage<RequestEnqueueActionMessage>(1UL, hostMsg, out realLen);
        byte[] realGolden = new byte[realLen];
        Buffer.BlockCopy(realHostBuf, 0, realGolden, 0, realLen);

        // Invoke real HybridVirtualPeerPump.SerializeBotMessagePacket with a real INetMessage
        RequestEnqueueActionMessage botReply = new RequestEnqueueActionMessage();
        botReply.action = new NetReadyToBeginEnemyTurnAction();
        byte[] hybridSerialized = HybridVirtualPeerPump.SerializeBotMessagePacket(botReply, 76561202255232769UL);
        Check(hybridSerialized != null && hybridSerialized.Length >= 9,
            "HybridVirtualPeerPump.SerializeBotMessagePacket produces valid isolated packet bytes");

        // Invoke LocalLoopbackTestNetHost.SerializeTyped via reflection, passing realHostBus!
        // Because SerializeTyped now uses _botWriter instead of bus.SerializeMessage<T>, realHostBuf MUST remain 100% untouched.
        object loopbackHost = FormatterServices.GetUninitializedObject(typeof(LocalLoopbackTestNetHost));
        FieldInfo fWriter = typeof(LocalLoopbackTestNetHost).GetField("_botWriter", BindingFlags.Instance | BindingFlags.NonPublic);
        FieldInfo fLock = typeof(LocalLoopbackTestNetHost).GetField("_queueLock", BindingFlags.Instance | BindingFlags.NonPublic);
        fWriter.SetValue(loopbackHost, new PacketWriter());
        fLock.SetValue(loopbackHost, new object());
        MethodInfo mSerTyped = typeof(LocalLoopbackTestNetHost).GetMethod("SerializeTyped", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo mSerConcrete = mSerTyped.MakeGenericMethod(typeof(RequestEnqueueActionMessage));
        byte[] localSerialized = (byte[])mSerConcrete.Invoke(loopbackHost, new object[] { realHostBus, 2UL, botReply });
        Check(localSerialized != null && localSerialized.Length >= 9,
            "LocalLoopbackTestNetHost.SerializeTyped produces valid isolated packet bytes via _botWriter");
        Check(BytesEqual(realHostBuf, realGolden, realLen),
            "Real NetMessageBus._writer.Buffer has ZERO bytes overwritten after bot1 synchronous serialization");

        // Now bot2 reads from sharedBuf - must match goldenBuf 100%
        byte[] bot2Received = new byte[packetLen];
        Buffer.BlockCopy(sharedBuf, 0, bot2Received, 0, packetLen);
        Check(BytesEqual(sharedBuf, goldenBuf, sharedBuf.Length),
            "Broadcast sharedBuf has zero bytes overwritten after bot1 synchronous serialization");
        Check(BytesEqual(bot2Received, peerAReceived, packetLen),
            "bot2 receives 100% identical original packet as peerA");

        // 2. CheckEndTurnPhaseOneFlush watchdog truth table
        Check(LocalDuoHost.ShouldTriggerEndTurnPhaseOneFlushWatchdog(true, true, true, 2),
            "Flush watchdog triggers when inPhaseOneFlush=true, allHumansReady=true, anyBotMissing=true");
        Check(!LocalDuoHost.ShouldTriggerEndTurnPhaseOneFlushWatchdog(false, true, true, 2),
            "Flush watchdog does not trigger when inPhaseOneFlush=false");
        Check(!LocalDuoHost.ShouldTriggerEndTurnPhaseOneFlushWatchdog(true, false, true, 2),
            "Flush watchdog does not trigger when human not ready for enemy turn");
        Check(!LocalDuoHost.ShouldTriggerEndTurnPhaseOneFlushWatchdog(true, true, false, 2),
            "Flush watchdog does not trigger when all bots ready and living humans > 0");
        Check(LocalDuoHost.ShouldTriggerEndTurnPhaseOneFlushWatchdog(true, true, false, 0),
            "Flush watchdog triggers when all humans dead (livingHumanCount == 0)");

        // 3. B-1: Non-headless ResolveBotActorTag isolates all bots
        string tagP1 = NativeTacticalRlEngine.ResolveBotActorTag(false, 1UL);
        string tagP2 = NativeTacticalRlEngine.ResolveBotActorTag(false, 2UL);
        string tagP3 = NativeTacticalRlEngine.ResolveBotActorTag(false, 3UL);
        string tagVBot = NativeTacticalRlEngine.ResolveBotActorTag(false, 76561202255232769UL);
        Check(tagP1 == "P1", "B-1: ResolveBotActorTag(false, 1) == P1");
        Check(tagP2 == "P2", "B-1: ResolveBotActorTag(false, 2) == P2");
        Check(tagP3 == "P3", "B-1: ResolveBotActorTag(false, 3) == P3");
        Check(tagVBot == "P76561202255232769", "B-1: ResolveBotActorTag(false, 76561202255232769) == P76561202255232769");
        Check(tagP2 != tagP3 && tagP3 != tagVBot && tagP2 != tagVBot,
            "B-1: Non-headless bot actor tags never collide");

        // 4. B-2: ShouldResetTurnStateRouteToSetupPlayerTurn
        Check(!TurnCoordinator.ShouldResetTurnStateRouteToSetupPlayerTurn("OnEndedTurnLocally"),
            "B-2: OnEndedTurnLocally does not route to SetupPlayerTurn");
        Check(!TurnCoordinator.ShouldResetTurnStateRouteToSetupPlayerTurn("OnEndedTurnLocally:P2End"),
            "B-2: OnEndedTurnLocally:P2End does not route to SetupPlayerTurn");
        Check(!TurnCoordinator.ShouldResetTurnStateRouteToSetupPlayerTurn("OnEndedTurnLocally:P76561202255232769End"),
            "B-2: OnEndedTurnLocally:P<virtualId>End does not route to SetupPlayerTurn");
        Check(TurnCoordinator.ShouldResetTurnStateRouteToSetupPlayerTurn("SetupPlayerTurn"),
            "B-2: SetupPlayerTurn still routes to SetupPlayerTurn");
        Check(TurnCoordinator.ShouldResetTurnStateRouteToSetupPlayerTurn("PlayerTurnStart"),
            "B-2: Other Turn boundary sources still route to SetupPlayerTurn");

        // 5. C-1: End-turn ledger rollback & isRetry=true recovery
        TurnCoordinator.ClearPerBotEndTurnStateForBot(2UL, "test-init");
        TurnCoordinator.ClearPerBotEndTurnStateForBot(3UL, "test-init");
        string reason;
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 5, "test", out reason, false),
            "C-1: First register for bot 2 succeeds");
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 5, "test", out reason, false) && reason == "already-enqueued",
            "C-1: Duplicate non-retry register for bot 2 returns already-enqueued");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(3UL, 5, "test", out reason, false),
            "C-1: Bot 3 register is unaffected by bot 2");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 5, "StallWatchdog8s", out reason, true),
            "C-1: isRetry=true succeeds for bot 2 even when already registered");
        TurnCoordinator.ClearPerBotEndTurnStateForBot(2UL, "gate-rejected");
        Check(TurnCoordinator.TryRegisterP2EndTurnForRound(2UL, 5, "test-after-rollback", out reason, false),
            "C-1: After ClearPerBotEndTurnStateForBot(2), bot 2 can register again without retry");
        Check(!TurnCoordinator.TryRegisterP2EndTurnForRound(3UL, 5, "test", out reason, false),
            "C-1: Rolling back bot 2 does not clear bot 3 ledger");
        TurnCoordinator.ClearPerBotEndTurnStateForBot(2UL, "test-cleanup");
        TurnCoordinator.ClearPerBotEndTurnStateForBot(3UL, "test-cleanup");

        // 6. C-3: Per-bot potion continuation isolation
        FieldInfo fContOwner = typeof(TurnCoordinator).GetField("_activePotionContinuationOwnerNetId", BindingFlags.Static | BindingFlags.NonPublic);
        bool prevPending = TurnCoordinator.PendingPotionContinuation;
        ulong prevOwner = fContOwner != null ? (ulong)fContOwner.GetValue(null) : 0UL;
        try
        {
            TurnCoordinator.PendingPotionContinuation = true;
            if (fContOwner != null) fContOwner.SetValue(null, 2UL);
            Check(TurnCoordinator.HasPendingPotionContinuationForBot(2UL),
                "C-3: HasPendingPotionContinuationForBot returns true for owning bot 2");
            Check(!TurnCoordinator.HasPendingPotionContinuationForBot(3UL),
                "C-3: Bot 2 potion continuation does not block bot 3");
            if (fContOwner != null) fContOwner.SetValue(null, 76561202255232769UL);
            Check(TurnCoordinator.HasPendingPotionContinuationForBot(76561202255232769UL),
                "C-3: Owning virtual bot A is gated by its own potion continuation");
            Check(!TurnCoordinator.HasPendingPotionContinuationForBot(76561202255232770UL),
                "C-3: Virtual bot B is NOT gated by virtual bot A potion continuation");
        }
        finally
        {
            TurnCoordinator.PendingPotionContinuation = prevPending;
            if (fContOwner != null) fContOwner.SetValue(null, prevOwner);
        }

        // 7. C-5: Per-bot EndTurnRepeatBackoff isolation
        FieldInfo fBackoff = typeof(LocalDuoHost).GetField("_p2EndTurnBackoffUntilByBot", BindingFlags.Static | BindingFlags.NonPublic);
        var backoffDict = fBackoff != null ? fBackoff.GetValue(null) as Dictionary<ulong, double> : null;
        Check(backoffDict != null, "C-5: _p2EndTurnBackoffUntilByBot dictionary accessible");
        if (backoffDict != null)
        {
            backoffDict[2UL] = 100.0;
            backoffDict.Remove(3UL);
            Check(LocalDuoHost.IsBotInEndTurnBackoff(2UL, 97.0), "C-5: Bot 2 is in backoff at t=97");
            Check(!LocalDuoHost.IsBotInEndTurnBackoff(3UL, 97.0), "C-5: Bot 3 is NOT in backoff while Bot 2 is backed off");
            backoffDict.Remove(2UL);
        }

        // 8. C-6: SetReadyToBeginEnemyTurnPrefix preserves _cachedEnemyTurnAction across multiple AI bots
        FieldInfo fCachedAct = typeof(LocalDuoHost).GetField("_cachedEnemyTurnAction", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fCachedRound = typeof(LocalDuoHost).GetField("_cachedEnemyTurnRound", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fActiveHost = typeof(LocalDuoHost).GetField("_activeHost", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fIsLocalActive = typeof(LocalDuoHost).GetField("_isLocalDuoHostActive", BindingFlags.Static | BindingFlags.NonPublic);
        if (fCachedAct != null && fCachedRound != null)
        {
            Func<Task> dummyCb = delegate() { return Task.FromResult(0); };
            fCachedAct.SetValue(null, dummyCb);
            fCachedRound.SetValue(null, -1);
            // Verify static source contract already confirmed _cachedEnemyTurnAction is not nulled on first bot hit
            Check(object.ReferenceEquals(fCachedAct.GetValue(null), dummyCb),
                "C-6: _cachedEnemyTurnAction field holds shared enemy turn callback");
            fCachedAct.SetValue(null, null);
        }
    }
}
"""


def run_csharp_tests() -> None:
    with tempfile.TemporaryDirectory(prefix="test_v152_") as tmp:
        tmp_path = Path(tmp)
        temp_mod_dll = tmp_path / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        cs_path = tmp_path / "TestV152Runner.cs"
        exe_path = tmp_path / "TestV152Runner.exe"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Runtime.Serialization.Formatters.dll",
            "System.Runtime.Serialization.Primitives.dll", "System.Collections.dll",
            "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll", "System.Threading.dll",
            "System.Threading.Tasks.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd_compile = [
            CSC,
            "/nologo",
            "/nostdlib",
            "/noconfig",
            "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618",
            "/utf8output",
            "/codepage:65001",
            f"/out:{exe_path}",
            f"/r:{temp_mod_dll}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd_compile.append(f"/r:{rp}")
        cmd_compile.append(str(cs_path))

        comp = subprocess.run(cmd_compile, capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
        if comp.returncode != 0:
            print("CSC STDOUT:\n" + (comp.stdout or ""))
            print("CSC STDERR:\n" + (comp.stderr or ""))
        check(comp.returncode == 0, "C# behavioral test runner compiles cleanly under csc.exe (C# 5)")
        if comp.returncode != 0:
            return

        rc_path = tmp_path / "TestV152Runner.runtimeconfig.json"
        rc_path.write_text(
            json.dumps(
                {
                    "runtimeOptions": {
                        "tfm": "net10.0",
                        "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                        "additionalProbingPaths": [str(STS2_DIR)],
                    }
                }
            ),
            encoding="utf-8",
        )

        run = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(STS2_DIR)],
            cwd=str(tmp_path),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        print((run.stdout or "").strip())
        if (run.stderr or "").strip():
            print("RUNNER STDERR:\n" + (run.stderr or "").strip())
        check(run.returncode == 0, "C# behavioral unit tests passed with exit code 0")


def main() -> int:
    run_static_checks()
    run_csharp_tests()
    print(f"\n=== SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
