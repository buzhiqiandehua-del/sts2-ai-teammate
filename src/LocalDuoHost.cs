// Clean-Room Original Local Duo Kernel (LocalDuoHost Phase 1)
// Directive #5.106: Built strictly from official sts2.dll (v0.113.0) native interfaces.
// Strict C# 5 compatible (csc.exe 4.8.9221.0). Zero third-party multi-control dependency.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;

namespace AiTeammate
{
    public sealed class PendingCombatSyncRetryItem
    {
        public ulong BotNetId;
        public int CapturedRunGen;
        public int CapturedRoomGen;
        public long CapturedSyncRoundId;
        public double EnqueuedAtSec;
        public double NextRetryAtSec;
        public int AttemptCount;
    }

    /// <summary>
    /// Directive #5.264 Task 1.1:
    /// Pure-logic per-bot delayed retry queue for SyncPlayerDataMessage requests arriving before
    /// RunState or RunState.Players[bot] finishes hydrating on Floor 0 / room load.
    /// Deduplicates by BotNetId, throttles retries every 150ms up to 15.0s, and invalidates stale
    /// items whenever RunGen changes.
    /// </summary>
    public sealed class PendingCombatSyncRetryQueue
    {
        public const double InitialDelaySec = 0.12;
        public const double RetryIntervalSec = 0.15;
        public const double MaxWindowSec = 15.0;

        private readonly object _lock = new object();
        private readonly Dictionary<ulong, PendingCombatSyncRetryItem> _items = new Dictionary<ulong, PendingCombatSyncRetryItem>();

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _items.Count;
                }
            }
        }

        public bool HasPending(ulong botNetId)
        {
            lock (_lock)
            {
                return _items.ContainsKey(botNetId);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _items.Clear();
            }
        }

        public void Remove(ulong botNetId)
        {
            lock (_lock)
            {
                _items.Remove(botNetId);
            }
        }

        public bool TryGetItemSnapshot(ulong botNetId, out PendingCombatSyncRetryItem snapshot)
        {
            lock (_lock)
            {
                PendingCombatSyncRetryItem item;
                if (_items.TryGetValue(botNetId, out item) && item != null)
                {
                    snapshot = new PendingCombatSyncRetryItem
                    {
                        BotNetId = item.BotNetId,
                        CapturedRunGen = item.CapturedRunGen,
                        CapturedRoomGen = item.CapturedRoomGen,
                        CapturedSyncRoundId = item.CapturedSyncRoundId,
                        EnqueuedAtSec = item.EnqueuedAtSec,
                        NextRetryAtSec = item.NextRetryAtSec,
                        AttemptCount = item.AttemptCount
                    };
                    return true;
                }
                snapshot = null;
                return false;
            }
        }

        public void EnqueueOrKeep(ulong botNetId, int runGen, int roomGen, double nowSec, long syncRoundId = 0L)
        {
            if (botNetId == 0UL) return;
            lock (_lock)
            {
                PendingCombatSyncRetryItem existing;
                if (_items.TryGetValue(botNetId, out existing) && existing != null)
                {
                    if (existing.CapturedRunGen == runGen
                        && existing.CapturedRoomGen == roomGen
                        && existing.CapturedSyncRoundId == syncRoundId)
                    {
                        // Deduplicate same-run/same-room/same-round retry entry; preserve EnqueuedAtSec and schedule.
                        return;
                    }
                }
                _items[botNetId] = new PendingCombatSyncRetryItem
                {
                    BotNetId = botNetId,
                    CapturedRunGen = runGen,
                    CapturedRoomGen = roomGen,
                    CapturedSyncRoundId = syncRoundId,
                    EnqueuedAtSec = nowSec,
                    NextRetryAtSec = nowSec + InitialDelaySec,
                    AttemptCount = 0
                };
            }
        }

        public List<PendingCombatSyncRetryItem> CollectDueAndPrune(
            double nowSec,
            int currentRunGen,
            out List<ulong> expiredBotIds,
            out List<ulong> staleRunGenBotIds)
        {
            expiredBotIds = new List<ulong>();
            staleRunGenBotIds = new List<ulong>();
            List<PendingCombatSyncRetryItem> due = new List<PendingCombatSyncRetryItem>();
            lock (_lock)
            {
                if (_items.Count == 0) return due;
                List<ulong> keys = new List<ulong>(_items.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    ulong botId = keys[i];
                    PendingCombatSyncRetryItem item = _items[botId];
                    if (item == null)
                    {
                        _items.Remove(botId);
                        continue;
                    }
                    if (item.CapturedRunGen != currentRunGen)
                    {
                        _items.Remove(botId);
                        staleRunGenBotIds.Add(botId);
                        continue;
                    }
                    if ((nowSec - item.EnqueuedAtSec) > MaxWindowSec)
                    {
                        _items.Remove(botId);
                        expiredBotIds.Add(botId);
                        continue;
                    }
                    if (nowSec + 1e-9 >= item.NextRetryAtSec)
                    {
                        item.AttemptCount++;
                        item.NextRetryAtSec = nowSec + RetryIntervalSec;
                        due.Add(new PendingCombatSyncRetryItem
                        {
                            BotNetId = item.BotNetId,
                            CapturedRunGen = item.CapturedRunGen,
                            CapturedRoomGen = item.CapturedRoomGen,
                            CapturedSyncRoundId = item.CapturedSyncRoundId,
                            EnqueuedAtSec = item.EnqueuedAtSec,
                            NextRetryAtSec = item.NextRetryAtSec,
                            AttemptCount = item.AttemptCount
                        });
                    }
                }
            }
            return due;
        }
    }

    /// <summary>
    /// Hotfix v1.4.1 (Issue #5): Compatibility bridge for STS2-RitsuLib v0.6.24+ NetChecksums.
    /// RitsuLib allocates per-peer connection generation tokens in a prefix on
    /// NetHostGameService.OnPeerConnected(ulong). Virtual AI peers bypass OnPeerConnected
    /// (to avoid HandshakeManager timeouts) and call HandshakeSucceeded directly, which left
    /// RitsuLib with active generation=0 and caused ClientLobbyJoinRequestMessage to be dropped.
    /// Strict C# 5 compatible; zero hard dependency on RitsuLib.
    /// </summary>
    public static class RitsuLibNetChecksumCompat
    {
        private const string HandshakeServiceTypeName = "STS2RitsuLib.Networking.Checksums.NetChecksumHandshakeService";
        private const string OnHostPeerConnectedMethodName = "OnHostPeerConnected";

        private static bool _lookupDone;
        private static MethodInfo _cachedOnHostPeerConnected;
        private static readonly object _lookupLock = new object();

        public static bool NotifyHostVirtualPeerConnected(NetHostGameService hostService, ulong peerId)
        {
            if (hostService == null || peerId == 0UL) return false;
            MethodInfo method = ResolveOnHostPeerConnectedMethod();
            if (method == null) return false;
            try
            {
                method.Invoke(null, new object[] { hostService, peerId });
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][RitsuCompat] Allocated RitsuLib NetChecksum peer token for virtual peer={0}",
                    peerId));
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                BattleTraceRecorder.SafePrintErr(string.Format(
                    "[AiTeammate][RitsuCompat] OnHostPeerConnected invoke failed peer={0}: {1}",
                    peerId, inner.Message));
                return false;
            }
        }

        public static bool TryInvokeHostPeerConnectedOnType(Type handshakeServiceType, object hostService, ulong peerId)
        {
            if (handshakeServiceType == null || hostService == null || peerId == 0UL) return false;
            MethodInfo method = FindOnHostPeerConnectedMethod(handshakeServiceType);
            if (method == null) return false;
            try
            {
                method.Invoke(null, new object[] { hostService, peerId });
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex.InnerException != null ? ex.InnerException : ex;
                BattleTraceRecorder.SafePrintErr(string.Format(
                    "[AiTeammate][RitsuCompat] TryInvokeHostPeerConnectedOnType error peer={0}: {1}",
                    peerId, inner.Message));
                return false;
            }
        }

        private static MethodInfo ResolveOnHostPeerConnectedMethod()
        {
            if (_lookupDone) return _cachedOnHostPeerConnected;
            lock (_lookupLock)
            {
                if (_lookupDone) return _cachedOnHostPeerConnected;
                try
                {
                    Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < assemblies.Length; i++)
                    {
                        Assembly asm = assemblies[i];
                        if (asm == null) continue;
                        Type t = null;
                        try { t = asm.GetType(HandshakeServiceTypeName, false); } catch { t = null; }
                        if (t != null)
                        {
                            MethodInfo m = FindOnHostPeerConnectedMethod(t);
                            if (m != null)
                            {
                                _cachedOnHostPeerConnected = m;
                                break;
                            }
                        }
                    }
                }
                catch { }
                _lookupDone = true;
                return _cachedOnHostPeerConnected;
            }
        }

        private static MethodInfo FindOnHostPeerConnectedMethod(Type handshakeServiceType)
        {
            if (handshakeServiceType == null) return null;
            MethodInfo m = handshakeServiceType.GetMethod(
                OnHostPeerConnectedMethodName,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(NetHostGameService), typeof(ulong) },
                null);
            return m;
        }
    }

    /// <summary>
    /// Clean-Room in-process NetHost built on sts2.dll AbstractTestNetHost / NetHost.
    /// Hosts P1 locally on HostNetId (default 1) and simulates 1..3 AI bots on BotNetIds (2..4)
    /// without touching Steam lobbies or ENet sockets.
    /// </summary>
    public sealed class LocalLoopbackTestNetHost : AbstractTestNetHost
    {
        private readonly NetHostGameService _service;
        private readonly ulong _hostNetId;
        private readonly List<ulong> _botNetIds = new List<ulong>();
        private readonly List<ulong> _peerIds = new List<ulong>();
        private readonly Queue<QueuedBotMessage> _outboundBotToHost = new Queue<QueuedBotMessage>();
        private readonly PendingCombatSyncRetryQueue _pendingCombatSyncRetries = new PendingCombatSyncRetryQueue();
        private static readonly System.Diagnostics.Stopwatch _hostClock = System.Diagnostics.Stopwatch.StartNew();
        private readonly PacketWriter _botWriter = new PacketWriter();
        private readonly object _queueLock = new object();

        private bool _isConnected;
        private bool _isClosed;
        private bool _botHandshakeStarted;
        private NetMessageBus _cachedMessageBus;
        private FieldInfo _fieldMessageBus;
        private readonly Dictionary<ulong, CharacterModel> _botCharacters = new Dictionary<ulong, CharacterModel>();
        // #5.162 Task1: black-screen hang was caused by floor-based sync dedup. Sync replies are
        // now unconditional on the host-driven path (see ShouldReplyCombatSyncRound); two distinct
        // WaitForSync rounds on the SAME TotalFloor must both be answered. No TotalFloor value is
        // ever used as a dedup key again.
        private readonly HashSet<string> _repliedReadyEnemyTurnKeys = new HashSet<string>();
        private readonly HashSet<string> _repliedActVoteKeys = new HashSet<string>();
        private readonly HashSet<byte> _filteredUnknownFirstBytes = new HashSet<byte>();
        private int _filteredUnknownPacketCount;
        private int _testReadySeq;
        private int _turnSeq;
        private RunLocation _lastEnemyTurnReadyLoc;
        private bool _hasLastEnemyTurnReadyLoc;

        private struct QueuedBotMessage
        {
            public ulong SenderNetId;
            public INetMessage Message;
            public bool SkipLobbyCheck;
        }

        public LocalLoopbackTestNetHost(NetHostGameService service, ulong hostNetId, ulong botNetId)
            : this(service, hostNetId, new ulong[] { (botNetId != 0 && botNetId != (hostNetId != 0 ? hostNetId : 1UL)) ? botNetId : ((hostNetId != 0 ? hostNetId : 1UL) + 1UL) })
        {
        }

        public LocalLoopbackTestNetHost(NetHostGameService service, ulong hostNetId, IList<ulong> botNetIds)
            : base(service)
        {
            _service = service;
            _hostNetId = hostNetId != 0 ? hostNetId : 1UL;
            _fieldMessageBus = typeof(NetHostGameService).GetField("_messageBus", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (botNetIds != null)
            {
                for (int i = 0; i < botNetIds.Count; i++)
                {
                    ulong id = botNetIds[i];
                    if (id != 0 && id != _hostNetId && !_botNetIds.Contains(id))
                    {
                        _botNetIds.Add(id);
                    }
                }
            }
            if (_botNetIds.Count == 0) _botNetIds.Add(_hostNetId + 1UL);
            try
            {
                CharacterModel defChar = ModelDb.Character<Silent>();
                for (int i = 0; i < _botNetIds.Count; i++) _botCharacters[_botNetIds[i]] = defChar;
            }
            catch { }
        }

        public ulong HostNetId { get { return _hostNetId; } }
        public ulong BotNetId { get { return _botNetIds.Count > 0 ? _botNetIds[0] : 2UL; } }
        public IReadOnlyList<ulong> BotNetIds { get { return _botNetIds; } }
        public NetHostGameService Service { get { return _service; } }
        public bool IsClosed { get { return _isClosed; } }

        public CharacterModel GetBotCharacter(ulong botNetId)
        {
            CharacterModel ch;
            if (_botCharacters.TryGetValue(botNetId, out ch) && ch != null) return ch;
            try { ch = ModelDb.Character<Silent>(); } catch { ch = null; }
            if (ch != null) _botCharacters[botNetId] = ch;
            return ch;
        }

        public void SetBotCharacter(ulong botNetId, CharacterModel ch)
        {
            if (ch != null) _botCharacters[botNetId] = ch;
        }

        public CharacterModel BotCharacter
        {
            get { return GetBotCharacter(BotNetId); }
            set { SetBotCharacter(BotNetId, value); }
        }

        public override bool IsConnected { get { return _isConnected; } }
        public override ulong NetId { get { return _hostNetId; } }
        public override IEnumerable<ulong> ConnectedPeerIds { get { return _peerIds; } }

        public override Task<NetErrorInfo?> StartHost(int maxClients)
        {
            _isConnected = true;
            _isClosed = false;
            return Task.FromResult<NetErrorInfo?>(null);
        }

        public void SimulateBotConnected()
        {
            if (!_isConnected || _botHandshakeStarted) return;
            _botHandshakeStarted = true;
            for (int i = 0; i < _botNetIds.Count; i++)
            {
                ulong botId = _botNetIds[i];
                if (!_peerIds.Contains(botId))
                {
                    _peerIds.Add(botId);
                }
                LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot peer handshake succeeded: HostNetId={0} BotNetId={1}", _hostNetId, botId));
                RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(_service, botId);
                _service.HandshakeSucceeded(botId, LocalDuoHost.GetSafeLocalVersion());
            }
        }

        public void EnqueueBotMessage(INetMessage message)
        {
            EnqueueBotMessage(BotNetId, message);
        }

        public void EnqueueBotMessage(ulong botNetId, INetMessage message)
        {
            if (message == null || !_isConnected) return;
            if (!_botNetIds.Contains(botNetId)) botNetId = BotNetId;
            lock (_queueLock)
            {
                _outboundBotToHost.Enqueue(new QueuedBotMessage { SenderNetId = botNetId, Message = message });
            }
        }

        public override void Update()
        {
            DrainBotOutbound();
        }

        public void DrainBotOutbound()
        {
            if (!_isConnected || _service == null) return;
            DrainPendingCombatSyncRetries(GetHostNowSec());
            NetMessageBus bus = GetMessageBus();
            if (bus == null) return;

            int guard = 0;
            while (guard++ < 128)
            {
                QueuedBotMessage next;
                lock (_queueLock)
                {
                    if (_outboundBotToHost.Count == 0) break;
                    next = _outboundBotToHost.Dequeue();
                }
                if (next.Message == null) continue;
                try
                {
                    DispatchMessageFromBot(bus, next.SenderNetId, next.Message);
                }
                catch (Exception ex)
                {
                    GD.PrintErr("[AiTeammate][LocalDuo] DispatchMessageFromBot error for " + next.Message.GetType().Name + ": " + ex);
                }
            }
        }

        private void DispatchMessageFromBot(NetMessageBus bus, ulong senderNetId, INetMessage msg)
        {
            byte[] packet = SerializeBotPacket(senderNetId, msg);
            if (packet == null || packet.Length == 0) return;

            _service.OnPacketReceived(senderNetId, packet, msg.Mode, 0);
        }

        private byte[] SerializeBotPacket(ulong senderNetId, INetMessage msg)
        {
            if (msg == null || senderNetId == 0UL) return null;
            lock (_queueLock)
            {
                _botWriter.Reset();
                int msgId = MessageTypes.ToId(msg);
                _botWriter.WriteByte((byte)msgId, 8);
                _botWriter.WriteULong(senderNetId, 64);
                msg.Serialize(_botWriter);
                int len = _botWriter.BytePosition;
                if (len <= 0 || _botWriter.Buffer == null || _botWriter.Buffer.Length < len) return null;
                byte[] slice = new byte[len];
                Buffer.BlockCopy(_botWriter.Buffer, 0, slice, 0, len);
                return slice;
            }
        }

        private byte[] SerializeTyped<T>(NetMessageBus bus, ulong senderNetId, T msg) where T : INetMessage
        {
            // Directive #5.332 (Issue #6): Always use isolated _botWriter, never host bus.SerializeMessage<T>.
            return SerializeBotPacket(senderNetId, msg);
        }

        public override void SetHostIsClosed(bool isClosed)
        {
            _isClosed = isClosed;
        }

        public override void SendMessageToClient(ulong peerId, byte[] bytes, int length, NetTransferMode mode, int channel)
        {
            if (!_botNetIds.Contains(peerId) || bytes == null || length <= 0 || bytes.Length < length) return;
            byte[] packetCopy = new byte[length];
            Buffer.BlockCopy(bytes, 0, packetCopy, 0, length);
            HandleHostBytesToBot(peerId, packetCopy, length);
        }

        public override void SendMessageToAll(byte[] bytes, int length, NetTransferMode mode, int channel)
        {
            if (bytes == null || length <= 0 || bytes.Length < length) return;
            byte[] packetCopy = new byte[length];
            Buffer.BlockCopy(bytes, 0, packetCopy, 0, length);
            for (int i = 0; i < _botNetIds.Count; i++)
            {
                ulong botId = _botNetIds[i];
                if (_peerIds.Contains(botId))
                {
                    HandleHostBytesToBot(botId, packetCopy, length);
                }
            }
        }

        public override void DisconnectClient(ulong peerId, NetError reason, bool now, string debugReason)
        {
            _peerIds.Remove(peerId);
            if (_peerIds.Count == 0) _botHandshakeStarted = false;
            try
            {
                _service.OnPeerDisconnected(peerId, new NetErrorInfo(reason, false));
            }
            catch { }
        }

        public override void StopHost(NetError reason, bool now)
        {
            _isConnected = false;
            _botHandshakeStarted = false;
            _peerIds.Clear();
            lock (_queueLock)
            {
                _outboundBotToHost.Clear();
            }
            _pendingCombatSyncRetries.Clear();
            _repliedReadyEnemyTurnKeys.Clear();
            _repliedActVoteKeys.Clear();
            _filteredUnknownFirstBytes.Clear();
            _filteredUnknownPacketCount = 0;
            _testReadySeq = 0;
            _turnSeq = 0;
            _hasLastEnemyTurnReadyLoc = false;
            LocalDuoHost.NotifyHostStopped(this);
        }

        public override string GetRawLobbyIdentifier()
        {
            return "local_duo_1v1";
        }

        private NetMessageBus GetMessageBus()
        {
            if (_cachedMessageBus == null && _service != null && _fieldMessageBus != null)
            {
                _cachedMessageBus = _fieldMessageBus.GetValue(_service) as NetMessageBus;
            }
            return _cachedMessageBus;
        }

        public static bool IsKnownVanillaPacketHeader(byte[] bytes, int length, out byte firstByte)
        {
            firstByte = 0;
            if (bytes == null || length <= 0 || bytes.Length < length) return false;
            firstByte = bytes[0];
            if (length < 9) return false;
            Type msgType = null;
            return MessageTypes.TryGetMessageType((int)firstByte, out msgType) && msgType != null;
        }

        private void HandleHostBytesToBot(ulong targetBotId, byte[] bytes, int length)
        {
            NetMessageBus bus = GetMessageBus();
            if (bus == null) return;

            try
            {
                byte firstByte;
                if (!IsKnownVanillaPacketHeader(bytes, length, out firstByte))
                {
                    _filteredUnknownPacketCount++;
                    if (_filteredUnknownFirstBytes.Add(firstByte) || length < 9)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][LocalDuo] Filtered non-vanilla/third-party host->bot packet: bot={0} firstByte={1} len={2} (further repeats suppressed)",
                            targetBotId, firstByte, length));
                    }
                    return;
                }

                byte[] copy = new byte[length];
                Buffer.BlockCopy(bytes, 0, copy, 0, length);

                INetMessage msg = null;
                ulong? overrideSender = null;
                if (!bus.TryDeserializeMessage(copy, out msg, out overrideSender) || msg == null)
                {
                    return;
                }
                OnHostMessageToBot(targetBotId, msg);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] HandleHostBytesToBot error: " + ex.Message);
            }
        }

        public void InjectHostMessageForTesting(INetMessage msg)
        {
            OnHostMessageToBot(BotNetId, msg);
        }

        private void OnHostMessageToBot(ulong botId, INetMessage msg)
        {
            if (msg is HeartbeatRequestMessage)
            {
                HeartbeatRequestMessage req = (HeartbeatRequestMessage)msg;
                EnqueueBotMessage(botId, new HeartbeatResponseMessage
                {
                    counter = req.counter,
                    isLoading = false
                });
                return;
            }

            if (msg is InitialGameInfoMessage)
            {
                InitialGameInfoMessage info = (InitialGameInfoMessage)msg;
                if (info.connectionFailureReason.HasValue)
                {
                    GD.PrintErr("[AiTeammate][LocalDuo] Host rejected bot join: " + info.connectionFailureReason.Value);
                    return;
                }
                if (info.sessionState == RunSessionState.InLoadedLobby)
                {
                    EnqueueBotMessage(botId, new ClientLoadJoinRequestMessage());
                    LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} received InitialGameInfoMessage(InLoadedLobby) -> sent ClientLoadJoinRequestMessage", botId));
                }
                else
                {
                    EnqueueBotJoinRequest(botId);
                }
                return;
            }

            if (msg is ClientLoadJoinResponseMessage)
            {
                EnqueueBotMessage(botId, new LobbyPlayerSetReadyMessage { ready = true });
                LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} received ClientLoadJoinResponseMessage -> set ready=true", botId));
                return;
            }

            if (msg is ClientLobbyJoinResponseMessage)
            {
                LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} received ClientLobbyJoinResponseMessage -> setting character + ready", botId));
                CharacterModel ch = GetBotCharacter(botId);
                if (ch != null)
                {
                    EnqueueBotMessage(botId, new LobbyPlayerChangedCharacterMessage
                    {
                        character = ch,
                        isRotatingDread = false
                    });
                }
                EnqueueBotMessage(botId, new LobbyPlayerSetReadyMessage { ready = true });
                return;
            }

            if (msg is SyncPlayerDataMessage)
            {
                SyncPlayerDataMessage spm = (SyncPlayerDataMessage)msg;
                if (spm.player != null && spm.player.NetId != _hostNetId) return;
                HandleCombatSyncRequest(botId);
                return;
            }

            if (msg is ActionEnqueuedMessage)
            {
                ActionEnqueuedMessage aem = (ActionEnqueuedMessage)msg;
                if (aem.playerId == _hostNetId && aem.action is NetReadyToBeginEnemyTurnAction)
                {
                    _lastEnemyTurnReadyLoc = aem.location;
                    _hasLastEnemyTurnReadyLoc = true;
                    string dedupKey = botId + ":" + BuildEnemyTurnReadyKey(aem.location);
                    if (_repliedReadyEnemyTurnKeys.Add(dedupKey))
                    {
                        EnqueueBotMessage(botId, new RequestEnqueueActionMessage
                        {
                            action = new NetReadyToBeginEnemyTurnAction(),
                            location = aem.location
                        });
                        LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} replied RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) loc={1} key={2}", botId, aem.location, dedupKey));
                    }
                }
                else if (aem.playerId == _hostNetId && aem.action is NetVoteToMoveToNextActAction)
                {
                    NetVoteToMoveToNextActAction nva = (NetVoteToMoveToNextActAction)aem.action;
                    int actIdx = nva.currentActIndex;
                    string dedupKey = botId + ":act_vote_" + actIdx;
                    if (_repliedActVoteKeys.Add(dedupKey))
                    {
                        EnqueueBotMessage(botId, new RequestEnqueueActionMessage
                        {
                            action = new NetVoteToMoveToNextActAction { currentActIndex = actIdx },
                            location = aem.location
                        });
                        LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} mirrored NetVoteToMoveToNextActAction(act={1})", botId, actIdx));
                    }
                }
                else
                {
                    string modDiagLog;
                    ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(
                        botId,
                        msg,
                        typeof(NetHostGameService).Assembly,
                        delegate(ulong targetBot, object replyObj)
                        {
                            INetMessage nm = replyObj as INetMessage;
                            if (nm != null) EnqueueBotMessage(targetBot, nm);
                        },
                        Godot.Time.GetTicksMsec() / 1000.0,
                        out modDiagLog);
                }
                return;
            }
            string unhandledDiagLog;
            ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(
                botId,
                msg,
                typeof(NetHostGameService).Assembly,
                delegate(ulong targetBot, object replyObj)
                {
                    INetMessage nm = replyObj as INetMessage;
                    if (nm != null) EnqueueBotMessage(targetBot, nm);
                },
                Godot.Time.GetTicksMsec() / 1000.0,
                out unhandledDiagLog);
        }

        public void NotifyPlayerTurnStarted()
        {
            _turnSeq++;
            _repliedReadyEnemyTurnKeys.Clear();
            _repliedActVoteKeys.Clear();
            _hasLastEnemyTurnReadyLoc = false;
        }

        public bool ForceResendEnemyTurnReadyIfPending()
        {
            if (!_hasLastEnemyTurnReadyLoc) return false;
            _repliedReadyEnemyTurnKeys.Clear();
            _repliedActVoteKeys.Clear();
            string baseKey = BuildEnemyTurnReadyKey(_lastEnemyTurnReadyLoc);
            for (int i = 0; i < _botNetIds.Count; i++)
            {
                ulong botId = _botNetIds[i];
                string dedupKey = botId + ":" + baseKey;
                _repliedReadyEnemyTurnKeys.Add(dedupKey);
                EnqueueBotMessage(botId, new RequestEnqueueActionMessage
                {
                    action = new NetReadyToBeginEnemyTurnAction(),
                    location = _lastEnemyTurnReadyLoc
                });
                LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Watchdog resent RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) bot={0} loc={1} key={2}", botId, _lastEnemyTurnReadyLoc, dedupKey));
            }
            return true;
        }

        public bool TryForceSendEnemyTurnReadyForBot(ulong botId, string reason)
        {
            if (!_isConnected || botId == 0UL || !_botNetIds.Contains(botId)) return false;
            RunLocation loc = _hasLastEnemyTurnReadyLoc ? _lastEnemyTurnReadyLoc : GetCurrentActionLocation();
            string dedupKey = botId + ":" + BuildEnemyTurnReadyKey(loc);
            _repliedReadyEnemyTurnKeys.Add(dedupKey);
            EnqueueBotMessage(botId, new RequestEnqueueActionMessage
            {
                action = new NetReadyToBeginEnemyTurnAction(),
                location = loc
            });
            BattleTraceRecorder.SafePrint(string.Format(
                "[AiTeammate][LocalDuo] Watchdog force-sent RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) bot={0} reason={1} loc={2} key={3}",
                botId, reason ?? "flush-watchdog", loc, dedupKey));
            return true;
        }

        /// <summary>
        /// #5.162 Task2: Current run location for a bot action. Act-change votes must carry the
        /// CURRENT location, never the stale _lastEnemyTurnReadyLoc from a previous enemy turn
        /// (which could be an earlier floor/act and make the vote target the wrong sync round).
        /// </summary>
        public static RunLocation GetCurrentActionLocation()
        {
            try
            {
                if (RunManager.Instance != null && RunManager.Instance.RunLocationTargetedBuffer != null)
                {
                    RunLocation cur = RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation;
                    if (cur != null) return cur;
                }
            }
            catch { }
            RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            return new RunLocation(rs != null ? rs.CurrentActIndex : 0, null, null);
        }

        public bool TryVoteActChange(int actIndex)
        {
            bool any = false;
            RunLocation loc = GetCurrentActionLocation();
            for (int i = 0; i < _botNetIds.Count; i++)
            {
                ulong botId = _botNetIds[i];
                string dedupKey = botId + ":act_vote_" + actIndex;
                if (_repliedActVoteKeys.Add(dedupKey))
                {
                    EnqueueBotMessage(botId, new RequestEnqueueActionMessage
                    {
                        action = new NetVoteToMoveToNextActAction { currentActIndex = actIndex },
                        location = loc
                    });
                    LocalDuoHost.LogInfo(string.Format("[AiTeammate][LocalDuo] Bot {0} voted NetVoteToMoveToNextActAction(act={1}) loc={2}", botId, actIndex, loc));
                    any = true;
                }
            }
            return any;
        }

        private string BuildEnemyTurnReadyKey(RunLocation loc)
        {
            try
            {
                if (LocalDuoHost.IsGodotNativeLoaded() && CombatManager.Instance != null)
                {
                    CombatState cs = CombatManager.Instance.DebugOnlyGetState();
                    if (cs != null)
                    {
                        string cid = CombatManager.Instance.CurrentCombatId.HasValue
                            ? CombatManager.Instance.CurrentCombatId.Value.ToString()
                            : "combat";
                        return cid + ":" + cs.RoundNumber + ":t" + _turnSeq + ":" + loc.ToString();
                    }
                }
            }
            catch { }
            return "seq:" + (++_testReadySeq) + ":t" + _turnSeq + ":" + loc.ToString();
        }

        private void EnqueueBotJoinRequest(ulong botId)
        {
            SerializableUnlockState unlocks = new SerializableUnlockState();
            int maxStd = 20;
            int maxBlitz = 20;
            if (LocalDuoHost.IsGodotNativeLoaded())
            {
                try
                {
                    if (SaveManager.Instance != null && SaveManager.Instance.Progress != null)
                    {
                        ProgressState prog = SaveManager.Instance.Progress;
                        unlocks = new UnlockState(prog).ToSerializable();
                        maxStd = prog.MaxMultiplayerAscension;
                        maxBlitz = prog.MaxBlitzAscension;
                    }
                    else
                    {
                        unlocks = UnlockState.all.ToSerializable();
                    }
                }
                catch
                {
                    try { unlocks = UnlockState.all.ToSerializable(); } catch { }
                }
            }

            EnqueueBotMessage(botId, new ClientLobbyJoinRequestMessage
            {
                unlockState = unlocks,
                maxStandardAscension = maxStd,
                maxBlitzAscension = maxBlitz
            });
        }

        /// <summary>
        /// #5.162 Task1: Every explicit host->bot SyncPlayerDataMessage must be answered with a
        /// fresh reply. Dedup (when needed to avoid responding twice inside one WaitForSync round)
        /// is keyed ONLY on the active sync-instance object identity via RuntimeHelpers.GetHashCode,
        /// NEVER on runState.TotalFloor — two distinct rounds (Event combat then map-node combat)
        /// can share the same TotalFloor, and floor-keyed suppression froze P2 and black-screened
        /// the room transition. Pass roundIdentity=null to force a reply (the normal host-driven path).
        /// </summary>
        public static bool ShouldReplyCombatSyncRound(object roundIdentity, object lastRoundIdentity)
        {
            if (roundIdentity == null) return true; // no identity available -> never suppress
            return !object.ReferenceEquals(roundIdentity, lastRoundIdentity);
        }

        private static double GetHostNowSec()
        {
            return _hostClock.Elapsed.TotalSeconds;
        }

        internal void ClearPendingCombatSyncRetriesForReload()
        {
            _pendingCombatSyncRetries.Clear();
        }

        public static Player ResolveBotPlayerForSync(RunState runState, ulong botId)
        {
            if (runState == null) return null;
            Player botPlayer = null;
            try { botPlayer = runState.GetPlayer(botId); } catch { botPlayer = null; }
            if (botPlayer == null && runState.Players != null)
            {
                IReadOnlyList<Player> players = runState.Players;
                for (int i = 0; i < players.Count; i++)
                {
                    Player cand = players[i];
                    if (cand != null && cand.NetId == botId)
                    {
                        botPlayer = cand;
                        break;
                    }
                }
                if (botPlayer == null && botId >= 2UL)
                {
                    int slotIdx = (int)(botId - 1UL);
                    if (slotIdx >= 0 && slotIdx < players.Count)
                    {
                        botPlayer = players[slotIdx];
                    }
                }
            }
            return botPlayer;
        }

        private static readonly FieldInfo _localCombatSyncCompletionSourceField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncCompletionSource");
        private static readonly FieldInfo _localCombatSyncDataField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncData");

        private static bool IsLocalCombatSyncWaitingForBot(ulong botNetId, CombatStateSynchronizer overrideSynchronizer)
        {
            try
            {
                CombatStateSynchronizer css = overrideSynchronizer;
                if (css == null)
                {
                    if (!LocalDuoHost.IsGodotNativeLoaded() || RunManager.Instance == null)
                    {
                        return true;
                    }
                    css = RunManager.Instance.CombatStateSynchronizer;
                    if (css == null)
                    {
                        return false;
                    }
                }
                if (_localCombatSyncCompletionSourceField != null)
                {
                    TaskCompletionSource tcs = _localCombatSyncCompletionSourceField.GetValue(css) as TaskCompletionSource;
                    if (tcs == null || tcs.Task.IsCompleted)
                    {
                        return false;
                    }
                }
                if (_localCombatSyncDataField != null)
                {
                    IDictionary syncData = _localCombatSyncDataField.GetValue(css) as IDictionary;
                    if (syncData != null && syncData.Contains(botNetId))
                    {
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] IsLocalCombatSyncWaitingForBot error: " + ex.Message);
                return false;
            }
        }

        public void DrainPendingCombatSyncRetries(
            double nowSec,
            RunState overrideRunState = null,
            CombatStateSynchronizer overrideSynchronizer = null)
        {
            if (_pendingCombatSyncRetries.Count == 0) return;
            if (!_isConnected)
            {
                _pendingCombatSyncRetries.Clear();
                return;
            }
            try
            {
                List<ulong> expiredBotIds;
                List<ulong> staleRunGenBotIds;
                int currentRunGen = ReloadGenerationWatchdog5_262.RunGen;
                int currentRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
                List<PendingCombatSyncRetryItem> due = _pendingCombatSyncRetries.CollectDueAndPrune(
                    nowSec, currentRunGen, out expiredBotIds, out staleRunGenBotIds);
                for (int i = 0; i < expiredBotIds.Count; i++)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][LocalDuo] Warning: SyncPlayerDataMessage retry timed out after 15.0s for Bot {0}",
                        expiredBotIds[i]));
                }
                if (due.Count == 0) return;

                RunState runState = overrideRunState ?? (RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null);
                for (int i = 0; i < due.Count; i++)
                {
                    PendingCombatSyncRetryItem item = due[i];
                    if (item.CapturedRoomGen != currentRoomGen)
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    if (!IsLocalCombatSyncWaitingForBot(item.BotNetId, overrideSynchronizer))
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    if (runState == null) continue;
                    Player botPlayer = ResolveBotPlayerForSync(runState, item.BotNetId);
                    if (botPlayer == null) continue;
                    if (!ShouldReplyCombatSyncRound(null, null)) continue;
                    _pendingCombatSyncRetries.Remove(item.BotNetId);
                    EnqueueBotMessage(item.BotNetId, new SyncPlayerDataMessage
                    {
                        player = botPlayer.ToSerializable()
                    });
                    int safeFloor = 0;
                    try { safeFloor = runState.TotalFloor; }
                    catch (Exception floorEx)
                    {
                        BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] TotalFloor read error: " + floorEx.Message);
                    }
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][LocalDuo] Bot {0} replied SyncPlayerDataMessage (retry #{1}) for floor={2}",
                        item.BotNetId, item.AttemptCount, safeFloor));
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] DrainPendingCombatSyncRetries error: " + ex.Message);
            }
        }

        private void HandleCombatSyncRequest(ulong botId)
        {
            try
            {
                RunState runState = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                Player botPlayer = ResolveBotPlayerForSync(runState, botId);
                if (runState == null || botPlayer == null)
                {
                    double nowSec = GetHostNowSec();
                    int runGen = ReloadGenerationWatchdog5_262.RunGen;
                    int roomGen = ReloadGenerationWatchdog5_262.RoomGen;
                    bool alreadyPending = _pendingCombatSyncRetries.HasPending(botId);
                    _pendingCombatSyncRetries.EnqueueOrKeep(botId, runGen, roomGen, nowSec);
                    if (!alreadyPending)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][LocalDuo] Queued delayed SyncPlayerDataMessage retry for Bot {0} (runStateNull={1}, runGen={2}, roomGen={3})",
                            botId, runState == null ? 1 : 0, runGen, roomGen));
                    }
                    return;
                }

                _pendingCombatSyncRetries.Remove(botId);
                if (!ShouldReplyCombatSyncRound(null, null)) return;

                EnqueueBotMessage(botId, new SyncPlayerDataMessage
                {
                    player = botPlayer.ToSerializable()
                });
                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][LocalDuo] Bot {0} replied SyncPlayerDataMessage for floor={1}", botId, runState.TotalFloor));
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] HandleCombatSyncRequest error: " + ex);
            }
        }
    }

    internal sealed class LocalDuoTickerNode : Node
    {
        public override void _Process(double delta)
        {
            LocalDuoHost.Tick();
        }
    }

    /// <summary>
    /// Directive #5.236 Task 1.1: Per-(botNetId, round) replan budget before permitting EndPlayerTurnAction
    /// when a bot still has energy >= 1 and a playable non-status/non-curse card in hand.
    /// Hard cap of MaxReplanPerRound = 2 prevents infinite replan loops.
    /// </summary>
    public static class EndTurnReplanGuard5_236
    {
        public const int MaxReplanPerRound = 2;
        private static readonly object _sync = new object();
        private static readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);

        public static string MakeKey(ulong botNetId, int round)
        {
            return botNetId.ToString() + ":" + round.ToString();
        }

        public static int GetCount(ulong botNetId, int round)
        {
            lock (_sync)
            {
                int count;
                return _counts.TryGetValue(MakeKey(botNetId, round), out count) ? count : 0;
            }
        }

        public static bool TryConsume(ulong botNetId, int round)
        {
            string key = MakeKey(botNetId, round);
            lock (_sync)
            {
                int count;
                _counts.TryGetValue(key, out count);
                if (count >= MaxReplanPerRound) return false;
                _counts[key] = count + 1;
                return true;
            }
        }

        public static void Reset()
        {
            lock (_sync)
            {
                _counts.Clear();
            }
        }
    }

    /// <summary>
    /// Orchestrates Clean-Room Local Duo hosting:
    /// - UI entry injection on NMultiplayerSubmenu & P2 character cycle on NCharacterSelectScreen
    /// - Lobby startup via NetHostGameService.StartTestHost + LocalLoopbackTestNetHost
    /// - P2 Event / MapVote / Rewards / PlayerChoice / ActionQueue anti-stall bridges
    /// </summary>
    public static class LocalDuoHost
    {
        public const ulong DefaultHostNetId = 1UL;
        public const ulong DefaultBotNetId = 2UL;

        private static readonly object _stateResetLock = new object();
        private static LocalLoopbackTestNetHost _activeHost;
        private static NetHostGameService _activeService;
        private static StartRunLobby _activeLobby;
        private static ulong _currentSenderId = DefaultHostNetId;
        private static bool _hooksInstalled;
        private static bool _tickerAttached;
        private static CharacterModel _selectedBotCharacter;
        private static readonly Dictionary<ulong, CharacterModel> _selectedBotCharacters = new Dictionary<ulong, CharacterModel>();
        private static NSubmenuButton _localDuoButton;
        private static readonly Dictionary<ulong, Button> _botCharCycleButtons = new Dictionary<ulong, Button>();
        private static readonly HashSet<int> _resolvedChoiceIds = new HashSet<int>();
        private static readonly HashSet<string> _resolvedChoiceKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<int> _handledRewardsSetIds = new HashSet<int>();
        private static Func<Task> _cachedEnemyTurnAction;
        private static int _cachedEnemyTurnRound = -1;
        private static int _autoTestStage;
        private static double _autoTestNextActionAt;
        private static bool _saveLoadTriggered;

        private static readonly Action TickDelegate = new Action(Tick);

        private static long _endTurnPhaseOneWaitStartTicks;
        private static long _endTurnPhaseOneLastResendTicks;
        private static long _endTurnPhaseOneFlushWaitStartTicks;
        private static int _endTurnPhaseOneFlushTrackedRound = -1;
        private static readonly Dictionary<ulong, long> _endTurnPhaseOneFlushLastResendByBot = new Dictionary<ulong, long>();
        private static readonly Dictionary<ulong, int> _endTurnPhaseOneFlushResendCountByBot = new Dictionary<ulong, int>();
        private static readonly List<Player> _reusableFlushMissingBotsBuf = new List<Player>(4);
        private static readonly FieldInfo _fieldCmTurnState = typeof(CombatManager).GetField("_turnState", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly PropertyInfo _propTsPlayersReadyToBeginEnemyTurn =
            typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState") != null
                ? typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState").GetProperty("PlayersReadyToBeginEnemyTurn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                : null;
        private const long EndTurnPhaseOneFlushThresholdMs = 3500L;
        private const int EndTurnPhaseOneFlushMaxRetriesPerBotPerRound = 2;

        private static void ResetEndTurnPhaseOneFlushWatchdogState()
        {
            _endTurnPhaseOneFlushWaitStartTicks = 0;
            _endTurnPhaseOneFlushTrackedRound = -1;
            _endTurnPhaseOneFlushLastResendByBot.Clear();
            _endTurnPhaseOneFlushResendCountByBot.Clear();
        }

        private static HashSet<Player> TryGetPlayersReadyToBeginEnemyTurn(CombatManager cm)
        {
            if (cm == null || _fieldCmTurnState == null || _propTsPlayersReadyToBeginEnemyTurn == null) return null;
            try
            {
                object turnState = _fieldCmTurnState.GetValue(cm);
                if (turnState == null) return null;
                return _propTsPlayersReadyToBeginEnemyTurn.GetValue(turnState, null) as HashSet<Player>;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Watchdog] TryGetPlayersReadyToBeginEnemyTurn failed: " + ex.Message);
                return null;
            }
        }

        public static void NotifyPlayerTurnStarted()
        {
            _endTurnPhaseOneWaitStartTicks = 0;
            ResetEndTurnPhaseOneFlushWatchdogState();
            ResetAllP2EndTurnBackoffForNewRound();
            if (_activeHost != null)
            {
                _activeHost.NotifyPlayerTurnStarted();
            }
            HybridMultiplayerHostBridge.NotifyPlayerTurnStarted();
        }

        public static bool ShouldTriggerEndTurnPhaseOneWatchdog(bool inPhaseOne, bool allHumansReady, bool anyBotUnready, int livingHumanCount)
        {
            return inPhaseOne && allHumansReady && (anyBotUnready || livingHumanCount == 0);
        }

        public static bool ShouldTriggerEndTurnPhaseOneFlushWatchdog(bool inPhaseOneFlush, bool allHumansReadyForEnemyTurn, bool anyBotMissingEnemyTurnReady, int livingHumanCount)
        {
            return inPhaseOneFlush && allHumansReadyForEnemyTurn && (anyBotMissingEnemyTurnReady || livingHumanCount == 0);
        }

        public static bool ResolveHoldKillNow(bool holdKillEnabled, int livingHumanCount)
        {
            return holdKillEnabled && livingHumanCount > 0;
        }

        private static void CheckEndTurnPhaseOneWatchdog()
        {
            if (HeadlessClimbRuntime.IsHeadlessActive) return;
            TurnCoordinator.WatchdogCheckPotionInFlight();
            if ((!IsLocalDuoHostActive || _activeHost == null || !_activeHost.IsConnected) && !HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
            if (!IsGodotNativeLoaded()) return;
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding)
                {
                    _endTurnPhaseOneWaitStartTicks = 0;
                    _endTurnPhaseOneFlushWaitStartTicks = 0;
                    return;
                }
                CombatState cs = cm.DebugOnlyGetState();
                if (cs == null || cs.CurrentSide != CombatSide.Player || cs.Players == null || cs.Players.Count < 2)
                {
                    _endTurnPhaseOneWaitStartTicks = 0;
                    _endTurnPhaseOneFlushWaitStartTicks = 0;
                    return;
                }
                MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState syncState =
                    (RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null)
                        ? RunManager.Instance.ActionQueueSynchronizer.CombatState
                        : MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat;
                bool inPhaseOne = cm.EndingPlayerTurnPhaseOne ||
                    syncState == MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.EndTurnPhaseOne;
                bool inPhaseOneFlush =
                    syncState == MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.EndTurnPhaseOneFlush;
                if (!inPhaseOne && !inPhaseOneFlush)
                {
                    _endTurnPhaseOneWaitStartTicks = 0;
                    _endTurnPhaseOneFlushWaitStartTicks = 0;
                    return;
                }

                if (_endTurnPhaseOneFlushTrackedRound != cs.RoundNumber)
                {
                    _endTurnPhaseOneFlushTrackedRound = cs.RoundNumber;
                    _endTurnPhaseOneFlushLastResendByBot.Clear();
                    _endTurnPhaseOneFlushResendCountByBot.Clear();
                }

                var livingHumans = LocalSquadManager5_209.FillLivingHumanPlayers(cs, _reusableLivingHumansBuf);
                bool allHumansReady = true;
                for (int hi = 0; hi < livingHumans.Count; hi++)
                {
                    if (!cm.IsPlayerReadyToEndTurn(livingHumans[hi]))
                    {
                        allHumansReady = false;
                        break;
                    }
                }

                if (inPhaseOneFlush)
                {
                    _endTurnPhaseOneWaitStartTicks = 0;
                    HashSet<Player> readyForEnemyTurn = TryGetPlayersReadyToBeginEnemyTurn(cm);
                    bool allHumansReadyForEnemyTurn = allHumansReady;
                    if (allHumansReadyForEnemyTurn && readyForEnemyTurn != null)
                    {
                        for (int hi = 0; hi < livingHumans.Count; hi++)
                        {
                            if (!readyForEnemyTurn.Contains(livingHumans[hi]))
                            {
                                allHumansReadyForEnemyTurn = false;
                                break;
                            }
                        }
                    }

                    _reusableFlushMissingBotsBuf.Clear();
                    for (int bi = 0; bi < cs.Players.Count; bi++)
                    {
                        Player bp = cs.Players[bi];
                        if (bp == null || !LocalSquadManager5_209.IsAiBot(bp) || bp.Creature == null || !bp.Creature.IsAlive) continue;
                        bool hasEnemyTurnVote = readyForEnemyTurn != null
                            ? readyForEnemyTurn.Contains(bp)
                            : cm.IsPlayerReadyToEndTurn(bp);
                        if (!hasEnemyTurnVote)
                        {
                            _reusableFlushMissingBotsBuf.Add(bp);
                        }
                    }

                    if (ShouldTriggerEndTurnPhaseOneFlushWatchdog(inPhaseOneFlush, allHumansReadyForEnemyTurn, _reusableFlushMissingBotsBuf.Count > 0, livingHumans.Count))
                    {
                        long nowTicks = (long)Time.GetTicksMsec();
                        if (_endTurnPhaseOneFlushWaitStartTicks == 0)
                        {
                            _endTurnPhaseOneFlushWaitStartTicks = nowTicks;
                        }
                        else if (nowTicks - _endTurnPhaseOneFlushWaitStartTicks >= EndTurnPhaseOneFlushThresholdMs)
                        {
                            for (int mi = 0; mi < _reusableFlushMissingBotsBuf.Count; mi++)
                            {
                                Player missingBot = _reusableFlushMissingBotsBuf[mi];
                                ulong botId = missingBot.NetId;
                                int sentCount = 0;
                                _endTurnPhaseOneFlushResendCountByBot.TryGetValue(botId, out sentCount);
                                if (sentCount >= EndTurnPhaseOneFlushMaxRetriesPerBotPerRound) continue;
                                long lastSent = 0L;
                                _endTurnPhaseOneFlushLastResendByBot.TryGetValue(botId, out lastSent);
                                if (lastSent > 0L && nowTicks - lastSent < EndTurnPhaseOneFlushThresholdMs) continue;

                                _endTurnPhaseOneFlushLastResendByBot[botId] = nowTicks;
                                _endTurnPhaseOneFlushResendCountByBot[botId] = sentCount + 1;
                                BattleTraceRecorder.SafePrint(string.Format(
                                    "[AiTeammate][Watchdog] endturn-phase1-flush-rescue round={0} bot={1} waitMs={2} attempt={3}",
                                    cs.RoundNumber, botId, nowTicks - _endTurnPhaseOneFlushWaitStartTicks, sentCount + 1));
                                if (_activeHost != null && _activeHost.IsConnected)
                                {
                                    _activeHost.TryForceSendEnemyTurnReadyForBot(botId, "endturn-phase1-flush-watchdog");
                                }
                                else if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                                {
                                    HybridMultiplayerHostBridge.TryForceSendEnemyTurnReadyForBot(botId, "endturn-phase1-flush-watchdog");
                                }
                            }
                        }
                    }
                    else
                    {
                        _endTurnPhaseOneFlushWaitStartTicks = 0;
                    }
                    return;
                }

                _endTurnPhaseOneFlushWaitStartTicks = 0;
                bool anyBotUnready = false;
                for (int bi = 0; bi < cs.Players.Count; bi++)
                {
                    Player bp = cs.Players[bi];
                    if (bp != null && LocalSquadManager5_209.IsAiBot(bp) && bp.Creature != null && bp.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(bp))
                    {
                        anyBotUnready = true;
                        break;
                    }
                }
                if (ShouldTriggerEndTurnPhaseOneWatchdog(inPhaseOne, allHumansReady, anyBotUnready, livingHumans.Count) && !TurnCoordinator.IsPlayer2ActionInFlight())
                {
                    long nowTicks = (long)Time.GetTicksMsec();
                    if (_endTurnPhaseOneWaitStartTicks == 0) _endTurnPhaseOneWaitStartTicks = nowTicks;
                    else if (nowTicks - _endTurnPhaseOneWaitStartTicks >= 1500 && nowTicks - _endTurnPhaseOneLastResendTicks >= 1500)
                    {
                        _endTurnPhaseOneLastResendTicks = nowTicks;
                        if (_activeHost != null && _activeHost.IsConnected)
                        {
                            _activeHost.ForceResendEnemyTurnReadyIfPending();
                        }
                        else if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            HybridMultiplayerHostBridge.ForceResendEnemyTurnReadyIfPending();
                        }
                    }
                }
                else
                {
                    _endTurnPhaseOneWaitStartTicks = 0;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Watchdog] CheckEndTurnPhaseOneWatchdog error: " + ex.Message);
            }
        }

        private static double _lastRenderedTreasurePollAt = 0.0;

        /// <summary>
        /// Directive #5.237 Task 1.1: Rendered human-duo fallback poll (every 0.5s) while in TreasureRoom
        /// with an open relic collection, ensuring P2/bot relic votes never rely solely on BeginRelicPicking.
        /// </summary>
        private static int _treasureDiagFloor = -1;
        private static int _treasureDiagRound = -1;
        private static double _treasureStallSinceSec = -1.0;
        private static double _lastTreasureDiagLogAtSec = -1.0;
        private static volatile bool _treasureRescueVisible = false;
        private static string _lastTreasureVoteMode = "none";
        private static string _lastTreasureVoteErr = "none";

        public static void RecordTreasureVoteDiag(string mode, string err)
        {
            if (!string.IsNullOrEmpty(mode)) _lastTreasureVoteMode = mode;
            if (!string.IsNullOrEmpty(err)) _lastTreasureVoteErr = err;
            else if (!string.IsNullOrEmpty(mode) && mode != "bot-exception" && mode != "outer-exception") _lastTreasureVoteErr = "none";
        }

        public static bool CanShowTreasureRescueUi()
        {
            return _treasureRescueVisible
                && !ObserverMode.IsObserverOnlyActive()
                && !ObserverMode.IsVanillaSingleplayerSilent();
        }

        private static void ResetTreasureDiagTracking()
        {
            _treasureDiagFloor = -1;
            _treasureDiagRound = -1;
            _treasureStallSinceSec = -1.0;
            _treasureRescueVisible = false;
        }

        public static bool TryTriggerManualTreasureRescue(out string summary)
        {
            summary = "not-in-treasure-room";
            try
            {
                if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
                {
                    summary = "observer-or-vanilla1p";
                    return false;
                }
                if (RunManager.Instance == null)
                {
                    summary = "no-run-manager";
                    return false;
                }
                var treasSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
                if (treasSync == null)
                {
                    summary = "no-sync";
                    return false;
                }
                int votedCount;
                bool ok = FlowPatches.TreasureRoomRelicProbePatch.ForcePickAllUnvotedTreasureRelics(treasSync, out votedCount, out summary);
                GD.Print(string.Format("[AiTeammate][TreasureDiag] manual-rescue ok={0} voted={1} summary={2}", ok ? 1 : 0, votedCount, summary ?? "none"));
                if (ok)
                {
                    _treasureRescueVisible = false;
                    _treasureStallSinceSec = -1.0;
                }
                return ok;
            }
            catch (Exception ex)
            {
                summary = ex.GetType().Name + ":" + ex.Message;
                RecordTreasureVoteDiag("manual-rescue-ex", summary);
                GD.PrintErr("[AiTeammate][TreasureDiag] manual-rescue exception: " + ex);
                return false;
            }
        }

        private static void PollRenderedTreasureRoomRelicPick(double now)
        {
            if ((now - _lastRenderedTreasurePollAt) < FlowPatches.TreasureVoteRetryPolicy5_237.RenderedPollIntervalSeconds) return;
            try
            {
                if (RunManager.Instance == null || !RunManager.Instance.IsInProgress)
                {
                    ResetTreasureDiagTracking();
                    return;
                }
                RunState rs = RunManager.Instance.DebugOnlyGetState();
                if (rs == null || !(rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.TreasureRoom))
                {
                    ResetTreasureDiagTracking();
                    return;
                }
                bool obsActive = ObserverMode.IsObserverOnlyActive();
                bool vanilla1p = ObserverMode.IsVanillaSingleplayerSilent();
                if (obsActive || vanilla1p)
                {
                    ResetTreasureDiagTracking();
                    return;
                }
                var treasSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
                if (treasSync == null || treasSync.CurrentRelics == null || treasSync.CurrentRelics.Count == 0)
                {
                    ResetTreasureDiagTracking();
                    return;
                }

                int curFloor = rs.TotalFloor;
                int curRound = 0;
                try
                {
                    Type syncType = treasSync.GetType();
                    if (_cachedTreasureSyncType != syncType)
                    {
                        _cachedTreasureCurrentRoundField = AccessTools.Field(syncType, "_currentRound");
                        _cachedTreasureSyncType = syncType;
                    }
                    FieldInfo fRound = _cachedTreasureCurrentRoundField;
                    if (fRound != null)
                    {
                        object rv = fRound.GetValue(treasSync);
                        if (rv is int) curRound = (int)rv;
                    }
                }
                catch (Exception exRound)
                {
                    if (!_loggedTreasureRoundReadErr)
                    {
                        _loggedTreasureRoundReadErr = true;
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Treasure] _currentRound read failed: " + exRound.Message);
                    }
                }

                var bots = LocalSquadManager5_209.GetManagedBotPlayers(rs);
                if (bots.Count == 0 && rs.Players != null && LocalDuoHost.IsLocalDuoHostActive)
                {
                    for (int pi = 0; pi < rs.Players.Count; pi++)
                    {
                        Player rp = rs.Players[pi];
                        if (rp != null && LocalSquadManager5_209.IsAiBotNetId(rp.NetId)) bots.Add(rp);
                    }
                }
                if (bots.Count == 0)
                {
                    ResetTreasureDiagTracking();
                    return;
                }

                bool anyBotUnvoted = false;
                List<string> botDiagParts = new List<string>(bots.Count);
                for (int bi = 0; bi < bots.Count; bi++)
                {
                    Player b = bots[bi];
                    if (b == null) continue;
                    bool voted = false;
                    try
                    {
                        var vote = treasSync.GetPlayerVote(b);
                        voted = vote.voteReceived;
                    }
                    catch { voted = false; }
                    if (!voted) anyBotUnvoted = true;
                    int att = FlowPatches.TreasureVoteRetryPolicy5_237.GetAttemptCountForDiag(b.NetId);
                    botDiagParts.Add(string.Format("P{0}:{1}(att={2})", b.NetId, voted ? 1 : 0, att));
                }

                if (!anyBotUnvoted)
                {
                    ResetTreasureDiagTracking();
                    return;
                }

                var treasRoom = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom>();
                bool hasRoomNode = treasRoom != null && GodotObject.IsInstanceValid(treasRoom);
                bool isRelicOpen = false;
                bool relicColVisible = false;
                if (hasRoomNode)
                {
                    FieldInfo fOpen = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_isRelicCollectionOpen");
                    isRelicOpen = fOpen != null && (bool)fOpen.GetValue(treasRoom);
                    FieldInfo fCol = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_relicCollection");
                    Control relicCol = (fCol != null) ? (fCol.GetValue(treasRoom) as Control) : null;
                    relicColVisible = relicCol != null && GodotObject.IsInstanceValid(relicCol) && relicCol.Visible;
                }

                bool collectionVisible = isRelicOpen || relicColVisible;
                string stepTag = !hasRoomNode ? "no-room-node" : (!collectionVisible ? "chest-not-open" : "poll-vote");

                if (collectionVisible)
                {
                    if (_treasureDiagFloor != curFloor || _treasureDiagRound != curRound || _treasureStallSinceSec < 0.0)
                    {
                        _treasureDiagFloor = curFloor;
                        _treasureDiagRound = curRound;
                        _treasureStallSinceSec = now;
                        _treasureRescueVisible = false;
                    }
                    else if ((now - _treasureStallSinceSec) >= 3.0)
                    {
                        _treasureRescueVisible = true;
                    }
                }
                else
                {
                    _treasureRescueVisible = false;
                }

                bool hostActive = _activeHost != null && _activeHost.IsConnected;
                if (collectionVisible && FlowPatches.TreasureVoteRetryPolicy5_237.ShouldPollRenderedTreasureRoom(
                    true, false, true, true, anyBotUnvoted, now, _lastRenderedTreasurePollAt))
                {
                    _lastRenderedTreasurePollAt = now;
                    FlowPatches.TreasureRoomRelicProbePatch.CheckAndPickP2TreasureRelic(treasSync, null);
                }

                if (_treasureStallSinceSec >= 0.0 && (now - _treasureStallSinceSec) >= 3.0
                    && (_lastTreasureDiagLogAtSec < 0.0 || (now - _lastTreasureDiagLogAtSec) >= 3.0))
                {
                    _lastTreasureDiagLogAtSec = now;
                    string p1VoteStr = "none";
                    try
                    {
                        Player p1 = FlowCoordinator.GetPlayer1();
                        if (p1 != null)
                        {
                            var pv = treasSync.GetPlayerVote(p1);
                            p1VoteStr = string.Format("{0}(idx={1})", pv.voteReceived ? 1 : 0, pv.index.HasValue ? pv.index.Value.ToString() : "null");
                        }
                    }
                    catch { p1VoteStr = "err"; }
                    GD.Print(string.Format(
                        "[AiTeammate][TreasureDiag] floor={0} round={1} step={2} hostActive={3} obs={4} open={5} colVis={6} relics={7} p1Vote={8} bots=[{9}] lastMode={10} lastErr={11}",
                        curFloor, curRound, stepTag, hostActive ? 1 : 0, obsActive ? 1 : 0,
                        isRelicOpen ? 1 : 0, relicColVisible ? 1 : 0, treasSync.CurrentRelics.Count,
                        p1VoteStr, string.Join(",", botDiagParts.ToArray()),
                        _lastTreasureVoteMode ?? "none", _lastTreasureVoteErr ?? "none"));
                }
            }
            catch (Exception exPoll)
            {
                string errText = exPoll.GetType().Name + ": " + exPoll.Message;
                _lastTreasureVoteErr = errText;
                if (_lastTreasureDiagLogAtSec < 0.0 || (now - _lastTreasureDiagLogAtSec) >= 3.0)
                {
                    _lastTreasureDiagLogAtSec = now;
                    GD.PrintErr("[AiTeammate][TreasureDiag] poll-exception: " + errText);
                }
            }
        }

        private static int _perFrameSearchCount = 0;

        public static void ResetPerFrameSearchQuota()
        {
            _perFrameSearchCount = 0;
        }

        public static bool TryConsumePerFrameSearchQuota()
        {
            if (HeadlessClimbRuntime.IsHeadlessActive || IsDualAiTestEnv())
            {
                return true;
            }
            if (_perFrameSearchCount >= 1)
            {
                return false;
            }
            _perFrameSearchCount++;
            return true;
        }

        /// <summary>
        /// #5.297 Task 3 lane B: bot egress for LOCAL LOOPBACK rooms.
        /// The hybrid virtual-peer pump is never flushed while a loopback host is active:
        /// HybridRoomRoster.HasHybridRealMultiplayerBots() returns false when IsLocalDuoHostActive
        /// (HybridMultiplayerHostBridge.cs:303), so TickFrame early-returns before
        /// FlushPendingBotMessages (HybridMultiplayerHostBridge.cs:2315-2318), and the observer-only
        /// rescue pump explicitly excludes local duo (LocalDuoHost.cs:1362). Loopback bots therefore
        /// must egress through _activeHost and be drained here, otherwise an emergency
        /// RestSiteSkippedMessage would be enqueued and never delivered (black screen stays).
        /// Non-loopback (singleplayer / client) returns false with zero side effects.
        /// </summary>
        public static bool EnqueueAndFlushLoopbackBotMessage(ulong botNetId, INetMessage message)
        {
            if (message == null)
            {
                return false;
            }
            if (!IsLocalDuoHostActive)
            {
                return false;
            }
            LocalLoopbackTestNetHost host = _activeHost;
            if (host == null)
            {
                // Save/load and act transitions can reset the static field while the loopback
                // service is still the live one; recover it so the emergency skip never dead-ends.
                try
                {
                    NetHostGameService svc = RunManager.Instance != null ? (RunManager.Instance.NetService as NetHostGameService) : null;
                    if (svc != null && svc.IsConnected && svc.NetHost is LocalLoopbackTestNetHost)
                    {
                        host = (LocalLoopbackTestNetHost)svc.NetHost;
                    }
                }
                catch { }
            }
            if (host == null || !host.IsConnected)
            {
                return false;
            }
            try
            {
                host.EnqueueBotMessage(botNetId, message);
                host.DrainBotOutbound();
                return true;
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] loopback bot egress failed for " + message.GetType().Name + ": " + ex);
                return false;
            }
        }

        public static void Tick()
        {
            long perfTickStart = PerfDiagTracker.BeginTimestamp();
            try
            {
                TickInner();
            }
            finally
            {
                PerfDiagTracker.RecordTick(perfTickStart);
            }
        }

        private static void TickInner()
        {
            ResetPerFrameSearchQuota();
            try { ReloadGenerationWatchdog5_262.TickObserveLive(); } catch { }
            if (SimWorkerServer.IsRunning)
            {
                try { SimWorkerServer.ProcessMainThreadQueue(); } catch { }
            }
            // #5.187: headless batch supervisor (stall watchdog + run budget + clean exit).
            // No-op unless HeadlessClimbRuntime.IsHeadlessActive, so rendered play is untouched.
            try { HeadlessClimbRuntime.Tick(HeadlessClimbRuntime.NowSeconds()); } catch { }
            // #5.176: pure observer mode = zero AI/automation intrusion. Trace hooks stay read-only.
            if (AiTeammate.ObserverMode.IsObserverOnlyActive())
            {
                ResetTreasureDiagTracking();
                try { AiTeammateUiToggleOverlay.TickLiveUiSync(); } catch { }
                // Directive v1.2.0-M2.1 (B5): Even if ObserverMode is transiently true, never starve hybrid virtual bot packet pump.
                if (HybridRoomRoster.GetRegisteredBotCount() > 0 && !LocalDuoHost.IsLocalDuoHostActive && !ObserverMode.ObserverOnlyModeRaw)
                {
                    double transientNowSec = 0.0;
                    try { transientNowSec = Time.GetTicksMsec() / 1000.0; } catch { }
                    if (transientNowSec <= 0.0)
                    {
                        transientNowSec = (double)System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                    }
                    try { HybridVirtualPeerPump.FlushPendingBotMessages(16); } catch { }
                    try { HybridMultiplayerHostBridge.TickPendingLobbyBotProfiles(true); } catch { }
                    try { HybridVirtualPeerPump.FlushPendingBotMessages(16); } catch { }
                    try { HybridMultiplayerHostBridge.TryDrainPendingCombatSyncRetries(transientNowSec); } catch { }
                }
                return;
            }
            TickLocalRoomRestartSl();
            double tickNowSec = 0.0;
            try { tickNowSec = Time.GetTicksMsec() / 1000.0; } catch { }
            if (tickNowSec > 0.0)
            {
                PollRenderedTreasureRoomRelicPick(tickNowSec);
            }
            try { AiTeammateUiToggleOverlay.TickLiveUiSync(); } catch { }
            HybridMultiplayerHostBridge.TickFrame(tickNowSec);
            if (_activeHost != null && _activeHost.IsConnected)
            {
                double nowSec = tickNowSec > 0.0 ? tickNowSec : (Time.GetTicksMsec() / 1000.0);
                _activeHost.DrainBotOutbound();
                if (_activeService != null)
                {
                    try { _activeService.Update(); } catch { }
                }
                if (!HeadlessClimbRuntime.IsHeadlessActive) CheckEndTurnPhaseOneWatchdog();
                if (!HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active)
                {
                    ModCompatModalAndVoteGuard.TickObserveUi(nowSec);
                }
                // #5.214: In normal rendered play (human P1, non-AutoClimb), drive Bot 2 -> Bot 3 -> Bot 4
                // via the multi-bot serial engine TickP2NativeCombat regardless of useNativeCombatEngine.
                if (!HeadlessClimbRuntime.IsHeadlessActive && !ObserverMode.IsObserverOnlyActive() && ManualBotPotionCommand5_330.HasPendingUndoThrowSequence())
                {
                    ManualBotPotionCommand5_330.TickPendingUndoThrowSequence();
                }
                if (!IsAutoClimbP1Active && TurnCoordinator.ShouldUseMultiBotSerialEngine())
                {
                    try { TickP2NativeCombat(nowSec); } catch { }
                }
            }
            if (IsDualAiTestEnv())
            {
                TickAutoTestDriver();
            }
        }

        public static void TickHybridManagedBots(double nowSec)
        {
            if (ObserverMode.IsObserverOnlyActive()) return;
            CheckEndTurnPhaseOneWatchdog();
            if (!HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active)
            {
                ModCompatModalAndVoteGuard.TickObserveUi(nowSec);
            }
            if (!HeadlessClimbRuntime.IsHeadlessActive && ManualBotPotionCommand5_330.HasPendingUndoThrowSequence())
            {
                ManualBotPotionCommand5_330.TickPendingUndoThrowSequence();
            }
            if (!IsAutoClimbP1Active && TurnCoordinator.ShouldUseMultiBotSerialEngine())
            {
                try { TickP2NativeCombat(nowSec); } catch { }
            }
        }

        private static bool _autoTestStage2Randomized = false;

        public static bool IsAutoClimbP1Active
        {
            get
            {
                if (AiTeammate.ObserverMode.IsObserverOnlyActive()) return false;
                return _autoTestStage >= 3 && IsDualAiTestEnv();
            }
        }
        private static bool _autoTestHasEnteredRun = false;
        private static bool _curriculumNeedsReinject = true;
        private static bool _headlessRunAnnounced = false;

        /// <summary>#5.187 & #5.259: victory detection for the headless batch record (RunHistory.Win + RunManager fallback).</summary>
        private static bool ReadRunHistoryWin(object gameOverScreen)
        {
            try
            {
                if (gameOverScreen != null)
                {
                    System.Reflection.FieldInfo f = AccessTools.Field(gameOverScreen.GetType(), "_history");
                    object hist = f != null ? f.GetValue(gameOverScreen) : null;
                    if (hist != null)
                    {
                        System.Reflection.PropertyInfo p = hist.GetType().GetProperty("Win");
                        if (p != null && p.PropertyType == typeof(bool) && (bool)p.GetValue(hist, null)) return true;
                    }
                }
                var rm = RunManager.Instance;
                if (rm != null)
                {
                    if (rm.WinTime > 0) return true;
                    if (rm.History != null && rm.History.Win) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>#5.187: character id of a run slot, used for the headless_runs.jsonl record.</summary>
        private static string HeadlessCharName(int slot)
        {
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null && rs.Players != null && slot >= 0 && slot < rs.Players.Count)
                {
                    Player pl = rs.Players[slot];
                    if (pl != null && pl.Character != null && pl.Character.Id != null && !string.IsNullOrEmpty(pl.Character.Id.Entry))
                    {
                        return pl.Character.Id.Entry;
                    }
                }
            }
            catch { }
            return "?";
        }

        /// <summary>#5.187: current act index / floor for the JSONL record (1-based floor).</summary>
        private static void HeadlessRunPosition(out int act, out int floor)
        {
            act = 0;
            floor = 0;
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    act = rs.CurrentActIndex;
                    floor = rs.TotalFloor;
                }
            }
            catch { }
        }

        /// <summary>#5.187: team HP total from the live run state (used for avg_hp_loss).</summary>
        private static int HeadlessTeamHp()
        {
            int sum = 0;
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null && rs.Players != null)
                {
                    for (int i = 0; i < rs.Players.Count; i++)
                    {
                        Player pl = rs.Players[i];
                        if (pl != null && pl.Creature != null) sum += Math.Max(0, pl.Creature.CurrentHp);
                    }
                }
            }
            catch { }
            return sum;
        }

        /// <summary>#5.187: one-line live context for the stall log.</summary>
        public static string HeadlessContext()
        {
            try
            {
                int act, floor;
                HeadlessRunPosition(out act, out floor);
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                string room = rs != null && rs.CurrentRoom != null ? rs.CurrentRoom.GetType().Name : "none";
                string screen = "none";
                try
                {
                    var mapScrCtx = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                    if (mapScrCtx != null && GodotObject.IsInstanceValid(mapScrCtx) && mapScrCtx.IsOpen) screen = "NMapScreen";
                    else if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress) screen = "combat";
                }
                catch { }
                return string.Format("act={0} floor={1} room={2} screen={3} teamHp={4}", act, floor, room, screen, HeadlessTeamHp());
            }
            catch { return "ctx-unavailable"; }
        }
        private static int _lastShopFloorVisited = -1;
        private static long _shopProceedWaitStartTicks = 0;

        // #5.137: async shop purchase tracking. MerchantCardRemovalEntry.OnTryPurchaseUnsynchronized only
        // completes after NDeckCardSelectScreen is confirmed on a later frame, so the purchase Task is
        // parked here and polled from the main loop instead of being blocked on with GetResult()/Wait()
        // (which deadlocked the Godot main thread and left the screen black).
        private sealed class PendingShopPurchase
        {
            public Task<bool> Task;
            public string BestName;
            public int Floor;
            public double BestScore;
            public long StartedAtMs;
        }
        private static PendingShopPurchase _p1PendingShopTask;
        private static string _p1LastShopAttrExtra;
        private static string _p1LastShopSource;
        private static string[] _p1LastShopCandidates;
        private static readonly HashSet<string> _p1RecordedCardSelectScreens = new HashSet<string>();

        /// <summary>
        /// v1.6.2 PR-A4: Deduplicate NChooseACardSelectionScreen in_combat_card_select trace/log
        /// spam per (screenInstanceId, roundNumber, chosenId) so a closing screen logs once.
        /// </summary>
        public static bool ShouldLogInCombatChooseCardScreenPure(
            HashSet<string> seenKeys,
            ulong screenInstanceId,
            int roundNumber,
            string chosenId)
        {
            if (seenKeys == null) return true;
            string key = "in_combat_choose|" + screenInstanceId + "|" + roundNumber + "|" + (chosenId ?? "unknown");
            return seenKeys.Add(key);
        }
        private static string _lastShopPurchaseError;
        private const double ShopPendingTimeoutSec = 15.0;
        // #5.188 Task 4: how long a completely frozen play phase must last before the stale
        // PlayerActionsDisabled flag is cleared. Long enough to never race a real animation.
        private const double StuckActionsRecoverySeconds = 8.0;
        private static int _shopRoomSettleFloor = -1;
        private static long _shopRoomSettleStartMs = 0;
        private static long _lastShopOpenInventoryMs = 0;
        private static string _lastShopGateLogReason;
        private static long _lastShopGateLogTicks = 0;

        public enum ShopPurchaseStart { Failed = 0, CompletedSync = 1, PendingAsync = 2 }
        public enum ShopPurchasePoll { Idle = 0, Pending = 1, Completed = 2, Failed = 3, TimedOut = 4 }

        private static int _lastOpenedTreasureFloor = -1;
        private static int _lastTreasureProceedFloor = -1;
        private static double _lastTreasureOpenedAt = 0.0;
        private static double _lastTreasureGateDiagAt = 0.0;
        private static double _p2LastTreasureVoteAt = 0.0;
        private static int _p2LastTreasureVoteFloor = -1;
        private static double _lastTreasureProceedAttemptAt = 0.0;

        public static string EnqueueP2RelicVote(Player p2Treas, int chosenIdx2, object treasSync)
        {
            return EnqueueP2RelicVote(p2Treas, chosenIdx2, treasSync, 1);
        }

        public static string EnqueueP2RelicVote(Player p2Treas, int chosenIdx2, object treasSync, int attemptNumber)
        {
            if (p2Treas == null) return "null-player";
            int roundIndex = 0;
            if (treasSync != null)
            {
                try
                {
                    FieldInfo fRound = AccessTools.Field(treasSync.GetType(), "_currentRound");
                    if (fRound != null)
                    {
                        object rObj = fRound.GetValue(treasSync);
                        if (rObj is int) roundIndex = (int)rObj;
                    }
                }
                catch { }
            }
            ulong? prevNetId2 = LocalContext.NetId;
            try
            {
                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p2Treas.NetId; }

                // In hybrid real multiplayer rooms, always enqueue PickRelicAction through HybridVirtualPeerPump
                // so all remote human clients stay synchronized (never skip straight to local-only OnPicked).
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2Treas))
                {
                    var pickActHybrid = new MegaCrit.Sts2.Core.GameActions.PickRelicAction(p2Treas, (int?)chosenIdx2, roundIndex);
                    if (HybridVirtualPeerPump.EnqueueBotActionToHost(p2Treas.NetId, pickActHybrid, "HybridTreasurePick"))
                    {
                        return "hybrid_virtual_peer_r" + roundIndex;
                    }
                    return "hybrid_enqueue_failed";
                }

                // Escalate at attempt >= 3 when ActionQueueSynchronizer silently dropped earlier attempts.
                // IL verified (sts2.dll): PickRelicLocally binds to _localPlayerId (P1) and would overwrite P1's vote;
                // PickRelicAction.ExecuteAction directly invokes TreasureRoomRelicSynchronizer.OnPicked(player, index, roundIndex).
                if (FlowPatches.TreasureVoteRetryPolicy5_237.ShouldEscalateToDirectPick(attemptNumber) && treasSync != null)
                {
                    try
                    {
                        MethodInfo mOnPicked3 = AccessTools.Method(treasSync.GetType(), "OnPicked", new Type[] { typeof(Player), typeof(Nullable<int>), typeof(int) });
                        if (mOnPicked3 != null)
                        {
                            mOnPicked3.Invoke(treasSync, new object[] { p2Treas, (int?)chosenIdx2, roundIndex });
                            return "on_picked_escalated";
                        }
                    }
                    catch (Exception exEsc)
                    {
                        RecordTreasureVoteDiag("on_picked_escalated_error", exEsc.GetType().Name + ": " + exEsc.Message);
                    }
                }

                var aqs = RunManager.Instance != null ? RunManager.Instance.ActionQueueSynchronizer : null;
                if (aqs != null)
                {
                    var pickAct = new MegaCrit.Sts2.Core.GameActions.PickRelicAction(p2Treas, (int?)chosenIdx2, roundIndex);
                    aqs.RequestEnqueue(pickAct);
                    return "action_queue_r" + roundIndex;
                }
                if (treasSync != null)
                {
                    MethodInfo mOnPicked3 = AccessTools.Method(treasSync.GetType(), "OnPicked", new Type[] { typeof(Player), typeof(Nullable<int>), typeof(int) });
                    if (mOnPicked3 != null)
                    {
                        mOnPicked3.Invoke(treasSync, new object[] { p2Treas, (int?)chosenIdx2, roundIndex });
                        return "on_picked_fallback";
                    }
                }
                return "no_sync_path";
            }
            finally
            {
                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId2; }
            }
        }

        // #5.129: sts2 NTreasureRoom..ctor initializes _proceedButtonState to 1 (Hidden), not 0 (None).
        // #5.135: TreasureRoomRelicSynchronizer.BeginRelicPicking fills CurrentRelics at room entry, so
        // hasSyncRelics==true means "relics rolled for this floor", NOT "chest already opened". The only
        // trustworthy "chest is still closed" evidence is the room's own UI: relic collection closed,
        // _chestButton still enabled, proceed button still hidden/disabled, and this floor not yet opened.
        // Chest is unopened & clickable iff !isRelicOpen && !relicColVisible && chestBtnEnabled && proceedBtnState <= 1 && !proceedBtnEnabled.
        public static void EvaluateTreasureRoomGate(
            bool isRelicOpen,
            bool relicColVisible,
            bool hasSyncRelics,
            int proceedBtnState,
            bool proceedBtnEnabled,
            bool chestBtnEnabled,
            int lastOpenedFloor,
            int currentFloor,
            double elapsedSinceOpen,
            double minDelaySec,
            out bool shouldOpenChest,
            out bool canVote)
        {
            // #5.135: hasSyncRelics is intentionally NOT part of this predicate. CurrentRelics is
            // pre-populated by BeginRelicPicking before the chest is opened, so requiring
            // !hasSyncRelics made every treasure room un-clickable (AI waited forever while the
            // chest sat enabled). canVote still requires hasSyncRelics and only opens up after the
            // collection is actually on screen, so this cannot vote before the chest is opened.
            shouldOpenChest = !isRelicOpen && !relicColVisible &&
                chestBtnEnabled && proceedBtnState <= 1 && !proceedBtnEnabled &&
                lastOpenedFloor != currentFloor;
            canVote = !shouldOpenChest && (isRelicOpen || relicColVisible) && hasSyncRelics &&
                elapsedSinceOpen >= minDelaySec;
        }

        public static bool CanClickTreasureProceed(
            int proceedBtnState,
            bool isRelicOpen,
            bool relicColVisible,
            bool hasSyncRelics,
            bool proceedBtnEnabled,
            bool proceedBtnIsSkip)
        {
            // ProceedButtonState.Proceed == 3
            return proceedBtnState == 3 && !isRelicOpen && !relicColVisible && !hasSyncRelics &&
                proceedBtnEnabled && !proceedBtnIsSkip;
        }

        public static bool EvaluateTreasureMapVoteReady(
            bool chestMissingOrDisabled,
            bool isRelicOpen,
            bool relicColVisible,
            bool hasSyncRelics,
            bool mapOpenAndTravelEnabled,
            int lastProceedFloor,
            int currentFloor)
        {
            if (!chestMissingOrDisabled) return false;
            if (isRelicOpen || relicColVisible || hasSyncRelics) return false;
            return mapOpenAndTravelEnabled || lastProceedFloor == currentFloor;
        }
        private static string _lastVotedMapKey = null;
        private static long _lastVotedMapTicks = 0;
        private static long _lastMapGateLogTicks = 0;
        private static string _lastMapGateLogReason = null;

        private static void LogMapGateThrottled(string reason)
        {
            long nowTicks = (long)Time.GetTicksMsec();
            if (!string.Equals(_lastMapGateLogReason, reason, StringComparison.Ordinal) || (nowTicks - _lastMapGateLogTicks) >= 2000)
            {
                _lastMapGateLogReason = reason;
                _lastMapGateLogTicks = nowTicks;
                LogInfo(string.Format("[AiTeammate][AutoClimb] Map vote gated reason={0}", reason ?? "unknown"));
            }
        }
        private static readonly System.Random _duoRng = new System.Random();

        public static bool ShouldBypassCombatActionDelay(bool isHeadlessActive, bool combatInProgress, bool combatOverOrEnding)
        {
            return isHeadlessActive && combatInProgress && !combatOverOrEnding;
        }

        private static bool IsHeadlessCombatInProgress()
        {
            if (!HeadlessClimbRuntime.IsHeadlessActive) return false;
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm == null) return false;
                return ShouldBypassCombatActionDelay(true, cm.IsInProgress, cm.IsOverOrEnding);
            }
            catch { return false; }
        }

        private static double ActionDelay(double normalSeconds)
        {
            if (IsHeadlessCombatInProgress())
            {
                return 0.0;
            }
            bool fast = System.Environment.GetEnvironmentVariable("AITEAMMATE_FAST_CLIMB") == "1";
            if (fast)
            {
                return Math.Max(0.18, normalSeconds * 0.32);
            }
            return normalSeconds;
        }

        private static readonly string[] OfficialPlayableCharacterIds = new string[]
        {
            "IRONCLAD",
            "SILENT",
            "DEFECT",
            "NECROBINDER",
            "REGENT",
            "FOOL"
        };

        private static readonly Dictionary<string, string> CharacterPinAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "IRONCLAD", "IRONCLAD" },
            { "战士", "IRONCLAD" },
            { "铁甲战士", "IRONCLAD" },
            { "SILENT", "SILENT" },
            { "猎手", "SILENT" },
            { "静默猎手", "SILENT" },
            { "DEFECT", "DEFECT" },
            { "机器人", "DEFECT" },
            { "故障机器人", "DEFECT" },
            { "NECROBINDER", "NECROBINDER" },
            { "死灵", "NECROBINDER" },
            { "亡灵", "NECROBINDER" },
            { "亡灵契约师", "NECROBINDER" },
            { "REGENT", "REGENT" },
            { "储君", "REGENT" },
            { "摄政", "REGENT" },
            { "FOOL", "FOOL" },
            { "愚者", "FOOL" }
        };

        internal static bool IsOfficialPlayableCharacterEntry(string entry)
        {
            if (string.IsNullOrEmpty(entry)) return false;
            for (int i = 0; i < OfficialPlayableCharacterIds.Length; i++)
            {
                if (string.Equals(entry, OfficialPlayableCharacterIds[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static int GetOfficialCharacterOrderIndex(CharacterModel c)
        {
            if (c == null || c.Id == null || string.IsNullOrEmpty(c.Id.Entry)) return -1;
            if (ModTextSemanticScorer.IsThirdPartyModEntity(c)) return -1;
            string entry = c.Id.Entry;
            for (int i = 0; i < OfficialPlayableCharacterIds.Length; i++)
            {
                if (string.Equals(entry, OfficialPlayableCharacterIds[i], StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        internal static bool IsThirdPartyModCharacter(CharacterModel ch)
        {
            if (ch == null) return false;
            if (ModTextSemanticScorer.IsThirdPartyModEntity(ch)) return true;
            string entry = (ch.Id != null) ? ch.Id.Entry : "";
            return !IsOfficialPlayableCharacterEntry(entry);
        }

        internal static bool ShouldRandomizeVanillaOnlyCharacters()
        {
            try
            {
                string raw = System.Environment.GetEnvironmentVariable("AITEAMMATE_RANDOM_VANILLA_ONLY");
                if (string.IsNullOrWhiteSpace(raw)) return false;
                string norm = raw.Trim();
                return norm == "1" || string.Equals(norm, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static CharacterModel ResolvePinnedCharacter(List<CharacterModel> allChars, string rawSpec)
        {
            if (allChars == null || allChars.Count == 0 || string.IsNullOrWhiteSpace(rawSpec)) return null;
            string spec = rawSpec.Trim();
            if (spec.StartsWith("CHARACTER.", StringComparison.OrdinalIgnoreCase))
            {
                spec = spec.Substring("CHARACTER.".Length).Trim();
            }
            if (string.IsNullOrEmpty(spec)) return null;

            string canonical;
            if (!CharacterPinAliases.TryGetValue(spec, out canonical))
            {
                canonical = spec.ToUpperInvariant();
            }

            for (int i = 0; i < allChars.Count; i++)
            {
                CharacterModel c = allChars[i];
                if (c == null || c.Id == null || string.IsNullOrEmpty(c.Id.Entry)) continue;
                if (string.Equals(c.Id.Entry, canonical, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Id.Entry, spec, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }
            for (int i = 0; i < allChars.Count; i++)
            {
                CharacterModel c = allChars[i];
                if (c == null) continue;
                try
                {
                    if (c.Title != null)
                    {
                        string title = c.Title.GetFormattedText();
                        if (!string.IsNullOrWhiteSpace(title)
                            && string.Equals(title.Trim(), spec, StringComparison.OrdinalIgnoreCase))
                        {
                            return c;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        private static CharacterModel PickRandomNonDuplicateCharacter(List<CharacterModel> allChars, CharacterModel excludeChar, System.Random rngOverride = null)
        {
            System.Random rng = rngOverride ?? _duoRng;
            if (allChars == null || allChars.Count == 0) return null;
            if (excludeChar != null && allChars.Count > 1)
            {
                List<CharacterModel> pool = new List<CharacterModel>();
                for (int i = 0; i < allChars.Count; i++)
                {
                    CharacterModel c = allChars[i];
                    if (c != null && c.Id != excludeChar.Id) pool.Add(c);
                }
                if (pool.Count > 0) return pool[rng.Next(pool.Count)];
            }
            return allChars[rng.Next(allChars.Count)];
        }

        // Verified against sts2.dll: NCharacterSelectScreen.InitCharacterButtons iterates ModelDb.AllCharacters,
        // while CharacterModel.IsPlayable rejects non-playable stubs (DeprecatedCharacter, Deprived, RandomCharacter, RotatingCharacter).
        internal static List<CharacterModel> GetAllPlayableCharacters(bool includeModCharacters)
        {
            return GetAllPlayableCharactersFromSource(ModelDb.AllCharacters, includeModCharacters);
        }

        internal static List<CharacterModel> GetAllPlayableCharactersFromSource(IEnumerable<CharacterModel> source, bool includeModCharacters)
        {
            List<CharacterModel> official = new List<CharacterModel>();
            List<CharacterModel> mods = new List<CharacterModel>();
            if (source == null) return official;

            HashSet<string> seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CharacterModel c in source)
            {
                if (c == null || c.Id == null || string.IsNullOrEmpty(c.Id.Entry)) continue;
                string entry = c.Id.Entry.Trim();
                if (entry.Length == 0 || seenEntries.Contains(entry)) continue;

                bool isPlayable = false;
                try { isPlayable = c.IsPlayable; }
                catch { isPlayable = false; }
                if (!isPlayable) continue;

                bool hasStartingDeck = false;
                try
                {
                    hasStartingDeck = (c.StartingDeck != null);
                }
                catch (KeyNotFoundException)
                {
                    // Offline unit tests construct uninitialized sts2.dll official CharacterModels without booting ModelDb.
                    hasStartingDeck = (GetOfficialCharacterOrderIndex(c) >= 0);
                }
                catch
                {
                    hasStartingDeck = false;
                }
                if (!hasStartingDeck) continue;

                seenEntries.Add(entry);
                int officialOrder = GetOfficialCharacterOrderIndex(c);
                if (officialOrder >= 0)
                {
                    official.Add(c);
                }
                else if (includeModCharacters)
                {
                    mods.Add(c);
                }
            }

            official.Sort(delegate(CharacterModel a, CharacterModel b)
            {
                return GetOfficialCharacterOrderIndex(a).CompareTo(GetOfficialCharacterOrderIndex(b));
            });
            mods.Sort(delegate(CharacterModel a, CharacterModel b)
            {
                string ea = (a != null && a.Id != null && a.Id.Entry != null) ? a.Id.Entry : "";
                string eb = (b != null && b.Id != null && b.Id.Entry != null) ? b.Id.Entry : "";
                return string.Compare(ea, eb, StringComparison.OrdinalIgnoreCase);
            });

            List<CharacterModel> result = new List<CharacterModel>(official.Count + mods.Count);
            for (int i = 0; i < official.Count; i++) result.Add(official[i]);
            for (int i = 0; i < mods.Count; i++) result.Add(mods[i]);
            return result;
        }

        private static List<CharacterModel> GetOfficialPlayableCharacters()
        {
            return GetAllPlayableCharacters(false);
        }

        private static void RandomizeDuoCharacters(NCharacterSelectScreen charScreen)
        {
            if (charScreen == null) return;
            string envP1 = System.Environment.GetEnvironmentVariable("AITEAMMATE_P1_CHAR");
            string envP2 = System.Environment.GetEnvironmentVariable("AITEAMMATE_P2_CHAR");
            string envP3 = System.Environment.GetEnvironmentVariable("AITEAMMATE_P3_CHAR");
            string envP4 = System.Environment.GetEnvironmentVariable("AITEAMMATE_P4_CHAR");
            bool hasEnvP1 = !string.IsNullOrWhiteSpace(envP1);
            bool hasEnvP2 = !string.IsNullOrWhiteSpace(envP2);
            bool hasEnvP3 = !string.IsNullOrWhiteSpace(envP3);
            bool hasEnvP4 = !string.IsNullOrWhiteSpace(envP4);
            if (!hasEnvP1 && !hasEnvP2 && !hasEnvP3 && !hasEnvP4 && System.Environment.GetEnvironmentVariable("AITEAMMATE_FIXED_CHARS") == "1") return;
            try
            {
                List<CharacterModel> allChars = GetAllPlayableCharacters(true);
                if (allChars.Count == 0) return;

                List<CharacterModel> randomPool = ShouldRandomizeVanillaOnlyCharacters()
                    ? GetAllPlayableCharacters(false)
                    : allChars;
                if (randomPool.Count == 0) randomPool = allChars;

                CharacterModel p1Char = hasEnvP1 ? ResolvePinnedCharacter(allChars, envP1) : null;
                CharacterModel p2Char = hasEnvP2 ? ResolvePinnedCharacter(allChars, envP2) : null;
                CharacterModel p3Char = hasEnvP3 ? ResolvePinnedCharacter(allChars, envP3) : null;
                CharacterModel p4Char = hasEnvP4 ? ResolvePinnedCharacter(allChars, envP4) : null;
                if (hasEnvP1 && p1Char == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][AutoClimb] Warning: invalid AITEAMMATE_P1_CHAR='{0}', falling back to random character.", envP1));
                }
                if (hasEnvP2 && p2Char == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][AutoClimb] Warning: invalid AITEAMMATE_P2_CHAR='{0}', falling back to random character.", envP2));
                }
                if (hasEnvP3 && p3Char == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][AutoClimb] Warning: invalid AITEAMMATE_P3_CHAR='{0}', falling back to random character.", envP3));
                }
                if (hasEnvP4 && p4Char == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][AutoClimb] Warning: invalid AITEAMMATE_P4_CHAR='{0}', falling back to random character.", envP4));
                }

                int numericSeed;
                string pinnedSeedStr = HeadlessClimbRuntime.ResolveSeedForRun(out numericSeed);
                System.Random charRng = !string.IsNullOrEmpty(pinnedSeedStr) ? new System.Random(unchecked(numericSeed ^ 0x5A17)) : null;

                bool p1Pinned = p1Char != null;
                bool p2Pinned = p2Char != null;
                bool p3Pinned = p3Char != null;
                bool p4Pinned = p4Char != null;
                if (!p1Pinned)
                {
                    CharacterModel excl = p2Pinned ? p2Char : (p3Pinned ? p3Char : (p4Pinned ? p4Char : null));
                    p1Char = PickRandomNonDuplicateCharacter(randomPool, excl, charRng);
                }

                // Set P2..P4 characters (respecting explicit P2/P3/P4 env pins and deterministic RNG)
                int botCount = (_activeHost != null && _activeHost.BotNetIds != null) ? _activeHost.BotNetIds.Count : 1;
                var pinnedBots = new List<CharacterModel>(3);
                pinnedBots.Add(p2Char);
                pinnedBots.Add(p3Char);
                pinnedBots.Add(p4Char);
                var botChars = LocalSquadManager5_209.PickDistinctCharacters(randomPool, p1Char, botCount, pinnedBots, charRng);
                if (botChars.Count > 0)
                {
                    p2Char = botChars[0];
                    SelectedBotCharacter = p2Char;
                }
                if (botChars.Count > 1) p3Char = botChars[1];
                if (botChars.Count > 2) p4Char = botChars[2];
                if (_activeHost != null && _activeHost.IsConnected)
                {
                    var botIds = _activeHost.BotNetIds;
                    for (int bi = 0; bi < botIds.Count; bi++)
                    {
                        ulong bId = botIds[bi];
                        CharacterModel bChar = (bi < botChars.Count) ? botChars[bi] : p2Char;
                        SetSelectedBotCharacter(bId, bChar);
                        _activeHost.SetBotCharacter(bId, bChar);
                        _activeHost.EnqueueBotMessage(bId, new LobbyPlayerChangedCharacterMessage
                        {
                            character = bChar,
                            isRotatingDread = false
                        });
                        _activeHost.EnqueueBotMessage(bId, new LobbyPlayerSetReadyMessage { ready = true });
                    }
                    _activeHost.DrainBotOutbound();
                }
                RefreshAllBotCharButtonTexts();

                // Set P1 via NCharacterSelectButton and/or _activeLobby.SetLocalCharacter
                bool buttonSelected = false;
                var btnContainer = charScreen.GetNodeOrNull<Control>("CharSelectButtons/ButtonContainer");
                if (btnContainer != null)
                {
                    foreach (Node child in btnContainer.GetChildren())
                    {
                        var btn = child as MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect.NCharacterSelectButton;
                        if (btn == null || btn.IsLocked) continue;
                        if (btn.Character != null && btn.Character.Id == p1Char.Id)
                        {
                            btn.Select();
                            buttonSelected = true;
                            break;
                        }
                    }
                }
                if (_activeLobby != null && (!buttonSelected || _activeLobby.Players.Count == 0 || _activeLobby.Players[0].character == null || _activeLobby.Players[0].character.Id != p1Char.Id))
                {
                    try { _activeLobby.SetLocalCharacter(p1Char); } catch { }
                }

                string lineupLog = string.Format("[AiTeammate][AutoClimb] {0} squad characters -> P1={1}{2}, P2={3}{4}",
                    (p1Pinned || p2Pinned || p3Pinned || p4Pinned) ? "Selected" : "Randomized",
                    p1Char.Id.Entry, p1Pinned ? "(pinned)" : "(random)",
                    p2Char != null && p2Char.Id != null ? p2Char.Id.Entry : "?", p2Pinned ? "(pinned)" : "(random)");
                if (botCount >= 2 && p3Char != null && p3Char.Id != null)
                {
                    lineupLog = lineupLog + string.Format(", P3={0}{1}", p3Char.Id.Entry, p3Pinned ? "(pinned)" : "(random)");
                }
                if (botCount >= 3 && p4Char != null && p4Char.Id != null)
                {
                    lineupLog = lineupLog + string.Format(", P4={0}{1}", p4Char.Id.Entry, p4Pinned ? "(pinned)" : "(random)");
                }
                BattleTraceRecorder.SafePrint(lineupLog);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] RandomizeDuoCharacters error: " + ex.Message);
            }
        }

        private static void TickAutoTestDriver()
        {
            try
            {
                bool isClimbMode = System.Environment.GetEnvironmentVariable("AITEAMMATE_DUAL_AI_AUTOCLIMB") == "1" ||
                    System.Environment.GetEnvironmentVariable("AITEAMMATE_FAST_CLIMB") == "1";
                if (isClimbMode) ApplyClimbTimeScaleIfNeeded();
                double now = Time.GetTicksMsec() / 1000.0;
                if (!IsHeadlessCombatInProgress() && now < _autoTestNextActionAt) return;

                // Wait until MainMenu is loaded
                NGame game = NGame.Instance;
                if (game == null || !GodotObject.IsInstanceValid(game)) return;

                if (MegaCrit.Sts2.Core.Nodes.NRun.Instance != null && GodotObject.IsInstanceValid(MegaCrit.Sts2.Core.Nodes.NRun.Instance))
                {
                    if (!_headlessRunAnnounced && HeadlessClimbRuntime.IsHeadlessActive)
                    {
                        _headlessRunAnnounced = true;
                        HeadlessClimbRuntime.OnRunEntered(HeadlessCharName(0), HeadlessCharName(1));
                    }
                    _autoTestHasEnteredRun = true;
                }

                if (_autoTestHasEnteredRun && _autoTestStage >= 3 && game.MainMenu != null && GodotObject.IsInstanceValid(game.MainMenu) && game.MainMenu.IsVisibleInTree() && MegaCrit.Sts2.Core.Nodes.NRun.Instance == null)
                {
                    _autoTestStage = 0;
                    _autoTestStage2Randomized = false;
                    _autoTestHasEnteredRun = false;
                    _headlessRunAnnounced = false;
                    _curriculumNeedsReinject = true;
                    // #5.187: a run that left the scene without a GameOverScreen still has to be
                    // accounted for, otherwise the batch budget would never be reached.
                    try
                    {
                        if (HeadlessClimbRuntime.IsRunActive)
                        {
                            int actOut, floorOut;
                            HeadlessRunPosition(out actOut, out floorOut);
                            HeadlessClimbRuntime.OnRunFinished(HeadlessClimbRuntime.ResultLose, "returned_to_menu", actOut, floorOut);
                        }
                    }
                    catch { }
                    ResetAutoTestState("ReturnedToMainMenu");
                    _lastVotedMapKey = null;
                    _lastVotedMapTicks = 0;
                    _autoClimbWasInCombat = false;
                    _p1CurrentRoundNumber = -1;
                    _p1LastPlayedCardInstance = null;
                    ClearAllP2PerBotCooldowns();
                    _lastTeamLethalLoggedRound = -1;
                    _autoTestNextActionAt = now + ActionDelay(1.5);
                    TurnCoordinator.ResetState("AutoClimbReset");
                    LogInfo("[AiTeammate][AutoClimb] Returned to MainMenu -> resetting auto-climb loop for next run");
                    return;
                }

                if (_autoTestStage == 0)
                {
                    _autoTestHasEnteredRun = false;
                    NMainMenu mainMenu = FindNodeOfType<NMainMenu>(game);
                    if (mainMenu != null && mainMenu.Visible)
                    {
                        try
                        {
                            bool act2Curriculum = System.Environment.GetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM") == "1";
                            bool act1BossCurriculum = !act2Curriculum && Act1BossSnapshot5_228.IsAct1BossCurriculumActive();
                            bool act2BossCurriculum = !act2Curriculum && !act1BossCurriculum && Act2BossSnapshot5_233.IsAct2BossCurriculumActive();
                            bool act3Curriculum = !act2Curriculum && !act1BossCurriculum && !act2BossCurriculum && Act3Snapshot5_233.IsAct3CurriculumActive();
                            bool curriculumContinue = act2Curriculum || act1BossCurriculum || act2BossCurriculum || act3Curriculum;
                            string curriculumTag = act2Curriculum ? "act2-curriculum"
                                : (act1BossCurriculum ? "act1-boss-curriculum"
                                : (act2BossCurriculum ? "act2-boss-curriculum" : "act3-curriculum"));
                            if (curriculumContinue && (_curriculumNeedsReinject || SaveManager.Instance == null || !SaveManager.Instance.HasMultiplayerRunSave))
                            {
                                string injDir;
                                bool injected = act2Curriculum
                                    ? Act2Snapshot5_200.InjectNextCurriculumSnapshot(null, null, out injDir)
                                    : (act1BossCurriculum
                                        ? Act1BossSnapshot5_228.InjectNextCurriculumSnapshot(null, null, out injDir)
                                        : (act2BossCurriculum
                                            ? Act2BossSnapshot5_233.InjectNextCurriculumSnapshot(null, null, out injDir)
                                            : Act3Snapshot5_233.InjectNextCurriculumSnapshot(null, null, out injDir)));
                                if (injected)
                                {
                                    _curriculumNeedsReinject = false;
                                    LogInfo(string.Format("[AiTeammate][Headless] {0}: injected snapshot dir={1}",
                                        curriculumTag, injDir));
                                }
                            }
                            if (SaveManager.Instance != null && SaveManager.Instance.HasMultiplayerRunSave)
                            {
                                if (curriculumContinue)
                                {
                                    LogInfo(string.Format("[AiTeammate][Headless] {0}: preserving injected save for Continue/Load",
                                        curriculumTag));
                                }
                                else
                                {
                                    SaveManager.Instance.DeleteCurrentMultiplayerRun();
                                    LogInfo("[AiTeammate][AutoTest] Stage 0 -> Cleared prior save for clean automated test start");
                                }
                            }
                        }
                        catch { }
                        _autoTestNextActionAt = now + ActionDelay(1.0);
                        _autoTestStage = 1;
                        LogInfo("[AiTeammate][AutoTest] Stage 0 -> Opening Multiplayer Submenu");
                        mainMenu.OpenMultiplayerSubmenu();
                    }
                    return;
                }

                if (_autoTestStage == 1)
                {
                    if (_localDuoButton != null && GodotObject.IsInstanceValid(_localDuoButton) && _localDuoButton.IsVisibleInTree())
                    {
                        _autoTestNextActionAt = now + ActionDelay(1.0);
                        _autoTestStage = 2;
                        LogInfo("[AiTeammate][AutoTest] Stage 1 -> Clicking injected LocalDuoButton");
                        _localDuoButton.ForceClick();
                    }
                    return;
                }

                if (_autoTestStage == 2)
                {
                    NCharacterSelectScreen charScreen = FindNodeOfType<NCharacterSelectScreen>(game);
                    int expectedSquad = LocalSquadManager5_209.ResolveSquadSize();
                    bool allBotsReady = charScreen != null && charScreen.IsVisibleInTree()
                        && _activeLobby != null && _activeLobby.Players != null && _activeLobby.Players.Count >= expectedSquad;
                    if (allBotsReady)
                    {
                        for (int pi = 1; pi < _activeLobby.Players.Count; pi++)
                        {
                            if (!_activeLobby.Players[pi].isReady) { allBotsReady = false; break; }
                        }
                    }
                    if (allBotsReady)
                    {
                        if (!_autoTestStage2Randomized)
                        {
                            _autoTestStage2Randomized = true;
                            RandomizeDuoCharacters(charScreen);
                            _autoTestNextActionAt = now + ActionDelay(0.8);
                            return;
                        }
                        _autoTestNextActionAt = now + ActionDelay(2.0);
                        _autoTestStage = 3;
                        LogInfo(string.Format("[AiTeammate][AutoTest] Stage 2 -> Lobby {0}P ready! Pressing Embark", _activeLobby.Players.Count));

                        // Mark tutorial FTUE seen if needed cleanly so Embark proceeds without popup blocking
                        try
                        {
                            MethodInfo markFtue = AccessTools.Method(typeof(SaveManager), "MarkFtueAsComplete", new Type[] { typeof(string) });
                            if (markFtue != null && SaveManager.Instance != null)
                            {
                                markFtue.Invoke(SaveManager.Instance, new object[] { "accept_tutorials_ftue" });
                                markFtue.Invoke(SaveManager.Instance, new object[] { "map_select_ftue" });
                            }
                        }
                        catch { }

                        try
                        {
                            int dummySeed;
                            string pinnedSeed = HeadlessClimbRuntime.ResolveSeedForRun(out dummySeed);
                            if (!string.IsNullOrEmpty(pinnedSeed) && _activeLobby != null)
                            {
                                _activeLobby.SetSeed(pinnedSeed);
                                if (_activeHost != null) _activeHost.DrainBotOutbound();
                                LogInfo(string.Format("[AiTeammate][AutoClimb] Pinned lobby seed={0} (run_idx={1})",
                                    pinnedSeed, HeadlessClimbRuntime.CompletedRuns + 1));
                            }
                        }
                        catch (Exception seedEx)
                        {
                            LogInfo("[AiTeammate][AutoClimb] SetSeed warning: " + seedEx.Message);
                        }

                        MethodInfo mEmbark = AccessTools.Method(typeof(NCharacterSelectScreen), "OnEmbarkPressed", new Type[] { typeof(NButton) });
                        if (mEmbark != null) mEmbark.Invoke(charScreen, new object[] { null });
                        return;
                    }
                    NMultiplayerLoadGameScreen loadScreen2 = FindNodeOfType<NMultiplayerLoadGameScreen>(game);
                    if (loadScreen2 != null && loadScreen2.IsVisibleInTree())
                    {
                        FieldInfo fLoadLobby = typeof(NMultiplayerLoadGameScreen).GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        LoadRunLobby loadLobby = fLoadLobby != null ? fLoadLobby.GetValue(loadScreen2) as LoadRunLobby : null;
                        int expectedLoadPlayers = (loadLobby != null && loadLobby.Run != null && loadLobby.Run.Players != null && loadLobby.Run.Players.Count >= 2) ? loadLobby.Run.Players.Count : 2;
                        bool allLoadBotsReady = loadLobby != null && loadLobby.Players != null && loadLobby.Players.Count >= expectedLoadPlayers;
                        if (allLoadBotsReady)
                        {
                            for (int lpi = 0; lpi < loadLobby.Players.Count; lpi++)
                            {
                                var lp = loadLobby.Players[lpi];
                                if (lp.id >= 2UL && !loadLobby.IsPlayerReady(lp.id))
                                {
                                    allLoadBotsReady = false;
                                    break;
                                }
                            }
                        }
                        if (allLoadBotsReady)
                        {
                            _autoTestNextActionAt = now + ActionDelay(2.0);
                            _autoTestStage = 5;
                            LogInfo("[AiTeammate][AutoTest] Stage 2 -> Loaded lobby P2 ready! Pressing Embark");
                            try
                            {
                                MethodInfo markFtue = AccessTools.Method(typeof(SaveManager), "MarkFtueAsComplete", new Type[] { typeof(string) });
                                if (markFtue != null && SaveManager.Instance != null)
                                {
                                    markFtue.Invoke(SaveManager.Instance, new object[] { "accept_tutorials_ftue" });
                                    markFtue.Invoke(SaveManager.Instance, new object[] { "map_select_ftue" });
                                }
                            }
                            catch { }
                            MethodInfo mLoadEmbark = AccessTools.Method(typeof(NMultiplayerLoadGameScreen), "OnEmbarkPressed", new Type[] { typeof(NButton) });
                            if (mLoadEmbark != null) mLoadEmbark.Invoke(loadScreen2, new object[] { null });
                        }
                    }
                    return;
                }

                if (_autoTestStage >= 3)
                {
                    if (TickTopOverlayScreen(now))
                    {
                        return;
                    }
                }

                if (_autoTestStage == 3)
                {
                    RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    if (rs != null && RunManager.Instance.EventSynchronizer != null)
                    {
                        EventModel localEv = null;
                        try { localEv = RunManager.Instance.EventSynchronizer.GetLocalEvent(); } catch { }
                        if (localEv != null && !localEv.IsFinished && localEv.CurrentOptions != null && localEv.CurrentOptions.Count > 0)
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            _autoTestStage = 4;
                            int chosenIdx = ChooseMacroEventOptionIndex(localEv, rs.TotalFloor);
                            LogInfo("[AiTeammate][AutoTest] Stage 3 -> Choosing Neow option " + chosenIdx + " for P1");
                            RunManager.Instance.EventSynchronizer.ChooseLocalOption(chosenIdx);
                            return;
                        }
                    }
                }

                if (_autoTestStage == 4 || _autoTestStage == 3)
                {
                    // Proceed past finished Neow event -> map -> vote first node
                    RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    if (rs != null && rs.Map != null && rs.CurrentRoom != null)
                    {
                        if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.CombatRoom)
                        {
                            CombatState cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                            if (cs != null && CombatManager.Instance.IsInProgress)
                            {
                                _autoTestStage = 5;
                                _autoTestNextActionAt = now + ActionDelay(4.0);
                                LogInfo(string.Format("[AiTeammate][AutoTest] Stage 5 COMBAT_ENTERED players={0} enemies={1}",
                                    cs.Players != null ? cs.Players.Count : 0,
                                    cs.Enemies != null ? cs.Enemies.Count : 0));
                                return;
                            }
                        }

                        if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MapRoom)
                        {
                            _autoTestStage = 5;
                            if (RunManager.Instance.MapSelectionSynchronizer != null)
                            {
                                string gateReason;
                                if (CanVoteMapNodeNow(rs, out gateReason) && VoteBestMapNode(rs, now)) return;
                            }
                            return;
                        }

                        // If in EventRoom and finished, proceed to open map and vote first map node
                        EventSynchronizer evSync = RunManager.Instance.EventSynchronizer;
                        if (evSync != null)
                        {
                            EventModel localEv = null;
                            try { localEv = evSync.GetLocalEvent(); } catch { }
                            if (localEv != null && localEv.IsFinished)
                            {
                                var mapScreen = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                                if (mapScreen == null || !mapScreen.IsOpen)
                                {
                                    var evRoom = MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Instance;
                                    if (evRoom != null && GodotObject.IsInstanceValid(evRoom))
                                    {
                                        _autoTestNextActionAt = now + ActionDelay(1.5);
                                        LogInfo("[AiTeammate][AutoTest] Stage 4 -> Calling NEventRoom.Proceed()");
                                        MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Proceed();
                                        return;
                                    }
                                }

                                if (RunManager.Instance.MapSelectionSynchronizer != null)
                                {
                                    string gateReason;
                                    if (CanVoteMapNodeNow(rs, out gateReason))
                                    {
                                        if (VoteBestMapNode(rs, now)) return;
                                    }
                                    else if (mapScreen != null && GodotObject.IsInstanceValid(mapScreen) && mapScreen.IsOpen)
                                    {
                                        LogMapGateThrottled(gateReason);
                                    }
                                }
                            }
                        }
                    }
                }

                string saveLoadEnv = System.Environment.GetEnvironmentVariable("AITEAMMATE_AUTO_TEST_DUO_SAVE_LOAD");
                bool saveLoadTest = saveLoadEnv == "1";
                if (saveLoadTest && _autoTestStage >= 20)
                {
                    if (_autoTestStage == 20)
                    {
                        NMainMenu mainMenu = FindNodeOfType<NMainMenu>(game);
                        if (mainMenu != null && mainMenu.Visible)
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            _autoTestStage = 21;
                            LogInfo("[AiTeammate][AutoTest] Stage 20 -> Back at MainMenu, opening Multiplayer Submenu for Load");
                            mainMenu.OpenMultiplayerSubmenu();
                        }
                        return;
                    }
                    if (_autoTestStage == 21)
                    {
                        NMultiplayerSubmenu subMenu = FindNodeOfType<NMultiplayerSubmenu>(game);
                        if (subMenu != null && subMenu.IsVisibleInTree())
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            _autoTestStage = 22;
                            LogInfo("[AiTeammate][AutoTest] Stage 21 -> Calling NMultiplayerSubmenu.StartLoad(null)");
                            MethodInfo mStartLoad = AccessTools.Method(typeof(NMultiplayerSubmenu), "StartLoad", new Type[] { typeof(NButton) });
                            if (mStartLoad != null) mStartLoad.Invoke(subMenu, new object[] { null });
                        }
                        return;
                    }
                    if (_autoTestStage == 22)
                    {
                        NMultiplayerLoadGameScreen loadScreen = FindNodeOfType<NMultiplayerLoadGameScreen>(game);
                        if (loadScreen != null && loadScreen.IsVisibleInTree())
                        {
                            FieldInfo fLobby = typeof(NMultiplayerLoadGameScreen).GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            LoadRunLobby lobby = fLobby != null ? fLobby.GetValue(loadScreen) as LoadRunLobby : null;
                            int expectedLobbyPlayers = (lobby != null && lobby.Run != null && lobby.Run.Players != null && lobby.Run.Players.Count >= 2) ? lobby.Run.Players.Count : 2;
                            bool allLobbyBotsReady = lobby != null && lobby.Players != null && lobby.Players.Count >= expectedLobbyPlayers;
                            if (allLobbyBotsReady)
                            {
                                for (int lpi = 0; lpi < lobby.Players.Count; lpi++)
                                {
                                    var lp = lobby.Players[lpi];
                                    if (lp.id >= 2UL && !lobby.IsPlayerReady(lp.id))
                                    {
                                        allLobbyBotsReady = false;
                                        break;
                                    }
                                }
                            }
                            if (allLobbyBotsReady)
                            {
                                _autoTestNextActionAt = now + ActionDelay(2.0);
                                _autoTestStage = 23;
                                LogInfo("[AiTeammate][AutoTest] Stage 22 -> LoadRunLobby P2 ready! Pressing Embark");
                                MethodInfo mEmbark = AccessTools.Method(typeof(NMultiplayerLoadGameScreen), "OnEmbarkPressed", new Type[] { typeof(NButton) });
                                if (mEmbark != null) mEmbark.Invoke(loadScreen, new object[] { null });
                            }
                        }
                        return;
                    }
                    if (_autoTestStage == 23)
                    {
                        RunState rsLoaded = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                        CombatManager cmLoaded = CombatManager.Instance;
                        CombatState csLoaded = cmLoaded != null ? cmLoaded.DebugOnlyGetState() : null;
                        if (rsLoaded != null && cmLoaded != null && cmLoaded.IsInProgress && csLoaded != null && csLoaded.Players != null && csLoaded.Players.Count == 2)
                        {
                            _autoTestStage = 24;
                            ulong localId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0UL;
                            LogInfo(string.Format("[AiTeammate][AutoTest] SAVE_LOAD_RESUMED_OK round={0} floor={1} players=2 localNetId={2}",
                                csLoaded.RoundNumber, rsLoaded.TotalFloor, localId));
                        }
                        return;
                    }
                    return;
                }

                string turnsEnv = System.Environment.GetEnvironmentVariable("AITEAMMATE_AUTO_TEST_DUO_TURNS");
                int targetTurns = 0;
                int.TryParse(turnsEnv ?? "0", out targetTurns);
                bool climbEnv = System.Environment.GetEnvironmentVariable("AITEAMMATE_DUAL_AI_CLIMB") == "1"
                    || System.Environment.GetEnvironmentVariable("AITEAMMATE_DUAL_AI_AUTOCLIMB") == "1";
                bool autoClimbEnabled = climbEnv || (!saveLoadTest && targetTurns == 0);

                if (autoClimbEnabled && _autoTestStage >= 5)
                {
                    if (TickDualAiAutoClimb(now))
                    {
                        return;
                    }
                }

                if (targetTurns >= 2 && (_autoTestStage >= 5 && _autoTestStage <= 8))
                {
                    CombatManager cm = CombatManager.Instance;
                    CombatState cs = cm != null ? cm.DebugOnlyGetState() : null;
                    if (cm == null || cs == null || !cm.IsInProgress)
                    {
                        if (_autoTestStage >= 6)
                        {
                            _autoTestStage = 9;
                            LogInfo("[AiTeammate][AutoTest] TURN_MULTI_COMPLETED combat_ended=true");
                        }
                        return;
                    }

                    Player p1 = (cs.Players != null && cs.Players.Count >= 1) ? cs.Players[0] : null;
                    Player p2 = (cs.Players != null && cs.Players.Count >= 2) ? cs.Players[1] : null;
                    int p1En = (p1 != null && p1.PlayerCombatState != null) ? p1.PlayerCombatState.Energy : -1;
                    int p2En = (p2 != null && p2.PlayerCombatState != null) ? p2.PlayerCombatState.Energy : -1;
                    int p1Hand = (p1 != null && p1.PlayerCombatState != null && p1.PlayerCombatState.Hand != null && p1.PlayerCombatState.Hand.Cards != null)
                        ? p1.PlayerCombatState.Hand.Cards.Count : 0;
                    int p2Hand = (p2 != null && p2.PlayerCombatState != null && p2.PlayerCombatState.Hand != null && p2.PlayerCombatState.Hand.Cards != null)
                        ? p2.PlayerCombatState.Hand.Cards.Count : 0;

                    bool isPlayPhase = !cm.PlayerActionsDisabled && cs.CurrentSide == CombatSide.Player;
                    if (_autoTestStage == 5 && cs.RoundNumber == 1 && isPlayPhase && EndTurnHandlerFallbackPatch.IsP1TurnActive() && p1Hand > 0)
                    {
                        _autoTestNextActionAt = now + ActionDelay(1.5);
                        _autoTestStage = 6;
                        LogInfo(string.Format("[AiTeammate][AutoTest] Stage 5 -> P1-first ending Turn 1 (p1Hand={0}, round={1})", p1Hand, cs.RoundNumber));
                        EndTurnHandlerFallbackPatch.Submit("auto-test-turn-1-p1-first");
                        return;
                    }

                    if (_autoTestStage == 6 && cs.RoundNumber >= 2 && isPlayPhase && EndTurnHandlerFallbackPatch.IsP1TurnActive() && p1Hand > 0 && p1En > 0)
                    {
                        if (saveLoadTest && !_saveLoadTriggered)
                        {
                            _saveLoadTriggered = true;
                            _autoTestStage = 20;
                            _autoTestNextActionAt = now + ActionDelay(2.5);
                            LogInfo("[AiTeammate][AutoTest] TURN_2_REACHED -> Triggering SaveRun + ReturnToMainMenu for Save/Load E2E");
                            try
                            {
                                RunState rsSave = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                                if (SaveManager.Instance != null && rsSave != null && rsSave.CurrentRoom != null)
                                {
                                    SaveManager.Instance.SaveRun(rsSave.CurrentRoom, false);
                                }
                                game.ReturnToMainMenu();
                            }
                            catch (Exception exSl)
                            {
                                GD.PrintErr("[AiTeammate][AutoTest] SaveAndQuit exception: " + exSl);
                            }
                            return;
                        }
                        if (targetTurns == 2)
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            _autoTestStage = 9;
                            LogInfo(string.Format("[AiTeammate][AutoTest] TURN_2_REACHED round={0} p1En={1} p1Hand={2} p2En={3} p2Hand={4}",
                                cs.RoundNumber, p1En, p1Hand, p2En, p2Hand));
                            EndTurnHandlerFallbackPatch.Submit("auto-test-turn-2");
                            LogInfo("[AiTeammate][AutoTest] TURN_2_COMPLETED round=" + cs.RoundNumber);
                            return;
                        }
                        if (p2 != null && cm.IsPlayerReadyToEndTurn(p2))
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            _autoTestStage = 7;
                            LogInfo(string.Format("[AiTeammate][AutoTest] TURN_2_REACHED round={0} p1En={1} p1Hand={2} p2En={3} p2Hand={4} p2ReadyFirst=true",
                                cs.RoundNumber, p1En, p1Hand, p2En, p2Hand));
                            EndTurnHandlerFallbackPatch.Submit("auto-test-turn-2-p2-first");
                            return;
                        }
                    }

                    if (_autoTestStage == 7 && cs.RoundNumber >= 3 && isPlayPhase && EndTurnHandlerFallbackPatch.IsP1TurnActive() && p1Hand > 0 && p1En > 0)
                    {
                        _autoTestNextActionAt = now + ActionDelay(1.5);
                        _autoTestStage = 8;
                        LogInfo(string.Format("[AiTeammate][AutoTest] TURN_3_REACHED round={0} p1En={1} p1Hand={2} p2En={3} p2Hand={4}",
                            cs.RoundNumber, p1En, p1Hand, p2En, p2Hand));
                        EndTurnHandlerFallbackPatch.Submit("auto-test-turn-3-p1-first");
                        return;
                    }

                    if (_autoTestStage == 8 && cs.RoundNumber >= 4 && isPlayPhase && EndTurnHandlerFallbackPatch.IsP1TurnActive())
                    {
                        _autoTestNextActionAt = now + ActionDelay(1.5);
                        _autoTestStage = 9;
                        LogInfo(string.Format("[AiTeammate][AutoTest] TURN_4_REACHED round={0} TURN_MULTI_COMPLETED=true", cs.RoundNumber));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _autoTestNextActionAt = Time.GetTicksMsec() / 1000.0 + ActionDelay(2.0);
                GD.PrintErr("[AiTeammate][AutoTest] exception: " + ex);
            }
        }

        private static int _p1CurrentRoundNumber = -1;
        private static long _p1PlayPhaseEnteredTicks = 0;
        private static CardModel _p1LastPlayedCardInstance = null;
        private static int _p1LastPlayedCardRound = -1;
        private static long _p1LastPlayedCardTicks = 0;

        private static long _p1LastUndoTurnTicks = 0;
        private static int _p1LastUndoRound = -1;
        private static double _p2NativeNextActionAt = 0.0;
        // Directive #5.332 (C-5): Per-bot last-played card and yield cooldown tracking to prevent cross-AI interference.
        private static readonly Dictionary<ulong, CardModel> _p2LastPlayedCardInstanceByBot = new Dictionary<ulong, CardModel>();
        private static readonly Dictionary<ulong, int> _p2LastPlayedCardRoundByBot = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, long> _p2LastPlayedCardTicksByBot = new Dictionary<ulong, long>();
        private static int _p1LastPotionRound = -1;
        private static long _p1LastPotionTicks = 0;
        private static int _p2LastPotionRound = -1;
        private static long _p2LastPotionTicks = 0;
        private static readonly Dictionary<ulong, int> _p2YieldedRoundByBot = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, long> _p2YieldStartTicksByBot = new Dictionary<ulong, long>();
        private static readonly Dictionary<ulong, int> _p2YieldLoggedRoundByBot = new Dictionary<ulong, int>();
        private static int _lastTeamLethalLoggedRound = -1;

        private static void ClearAllP2PerBotCooldowns()
        {
            _p2LastPlayedCardInstanceByBot.Clear();
            _p2LastPlayedCardRoundByBot.Clear();
            _p2LastPlayedCardTicksByBot.Clear();
            _p2YieldedRoundByBot.Clear();
            _p2YieldStartTicksByBot.Clear();
            _p2YieldLoggedRoundByBot.Clear();
        }

        private static void RecordP2LastPlayedCard(ulong botNetId, CardModel card, int round, long ticks)
        {
            if (botNetId == 0UL) return;
            _p2LastPlayedCardInstanceByBot[botNetId] = card;
            _p2LastPlayedCardRoundByBot[botNetId] = round;
            _p2LastPlayedCardTicksByBot[botNetId] = ticks;
        }

        private static void GetP2LastPlayedCard(ulong botNetId, out CardModel card, out int round, out long ticks)
        {
            card = null;
            round = -1;
            ticks = 0L;
            if (botNetId == 0UL) return;
            _p2LastPlayedCardInstanceByBot.TryGetValue(botNetId, out card);
            if (!_p2LastPlayedCardRoundByBot.TryGetValue(botNetId, out round)) round = -1;
            _p2LastPlayedCardTicksByBot.TryGetValue(botNetId, out ticks);
        }

        private static bool IsBotLastPlayedCardInCooldown(ulong botNetId, CardModel card, int round, long nowTicks)
        {
            if (botNetId == 0UL || card == null) return false;
            CardModel lastCard;
            int lastRound;
            long lastTicks;
            GetP2LastPlayedCard(botNetId, out lastCard, out lastRound, out lastTicks);
            return object.ReferenceEquals(card, lastCard) && lastRound == round && (nowTicks - lastTicks) < 1200;
        }

        private static bool HasAnyBotYieldedInRound(int round)
        {
            foreach (KeyValuePair<ulong, int> kv in _p2YieldedRoundByBot)
            {
                if (kv.Value == round) return true;
            }
            return false;
        }

        public static bool IsBotInEndTurnBackoff(ulong botNetId, double nowSec)
        {
            return botNetId != 0UL && nowSec < GetP2EndTurnBackoffUntil(botNetId);
        }
        // Directive #5.170 Task 1.4: retry backoff. The old loop re-enqueued the SAME cancelled card
        // every 0.55s forever (30.9 MB of log spam on Turn 9). A card that fails to leave the hand
        // three times in one round is treated as blocked for that round; the engine then either picks
        // another card or cleanly ends the turn.
        private static CardModel _p2BlockedCardInstance = null;
        private static int _p2BlockedCardRound = -1;
        private static int _p2BlockedCardCount = 0;
        // Directive #5.188 T4.5: stale-turn end-turn storm guard. When the native turn number and
        // CombatState.RoundNumber drift apart, every EndPlayerTurnAction we build is rejected by the
        // game with "Ignoring end turn action" - yet the action still *completes*, so the postfix
        // marks the turn settled and the P2 driver immediately re-arms. Live batch run 3 (floor 7,
        // 2026-11-22 17:42) enqueued 157 rejected end-turn actions in 60s until the watchdog fired.
        // Observing the same turn number N times in a row with no state change now backs the driver
        // off instead of spinning.
        // #5.213: the stale-turn guard / cooldown was a single process-wide pair. In 3P/4P a
        // cooldown earned by one bot silenced all other bots. Keep one guard per owner.
        private static readonly object P2EndTurnBackoffLock = new object();
        private static readonly Dictionary<ulong, EndTurnRepeatGuard> _p2EndTurnGuardByBot = new Dictionary<ulong, EndTurnRepeatGuard>();
        private static readonly Dictionary<ulong, double> _p2EndTurnBackoffUntilByBot = new Dictionary<ulong, double>();
        private static readonly Dictionary<ulong, double> _p2EndTurnBackoffReportedAtByBot = new Dictionary<ulong, double>();
        private static readonly Dictionary<ulong, int> _headlessEndTurnBackoffFramesByBot = new Dictionary<ulong, int>();
        private const int EndTurnRepeatBackoffLimit = 3;
        private const double EndTurnRepeatBackoffSeconds = 5.0;
        private static int _p2BlockedCardLoggedRound = -1;

        public static bool TryConsumeHeadlessEndTurnBackoffFrame(ulong netId)
        {
            lock (P2EndTurnBackoffLock)
            {
                int rem;
                if (_headlessEndTurnBackoffFramesByBot.TryGetValue(netId, out rem) && rem > 0)
                {
                    if (rem <= 1) _headlessEndTurnBackoffFramesByBot.Remove(netId);
                    else _headlessEndTurnBackoffFramesByBot[netId] = rem - 1;
                    return true;
                }
                return false;
            }
        }

        private static EndTurnRepeatGuard GetP2EndTurnGuard(ulong netId)
        {
            lock (P2EndTurnBackoffLock)
            {
                EndTurnRepeatGuard guard;
                if (!_p2EndTurnGuardByBot.TryGetValue(netId, out guard))
                {
                    guard = new EndTurnRepeatGuard(EndTurnRepeatBackoffLimit);
                    _p2EndTurnGuardByBot[netId] = guard;
                }
                return guard;
            }
        }

        public static int GetP2EndTurnRepeatCount(ulong netId)
        {
            return GetP2EndTurnGuard(netId).Count;
        }

        public static double GetP2EndTurnBackoffUntil(ulong netId)
        {
            lock (P2EndTurnBackoffLock)
            {
                double until;
                return _p2EndTurnBackoffUntilByBot.TryGetValue(netId, out until) ? until : 0.0;
            }
        }


        private const int P2BlockedCardLimit = 3;

        public static bool IsCardApplyingVulnerable(CardModel c)
        {
            if (c == null || c.Id == null) return false;
            try
            {
                if (c.DynamicVars != null)
                {
                    if ((c.DynamicVars.ContainsKey("VulnerablePower") && c.DynamicVars["VulnerablePower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Vulnerable") && c.DynamicVars["Vulnerable"].BaseValue > 0))
                    {
                        return true;
                    }
                }
            }
            catch { }
            string u = c.Id.Entry.ToUpperInvariant();
            return u.Contains("BASH") || u.Contains("UPPERCUT") || u.Contains("TERROR") ||
                   u.Contains("SHOCKWAVE") || u.Contains("TRIP") || u.Contains("VULNERABLE") ||
                   u.Contains("CRUSH_UNDER") || u.Contains("IMPALE");
        }

        public static bool IsDebuffOrSetupCard(CardModel c)
        {
            if (c == null || c.Id == null) return false;
            if (IsCardApplyingVulnerable(c)) return true;
            string u = c.Id.Entry.ToUpperInvariant();
            if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly ||
                c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer ||
                c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies)
            {
                return true;
            }
            try
            {
                if (c.DynamicVars != null)
                {
                    if ((c.DynamicVars.ContainsKey("VulnerablePower") && c.DynamicVars["VulnerablePower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Vulnerable") && c.DynamicVars["Vulnerable"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("WeakPower") && c.DynamicVars["WeakPower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Weak") && c.DynamicVars["Weak"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("StrengthPower") && c.DynamicVars["StrengthPower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Strength") && c.DynamicVars["Strength"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("ImpaledPower") && c.DynamicVars["ImpaledPower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Impaled") && c.DynamicVars["Impaled"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("DexterityPower") && c.DynamicVars["DexterityPower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Dexterity") && c.DynamicVars["Dexterity"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("FocusPower") && c.DynamicVars["FocusPower"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Focus") && c.DynamicVars["Focus"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Energy") && c.DynamicVars["Energy"].BaseValue > 0) ||
                        (c.DynamicVars.ContainsKey("Cards") && c.DynamicVars["Cards"].BaseValue > 0))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return u.Contains("BASH") || u.Contains("NEUTRALIZE") || u.Contains("UPPERCUT") ||
                   u.Contains("CLOTHESLINE") || u.Contains("TERROR") || u.Contains("SHOCKWAVE") ||
                   u.Contains("TRIP") || u.Contains("BLIND") || u.Contains("SUCKER_PUNCH") ||
                   u.Contains("WEAK") || u.Contains("VULNERABLE") || u.Contains("SPOT_WEAKNESS") ||
                   u.Contains("TAG_TEAM") || u.Contains("CRUSH_UNDER") || u.Contains("CRESCENT") ||
                   u.Contains("IMPALE") || u.Contains("BRACE") ||
                   u.Contains("BELIEVE") || u.Contains("COORDINATE") || u.Contains("RALLY") ||
                   u.Contains("ENERGY") || u.Contains("DRAW") || u.Contains("BATTLE_TRANCE") ||
                   u.Contains("OFFERING") || u.Contains("ADRENALINE");
        }

        public static bool IsCurseOrStatusOrUnplayableCard(CardModel card)
        {
            if (card == null) return true;
            try
            {
                if (card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse ||
                    card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status)
                {
                    return true;
                }
            }
            catch { }
            try
            {
                if (card.Id != null)
                {
                    string u = card.Id.ToString().ToUpperInvariant();
                    if (u.Contains("ASCENDERS_BANE") ||
                        u.Contains("CURSE_OF_THE_BELL") ||
                        u.Contains("NECRONOMICURSE"))
                    {
                        return true;
                    }
                }
            }
            catch { }
            try
            {
                if (LearnedValueStore.CardHasUnplayable(card))
                {
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static string ExtractPrefsPromptText(object prefs)
        {
            if (prefs == null) return "";
            string combined = "";
            try
            {
                PropertyInfo pPrompt = AccessTools.Property(prefs.GetType(), "Prompt");
                object loc = pPrompt != null ? pPrompt.GetValue(prefs, null) : null;
                if (loc != null)
                {
                    try
                    {
                        PropertyInfo pKey = AccessTools.Property(loc.GetType(), "LocEntryKey");
                        if (pKey != null)
                        {
                            object k = pKey.GetValue(loc, null);
                            if (k != null) combined += " " + k.ToString();
                        }
                    }
                    catch { }
                    try
                    {
                        MethodInfo mFormatted = AccessTools.Method(loc.GetType(), "GetFormattedText");
                        if (mFormatted != null)
                        {
                            object txt = mFormatted.Invoke(loc, null);
                            if (txt != null) combined += " " + txt.ToString();
                        }
                    }
                    catch { }
                    try
                    {
                        MethodInfo mRaw = AccessTools.Method(loc.GetType(), "GetRawText");
                        if (mRaw != null)
                        {
                            object txt = mRaw.Invoke(loc, null);
                            if (txt != null) combined += " " + txt.ToString();
                        }
                    }
                    catch { }
                    try
                    {
                        string s = loc.ToString();
                        if (!string.IsNullOrEmpty(s)) combined += " " + s;
                    }
                    catch { }
                }
            }
            catch { }
            return combined.Trim().ToLowerInvariant();
        }

        public static string DetectHandSelectionPurposeFromText(string modeStr, string promptStr)
        {
            string m = string.IsNullOrEmpty(modeStr) ? "" : modeStr.ToLowerInvariant();
            string p = string.IsNullOrEmpty(promptStr) ? "" : promptStr.ToLowerInvariant();

            if (m.Contains("upgrade") || p.Contains("upgrade") || p.Contains("升级")) return "upgrade";
            if (m.Contains("exhaust") || p.Contains("exhaust") || p.Contains("消耗")) return "exhaust";
            if (m.Contains("discard") || p.Contains("discard") || p.Contains("弃")) return "discard";
            if (p.Contains("add") || p.Contains("return") || p.Contains("retain") ||
                p.Contains("copy") || p.Contains("duplicate") || p.Contains("clone") ||
                p.Contains("create") || p.Contains("复制") || p.Contains("保留") ||
                p.Contains("回手") || p.Contains("生成") || p.Contains("创生"))
            {
                return "add_to_hand";
            }
            return "add_to_hand";
        }

        public static string DetectHandSelectionPurpose(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand handUi)
        {
            if (handUi == null) return "add_to_hand";
            string modeStr = "";
            string promptStr = "";
            try { modeStr = handUi.CurrentMode.ToString().ToLowerInvariant(); } catch { }
            try
            {
                FieldInfo fPrefs = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand), "_prefs");
                object prefs = fPrefs != null ? fPrefs.GetValue(handUi) : null;
                promptStr = ExtractPrefsPromptText(prefs);
            }
            catch { }

            return DetectHandSelectionPurposeFromText(modeStr, promptStr);
        }

        public static CardModel SelectBestHandCardForPurpose(CombatState cs, Player actor, IReadOnlyList<CardModel> cards, string purpose, int remEnergy)
        {
            if (cards == null || cards.Count == 0) return null;
            string p = string.IsNullOrEmpty(purpose) ? "discard" : purpose;
            CardModel best = null;
            double bestScore = double.MinValue;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                if (c == null) continue;
                double sc = LearnedValueStore.ScoreInCombatCardChoice(cs, actor, c, p, remEnergy);
                if (best == null || sc > bestScore)
                {
                    best = c;
                    bestScore = sc;
                }
            }
            return best;
        }

        public static bool ShouldWaitForP2BeforeP1(
            bool p2AliveAndActing,
            bool solverDeployedThisTurn,
            bool p2YieldedThisRound,
            bool p1HasOpener,
            bool p2HasOpener,
            long waitElapsedMs,
            long maxWaitMs)
        {
            if (!p2AliveAndActing || solverDeployedThisTurn || p2YieldedThisRound || waitElapsedMs >= maxWaitMs)
            {
                return false;
            }
            if (p1HasOpener && !p2HasOpener)
            {
                return false;
            }
            return true;
        }

        public static bool ShouldPreferTeamRestHeal(double p1HpRatio, double p2HpRatio)
        {
            // #5.186 Task 2: matches the recalibrated campfire evaluator (QuestSemantics). The old
            // 0.60 / 0.55 gates made the route + fallback bias prefer a heal at 35-45 HP even when a
            // real upgrade was available; the evaluator now sleeps only below ~38%.
            double minTeamHpRatio = Math.Min(p1HpRatio, p2HpRatio);
            return minTeamHpRatio < 0.42 || p2HpRatio <= 0.38;
        }

        private static int _restAttemptFloor = -1;
        private static readonly HashSet<string> _blacklistedRestOptions = new HashSet<string>();
        private static string _lastRestAttemptKey = null;
        private static int _lastRestAttemptCount = 0;

        public sealed class RestOptionMeta
        {
            public string Kind;
            public bool IsEnabled = true;
        }

        public static int CountUpgradableDeckCards(Player player)
        {
            if (player == null || player.Deck == null || player.Deck.Cards == null) return 0;
            int cnt = 0;
            for (int i = 0; i < player.Deck.Cards.Count; i++)
            {
                CardModel c = player.Deck.Cards[i];
                if (c != null && c.IsUpgradable && !c.IsUpgraded) cnt++;
            }
            return cnt;
        }

        public static int SelectBestRestSiteOptionIndex(
            IReadOnlyList<MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption> localOpts,
            double p1HpRatio,
            double p2HpRatio,
            int upgradableCount,
            HashSet<string> blacklistedKeys,
            out string chosenKind,
            out List<string> candidateKinds)
        {
            // Legacy (player-less) entry point - kept verbatim for callers/tests that only have HP%.
            return SelectBestRestSiteOptionIndex(
                localOpts, null, null, null, p1HpRatio, p2HpRatio, upgradableCount, 0.0,
                blacklistedKeys, out chosenKind, out candidateKinds);
        }

        // Directive #5.173 Task 3: P1 rest-site selection now runs through the SAME shared evaluator
        // P2 uses, so every one of the 11 RestSiteOption kinds (Hatch/Evolve/Lift/Dig/Cook/Kindle/
        // Clone/Restore included) is priced instead of silently collapsing to "Heal vs Smith".
        public static int SelectBestRestSiteOptionIndex(
            IReadOnlyList<MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption> localOpts,
            Player p1,
            Player p2,
            IRunState run,
            double p1HpRatio,
            double p2HpRatio,
            int upgradableCount,
            double bestUpgradeValue,
            HashSet<string> blacklistedKeys,
            out string chosenKind,
            out List<string> candidateKinds)
        {
            chosenKind = "Option0";
            candidateKinds = new List<string>();
            if (localOpts == null || localOpts.Count == 0) return -1;

            var cands = new List<RestSiteOptionCandidate>();
            for (int i = 0; i < localOpts.Count; i++)
            {
                var opt = localOpts[i];
                if (opt == null) continue;
                string typeName = opt.GetType().Name;
                string kind = RestSiteDecisionEvaluator.NormalizeKind(typeName);
                bool isEnabled = true;
                try { isEnabled = opt.IsEnabled; } catch { }
                if (!isEnabled) continue;
                string key = _restAttemptFloor + ":" + i + ":" + kind;
                if (blacklistedKeys != null && blacklistedKeys.Contains(key))
                {
                    candidateKinds.Add(kind);
                    continue;
                }
                candidateKinds.Add(kind);
                var cand = new RestSiteOptionCandidate(i, kind, isEnabled);
                cand.OptionId = SafeRestOptionId(opt);
                cands.Add(cand);
            }

            if (cands.Count == 0) return -1;
            if (bestUpgradeValue <= 0.0) bestUpgradeValue = RestSiteDecisionEvaluator.EstimateBestUpgradeValue(p1);
            string picked;
            int p1HpNow = (p1 != null && p1.Creature != null) ? p1.Creature.CurrentHp : -1;
            int idx = RestSiteDecisionEvaluator.SelectBestIndex(
                cands, p1, p2, run, p1HpRatio, p2HpRatio, upgradableCount, bestUpgradeValue, out picked,
                RestSiteDecisionEvaluator.IsBossAhead(run), p1HpNow);
            if (idx >= 0) chosenKind = picked;
            return idx;
        }

        static string SafeRestOptionId(object opt)
        {
            try
            {
                PropertyInfo idProp = AccessTools.Property(opt.GetType(), "OptionId");
                if (idProp == null) return null;
                object v = idProp.GetValue(opt, null);
                return v == null ? null : v.ToString();
            }
            catch { return null; }
        }

        public static int SelectBestRestSiteOptionFromMeta(
            IList<RestOptionMeta> metas,
            double p1HpRatio,
            double p2HpRatio,
            int upgradableCount,
            HashSet<string> blacklistedKeys,
            int floor,
            out string chosenKind,
            out List<string> candidateKinds)
        {
            chosenKind = "Option0";
            candidateKinds = new List<string>();
            if (metas == null || metas.Count == 0) return -1;

            // #5.173: score through the shared evaluator (player-less: empty relic/quest state), but
            // keep the ORIGINAL Kind label in the blacklist key and in chosenKind - #5.149 asserts
            // "Heal"/"Smith" verbatim.
            double bestRestScore = double.MinValue;
            int chosenIdx = -1;
            for (int i = 0; i < metas.Count; i++)
            {
                var m = metas[i];
                if (m == null || !m.IsEnabled) continue;
                string optKind = m.Kind ?? "Unknown";
                if (optKind == "Smith" && upgradableCount <= 0) continue;
                string key = floor + ":" + i + ":" + optKind;
                if (blacklistedKeys != null && blacklistedKeys.Contains(key)) continue;

                candidateKinds.Add(optKind);
                RunState restRs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                bool beforeBoss = RestSiteDecisionEvaluator.IsBossAhead(restRs);
                int restActIdx = (restRs != null) ? restRs.CurrentActIndex : 0;
                bool isCoopRest = (restRs != null && restRs.Players != null && restRs.Players.Count >= 2);
                int restMissingHp = -1;
                int restFullHeal = -1;
                if (restRs != null && restRs.Players != null && restRs.Players.Count >= 1)
                {
                    Player p1Rest = FlowCoordinator.GetPlayer1();
                    if (p1Rest == null)
                    {
                        p1Rest = restRs.Players[0];
                    }
                    if (p1Rest != null && p1Rest.Creature != null && p1Rest.Creature.MaxHp > 0)
                    {
                        restMissingHp = Math.Max(0, p1Rest.Creature.MaxHp - p1Rest.Creature.CurrentHp);
                        int hAct, hNom, hExt;
                        AiTeammate.AlphaDefect.AlphaDefectMacroObs.ComputeRestHealInfo(p1Rest, out hAct, out hNom, out hExt);
                        restFullHeal = Math.Max(1, hNom + hExt);
                    }
                }
                double sc = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState(
                    optKind, RestSiteState.Empty(), p1HpRatio, p2HpRatio, upgradableCount, 0.0, beforeBoss, -1, restActIdx,
                    restMissingHp, restFullHeal, isCoopRest);
                if (sc <= -999.0) continue;
                if (sc > bestRestScore)
                {
                    bestRestScore = sc;
                    chosenIdx = i;
                    chosenKind = optKind;
                }
            }

            if (chosenIdx < 0)
            {
                // Fallback: pick first enabled non-Smith option, or any enabled option
                for (int i = 0; i < metas.Count; i++)
                {
                    var m = metas[i];
                    if (m != null && m.IsEnabled && m.Kind != "Smith")
                    {
                        chosenIdx = i;
                        chosenKind = m.Kind ?? "Fallback";
                        candidateKinds.Add(chosenKind);
                        break;
                    }
                }
            }
            return chosenIdx;
        }

        private static bool HasEnemyMissingVulnerable(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                bool hasVuln = false;
                if (e.Powers != null)
                {
                    for (int pi = 0; pi < e.Powers.Count; pi++)
                    {
                        var pw = e.Powers[pi];
                        if (pw != null && pw.Amount > 0 && pw.GetType().Name.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hasVuln = true;
                            break;
                        }
                    }
                }
                if (!hasVuln) return true;
            }
            return false;
        }

        public static bool HasPlayableVulnerableCard(CombatState cs, Player player)
        {
            if (cs == null || player == null || player.PlayerCombatState == null) return false;
            if (player.PlayerCombatState.Hand == null || player.PlayerCombatState.Hand.Cards == null) return false;
            if (!HasEnemyMissingVulnerable(cs)) return false;
            var cards = player.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel hc = cards[i];
                if (hc == null) continue;
                if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, player)) continue;
                if (IsCardApplyingVulnerable(hc)) return true;
            }
            return false;
        }

        public static bool IsKillRewardCard(CardModel c)
        {
            if (c == null || c.Id == null) return false;
            string u = c.Id.Entry.ToUpperInvariant();
            return u.Contains("FEED") || u.Contains("RITUAL_DAGGER") ||
                   u.Contains("LESSON_LEARNED") || u.Contains("HAND_OF_GREED");
        }

        public static bool HasPlayableKillRewardCard(CombatState cs, Player p1, out int maxKillRewardDmg)
        {
            maxKillRewardDmg = 0;
            if (cs == null || p1 == null || p1.PlayerCombatState == null) return false;
            if (p1.PlayerCombatState.Hand == null || p1.PlayerCombatState.Hand.Cards == null) return false;
            var cards = p1.PlayerCombatState.Hand.Cards;
            bool found = false;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel hc = cards[i];
                if (hc == null || !IsKillRewardCard(hc)) continue;
                if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, p1)) continue;
                found = true;
                try
                {
                    int est = (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(hc, p1, null, 1, null, 0, cs));
                    if (est > maxKillRewardDmg) maxKillRewardDmg = est;
                }
                catch { }
            }
            return found;
        }

        private static bool WouldStepKillEnemy(CombatState cs, Player actor, NativePlannedAction step, bool holdKillAll, int p1KillRewardDmg)
        {
            if (cs == null || step == null || step.Action == null) return false;
            if (!holdKillAll && p1KillRewardDmg <= 0) return false;
            if (step.Action.Kind == "use_potion" && step.PotionModel != null)
            {
                if (!holdKillAll) return false;
                if (step.TargetCreature != null && step.TargetCreature.IsMonster && step.TargetCreature.IsAlive)
                {
                    string pu = step.PotionModel.Id != null ? step.PotionModel.Id.Entry.ToUpperInvariant() : "";
                    if (pu.Contains("FIRE") || pu.Contains("EXPLOSIVE") || pu.Contains("ATTACK") || pu.Contains("POISON") || pu.Contains("BLOOD"))
                        return true;
                }
                return false;
            }
            if (step.Action.Kind != "play_card" || step.CardModel == null) return false;
            CardModel card = step.CardModel;
            if (card.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && !holdKillAll) return false;

            var enemies = cs.Enemies;
            if (enemies == null) return false;
            bool isAoe = card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies ||
                       card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.RandomEnemy;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                if (!isAoe && step.TargetCreature != null && !object.ReferenceEquals(step.TargetCreature, e)) continue;
                if (!isAoe && step.TargetCreature == null) continue;

                double dmg = 0.0;
                try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, e, 1, null, 0, cs); } catch { }
                int effHp = e.CurrentHp + Math.Max(0, e.Block);
                if (dmg >= effHp && effHp > 0) return true;
                if (!holdKillAll && p1KillRewardDmg > 0 && effHp <= p1KillRewardDmg && dmg > 0) return true;
            }
            return false;
        }

        private static bool HasPlayableOpenerOrDebuff(CombatState cs, Player player)
        {
            if (cs == null || player == null || player.PlayerCombatState == null) return false;
            if (player.PlayerCombatState.Hand == null || player.PlayerCombatState.Hand.Cards == null) return false;
            var cards = player.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel hc = cards[i];
                if (hc == null) continue;
                if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, player)) continue;
                if (IsDebuffOrSetupCard(hc)) return true;
            }
            return false;
        }

        internal static bool IsAllowedOpenerInterleaveCard(CardModel card, bool teammateHasPlayableWeak)
        {
            if (card == null) return false;
            if (card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && !IsDebuffOrSetupCard(card))
            {
                return false;
            }
            if (teammateHasPlayableWeak && NativeTacticalRlEngine.IsPureVanillaBlockSkill(card))
            {
                return false;
            }
            return true;
        }

        private static bool HasAnyTeammatePlayableWeakOrAtkDown(CombatState cs, CombatManager cm, Player excludeBot, bool isHumanP1Rendered)
        {
            if (cs == null || cm == null || cs.Players == null) return false;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player mate = cs.Players[i];
                if (mate == null || mate == excludeBot || mate.Creature == null) continue;
                bool isAiMate = LocalSquadManager5_209.IsAiBot(mate) || (!isHumanP1Rendered && mate.NetId == 1UL);
                if (!isAiMate) continue;
                var snap = CoopPhaseScheduler5_232.BuildPlayerSnapshot(cs, cm, mate);
                if (snap.IsAlive && !snap.IsReadyToEndTurn && snap.HasPlayableWeakOrAtkDown)
                {
                    return true;
                }
            }
            return false;
        }

        // #5.188 Task 4: stuck-turn recovery bookkeeping.
        private static double _stuckActionsSince = 0.0;
        private static int _stuckActionsRecoveries = 0;

        /// <summary>
        /// #5.188 Task 4: last-resort recovery for a combat that is legally in P1's play phase but
        /// permanently gated by `CombatManager.PlayerActionsDisabled`.
        ///
        /// Root cause seen on 22-11 (SILENT+FOOL, act 0 floor 15): ForceEndTurnForPlayer2 fired
        /// while P1 still had a PlayCardAction in flight. P1's action then completed *after* our
        /// EndTurn + control restore, and the flag stayed true while `p1-ready` stayed false —
        /// every subsequent TickP1AutoCombat bailed at the very first gate, so the run sat idle
        /// until the 90s watchdog. Clearing the stale flag re-opens P1's legal play phase; the
        /// strict preconditions (8s of a completely frozen board) make it unreachable during a
        /// normal turn, during an enemy turn, or while any UI owns the input.
        /// </summary>
        private static bool TryRecoverStuckCombatTurnState(double now)
        {
            if (!HeadlessClimbRuntime.EngineLive) return false;
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm == null || !cm.IsInProgress) { _stuckActionsSince = 0.0; return false; }
                if (!cm.PlayerActionsDisabled) { _stuckActionsSince = 0.0; return false; }

                RunState liveRs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                CombatState cs = cm.DebugOnlyGetState();
                Player p1 = (cs != null && cs.Players != null && cs.Players.Count >= 1) ? cs.Players[0] : null;
                Player p2 = (cs != null && cs.Players != null && cs.Players.Count >= 2) ? cs.Players[1] : null;

                var snap = new StuckTurnSnapshot();
                snap.InProgress = cm.IsInProgress;
                snap.OverOrEnding = cm.IsOverOrEnding;
                snap.PlayerActionsDisabled = cm.PlayerActionsDisabled;
                snap.EndingPlayerTurnPhaseOne = cm.EndingPlayerTurnPhaseOne;
                snap.EndingPlayerTurnPhaseTwo = cm.EndingPlayerTurnPhaseTwo;
                snap.EnemyTurnStarted = cm.IsEnemyTurnStarted;
                snap.PlayerSideActive = cs != null && cs.CurrentSide == MegaCrit.Sts2.Core.Combat.CombatSide.Player;
                snap.PlayPhase = RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null
                    && RunManager.Instance.ActionQueueSynchronizer.CombatState == MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase;
                snap.P1Alive = p1 != null && p1.Creature != null && p1.Creature.CurrentHp > 0;
                snap.P1ReadyToEndTurn = p1 != null && cm.IsPlayerReadyToEndTurn(p1);
                snap.P1ActionExecuting = TurnCoordinator.IsP1ActionExecuting;
                snap.P2PendingChoice = TurnCoordinator.P2PendingChoiceCount > 0;
                snap.QueueEmpty = RunManager.Instance != null && RunManager.Instance.ActionQueueSet != null
                    && RunManager.Instance.ActionQueueSet.IsEmpty;
                snap.P1QueueCount = p1 != null ? TurnCoordinator.GetActionQueueCount(p1.NetId) : 0;
                snap.P2QueueCount = p2 != null ? TurnCoordinator.GetActionQueueCount(p2.NetId) : 0;
                snap.P1ChoiceScreenActive = false;

                bool anyBotAliveUnready = false;
                if (cs != null && cs.Players != null)
                {
                    for (int bi = 0; bi < cs.Players.Count; bi++)
                    {
                        Player bp = cs.Players[bi];
                        if (bp != null && LocalSquadManager5_209.IsAiBot(bp) && bp.Creature != null && bp.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(bp))
                        {
                            anyBotAliveUnready = true;
                            break;
                        }
                    }
                }

                if (!TurnRecoveryPolicy.PreconditionsMet(snap) && (snap.P1Alive || !anyBotAliveUnready))
                {
                    _stuckActionsSince = 0.0;
                    return false;
                }

                // Cheap gates all passed: only now is the choice probe (which emits its own
                // p1-choice-check log line) worth paying for.
                if (snap.P1Alive && TurnCoordinator.IsPlayer1InChoiceScreen()) { _stuckActionsSince = 0.0; return false; }

                if (_stuckActionsSince <= 0.0)
                {
                    _stuckActionsSince = now;
                    return false;
                }
                double frozen = now - _stuckActionsSince;
                if (!TurnRecoveryPolicy.ShouldRecoverStuckActionsAllowDeadP1(snap, frozen, anyBotAliveUnready)) return false;

                _stuckActionsSince = 0.0;
                _stuckActionsRecoveries++;
                // The setter is non-public in this sts2 build (getter-only from C#).
                MethodInfo mSetDisabled = AccessTools.PropertySetter(typeof(CombatManager), "PlayerActionsDisabled");
                if (mSetDisabled == null) return false;
                mSetDisabled.Invoke(cm, new object[] { false });
                _p1PlayPhaseEnteredTicks = (long)Time.GetTicksMsec();
                _autoTestNextActionAt = now + ActionDelay(0.5);
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][AutoClimb] stuck-turn recovery #{0}: PlayerActionsDisabled cleared after {1:F1}s frozen (turn={2} side={3} p1Ready=False queues=0/0 localNet={4} p1Net={5})",
                    _stuckActionsRecoveries, frozen, cs != null ? cs.RoundNumber : -1,
                    cs != null ? cs.CurrentSide.ToString() : "unknown",
                    LocalContext.NetId.HasValue ? LocalContext.NetId.Value.ToString() : "null",
                    p1 != null ? p1.NetId.ToString() : "null"));
                return true;
            }
            catch { _stuckActionsSince = 0.0; return false; }
        }

        private static bool TryHandleP1HandCardSelection(double now, Player p1)
        {
            try
            {
                var crInst = MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance;
                var handUi = (crInst != null && GodotObject.IsInstanceValid(crInst) && crInst.Ui != null) ? crInst.Ui.Hand : null;
                if (handUi != null && GodotObject.IsInstanceValid(handUi) && handUi.IsInCardSelection)
                {
                    FieldInfo fConf = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand), "_selectModeConfirmButton");
                    Control confBtn = fConf != null ? fConf.GetValue(handUi) as Control : null;
                    if (confBtn != null && GodotObject.IsInstanceValid(confBtn) && confBtn.Visible)
                    {
                        PropertyInfo pEn = AccessTools.Property(confBtn.GetType(), "IsEnabled");
                        bool isEn = pEn == null || (bool)pEn.GetValue(confBtn, null);
                        if (isEn)
                        {
                            MethodInfo mConf = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand), "OnSelectModeConfirmButtonPressed", new Type[] { typeof(NButton) });
                            if (mConf != null)
                            {
                                _autoTestNextActionAt = now + ActionDelay(0.65);
                                LogInfo("[AiTeammate][AutoClimb] P1 confirming in-combat hand selection");
                                mConf.Invoke(handUi, new object[] { null });
                                return true;
                            }
                        }
                    }

                    var holders = handUi.ActiveHolders;
                    if (holders != null && holders.Count > 0)
                    {
                        string handPurpose = DetectHandSelectionPurpose(handUi);
                        CombatState csHand = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                        int remEnergy = (p1 != null && p1.PlayerCombatState != null) ? p1.PlayerCombatState.Energy : 0;
                        var candCards = new List<CardModel>(holders.Count);
                        var candHolders = new List<MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder>(holders.Count);
                        for (int hi = 0; hi < holders.Count; hi++)
                        {
                            var h = holders[hi];
                            if (h == null || !GodotObject.IsInstanceValid(h) || h.CardModel == null) continue;
                            candCards.Add(h.CardModel);
                            candHolders.Add(h);
                        }
                        CardModel chosenCard = null;
                        if (SpireNetBrainAdapter.IsEnabled && candCards.Count > 0)
                        {
                            RunState rsHand = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                            int seatHand = SpireNetBrainAdapter.SeatOf(rsHand, p1);
                            SpireHost.Driver.CardSelectKind hKind = (handPurpose != null && handPurpose.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0)
                                ? SpireHost.Driver.CardSelectKind.HandDiscard
                                : ((handPurpose != null && handPurpose.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0)
                                    ? SpireHost.Driver.CardSelectKind.HandUpgrade
                                    : SpireHost.Driver.CardSelectKind.Hand);
                            SpireHost.Driver.LegalAction snHandChosen;
                            List<SpireHost.Driver.LegalAction> snHandRanked;
                            if (SpireNetBrainAdapter.TryDecideCardSelect(rsHand, seatHand, p1, hKind, candCards, false, true, out snHandChosen, out snHandRanked)
                                && snHandChosen.Verb == SpireHost.Driver.Verb.SelectCard
                                && snHandChosen.Source.Index >= 0 && snHandChosen.Source.Index < candCards.Count)
                            {
                                chosenCard = candCards[snHandChosen.Source.Index];
                            }
                        }
                        if (chosenCard == null)
                        {
                            chosenCard = SelectBestHandCardForPurpose(csHand, p1, candCards, handPurpose, remEnergy);
                        }
                        MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder bestPick = null;
                        for (int ci = 0; ci < candHolders.Count; ci++)
                        {
                            if (candHolders[ci].CardModel == chosenCard) { bestPick = candHolders[ci]; break; }
                        }
                        if (bestPick != null)
                        {
                            MethodInfo mPress = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand), "OnHolderPressed", new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.Holders.NCardHolder) });
                            if (mPress != null)
                            {
                                _autoTestNextActionAt = now + ActionDelay(0.65);
                                LogInfo("[AiTeammate][AutoClimb] P1 selected hand card for " + handPurpose + "=" + (bestPick.CardModel.Id != null ? bestPick.CardModel.Id.Entry : "unknown"));
                                mPress.Invoke(handUi, new object[] { bestPick });
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TickP1AutoCombat(double now)
        {
            CombatManager cm = CombatManager.Instance;
            if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding || cm.PlayerActionsDisabled) return false;
            if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || cm.IsEnemyTurnStarted) return false;
            CombatState cs = cm.DebugOnlyGetState();
            if (cs == null || cs.CurrentSide != MegaCrit.Sts2.Core.Combat.CombatSide.Player) return false;

            if (RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null) return false;
            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase) return false;
            if (FlowCoordinator.CheckCombatReviewPause(cs)) return false;

            Player p1 = (cs.Players != null && cs.Players.Count >= 1) ? cs.Players[0] : null;
            if (p1 == null) return false;
            long nowTicks = (long)Time.GetTicksMsec();

            // Task 2: Auto Undo-EndTurn re-activation if P2 granted P1 energy or playable cards
            if (cm.IsPlayerReadyToEndTurn(p1))
            {
                if (cm.CanUnEndTurn(p1) &&
                    RunManager.Instance.ActionQueueSet != null && RunManager.Instance.ActionQueueSet.IsEmpty &&
                    (_p1LastUndoRound != cs.RoundNumber || (nowTicks - _p1LastUndoTurnTicks) >= 1500) &&
                    p1.PlayerCombatState != null && p1.PlayerCombatState.Hand != null && p1.PlayerCombatState.Hand.Cards != null)
                {
                    var p1Hand = p1.PlayerCombatState.Hand.Cards;
                    CardModel undoTriggerCard = null;
                    for (int hi = 0; hi < p1Hand.Count; hi++)
                    {
                        CardModel hc = p1Hand[hi];
                        if (hc == null) continue;
                        if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, p1)) continue;
                        double sc = 0.0;
                        if (hc.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy && cs.Enemies != null)
                        {
                            for (int ei = 0; ei < cs.Enemies.Count; ei++)
                            {
                                var en = cs.Enemies[ei];
                                if (en != null && en.IsAlive && en.CurrentHp > 0)
                                {
                                    sc = Math.Max(sc, LearnedValueStore.ScoreCombatCardPlay(cs, p1, hc, en));
                                }
                            }
                        }
                        else
                        {
                            double mpB;
                            var ft = LearnedValueStore.SelectBestFriendlyTarget(cs, p1, hc, out mpB);
                            sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, hc, ft);
                        }
                        if (sc > 5.0)
                        {
                            undoTriggerCard = hc;
                            break;
                        }
                    }
                    if (undoTriggerCard != null)
                    {
                        ulong? prevNetId = LocalContext.NetId;
                        try
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                            var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(p1, ResolvePlayerTurnNumber(p1, cs));
                            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(undoAct);
                        }
                        finally
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                        }
                        _p1LastUndoRound = cs.RoundNumber;
                        _p1LastUndoTurnTicks = nowTicks;
                        _p1PlayPhaseEnteredTicks = nowTicks;
                        _autoTestNextActionAt = now + ActionDelay(0.5);
                        LogInfo(string.Format("[AiTeammate][Coop] P1 auto UndoEndTurn triggered (card={0}, energy={1}) -> resuming P1 play!",
                            undoTriggerCard.Id != null ? undoTriggerCard.Id.Entry : "unknown",
                            p1.PlayerCombatState.Energy));
                        return true;
                    }
                }
                return false;
            }

            if (!EndTurnHandlerFallbackPatch.IsP1TurnActive()) return false;
            if (cs.RoundNumber != _p1CurrentRoundNumber)
            {
                _p1CurrentRoundNumber = cs.RoundNumber;
                _p1PlayPhaseEnteredTicks = nowTicks;
                _p1LastPlayedCardInstance = null;
                _p1LastPlayedCardRound = -1;
                _p1LastPlayedCardTicks = 0;
            }

            // Wait at least 350ms (200ms in fast-climb) after entering PlayPhase so initial draw and start-of-turn relics settle
            bool fastClimb = System.Environment.GetEnvironmentVariable("AITEAMMATE_FAST_CLIMB") == "1";
            long settleMs = fastClimb ? 200 : 350;
            if (nowTicks - _p1PlayPhaseEnteredTicks < settleMs) return false;

            // Coordinate turn order using CoopPhaseScheduler5_232 for AI P1 vs Bots while keeping ShouldWaitForP2BeforeP1.
            bool p2AliveAndActing = false;
            bool p2HasOpener = false;
            bool p1AllVuln = CoopPhaseScheduler5_232.AllAliveEnemiesVulnerable(cs);
            CoopPhaseScheduler5_232.ActorPhaseSnapshot p1Snap = CoopPhaseScheduler5_232.BuildPlayerSnapshot(cs, cm, p1);
            CoopPhaseScheduler5_232.CoopTurnPhase p1Phase = CoopPhaseScheduler5_232.EvaluatePlayerPhase(cs, cm, p1, p1AllVuln);
            CoopPhaseScheduler5_232.CoopTurnPhase bestBotPhase = CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn;
            if (cs.Players != null)
            {
                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    Player bp = cs.Players[pi];
                    if (bp == null || bp.NetId < 2UL || bp.Creature == null || bp.Creature.CurrentHp <= 0) continue;
                    if (!cm.IsPlayerReadyToEndTurn(bp))
                    {
                        p2AliveAndActing = true;
                        var bPhase = CoopPhaseScheduler5_232.EvaluatePlayerPhase(cs, cm, bp, p1AllVuln);
                        if (CoopPhaseScheduler5_232.GetTierOrder(bPhase) < CoopPhaseScheduler5_232.GetTierOrder(bestBotPhase))
                        {
                            bestBotPhase = bPhase;
                        }
                        if (HasPlayableOpenerOrDebuff(cs, bp) || bPhase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup || bPhase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup)
                        {
                            p2HasOpener = true;
                        }
                    }
                }
            }
            bool p1ShouldYieldToBots = p2AliveAndActing && CoopPhaseScheduler5_232.ShouldYieldPureAttackByPhase(p1Phase, bestBotPhase);
            bool p1HasOpener = p2AliveAndActing && (HasPlayableOpenerOrDebuff(cs, p1) || !p1ShouldYieldToBots);
            if (!p1Snap.HasPlayableNonAttackAction &&
                ShouldWaitForP2BeforeP1(
                p2AliveAndActing,
                TurnCoordinator.HasCompletedDeploymentThisTurn,
                HasAnyBotYieldedInRound(cs.RoundNumber),
                p1HasOpener,
                p2HasOpener,
                nowTicks - _p1PlayPhaseEnteredTicks,
                2500))
            {
                return false;
            }
            if (p1ShouldYieldToBots && !p1Snap.HasPlayableNonAttackAction && (nowTicks - _p1PlayPhaseEnteredTicks) < 2500)
            {
                return false;
            }

            if (TryHandleP1HandCardSelection(now, p1))
            {
                return true;
            }

            if (RunManager.Instance == null || RunManager.Instance.ActionQueueSet == null || !RunManager.Instance.ActionQueueSet.IsEmpty) return false;

            var stack = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0) return false;

            if (p1 == null || p1.PlayerCombatState == null || p1.PlayerCombatState.Hand == null || p1.PlayerCombatState.Hand.Cards == null) return false;

            IReadOnlyList<CardModel> hand = p1.PlayerCombatState.Hand.Cards;
            CardModel bestCard = null;
            MegaCrit.Sts2.Core.Entities.Creatures.Creature bestTarget = null;
            double bestScore = double.MinValue;
            int playableCount = 0;

            if (SpireNetBrainAdapter.IsEnabled && !ObserverMode.IsObserverOnlyActive())
            {
                RunState snP1Run = RunManager.Instance != null ? RunManager.Instance.State : null;
                if (!SpireNetBrainAdapter.HasThirdPartyCombatEntities(snP1Run, cs, p1)
                    && TryExecuteSpireNetCombatStep(now, cm, cs, p1, true))
                {
                    return true;
                }
            }

            // Multi-step stateful beam search planner for P1 (same engine as P2)
            var p1Plan = new NativeTacticalRlEngine().DecideLiveDetailed(cs, p1);
            if (p1Plan != null)
            {
                for (int pi = 0; pi < p1Plan.Count; pi++)
                {
                    var step = p1Plan[pi];
                    if (step == null || step.Action == null || step.Action.Kind == "end_turn") break;
                    if (step.Action.Kind == "use_potion" && step.PotionModel != null)
                    {
                        if (!(_p1LastPotionRound == cs.RoundNumber && (nowTicks - _p1LastPotionTicks) < 1200))
                        {
                            ulong? prevNetIdPot = LocalContext.NetId;
                            try
                            {
                                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                                var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(step.PotionModel, step.TargetCreature, true);
                                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
                            }
                            finally
                            {
                                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetIdPot; }
                            }
                            _p1LastPotionRound = cs.RoundNumber;
                            _p1LastPotionTicks = nowTicks;
                            _autoTestNextActionAt = now + ActionDelay(0.65);
                            InvalidateBotCombatPlans("p1-potion");
                            LogInfo(string.Format("[AiTeammate][Potion] P1 beam-planned potion={0} slot={1} target={2}",
                                step.PotionModel.Id != null ? step.PotionModel.Id.Entry : "unknown",
                                step.PotionSlot,
                                step.TargetCreature != null ? step.TargetCreature.Name : "none"));
                            return true;
                        }
                    }
                    else if (step.Action.Kind == "play_card" && step.CardModel != null)
                    {
                        if (object.ReferenceEquals(step.CardModel, _p1LastPlayedCardInstance) && _p1LastPlayedCardRound == cs.RoundNumber && (nowTicks - _p1LastPlayedCardTicks) < 1200)
                        {
                            continue;
                        }
                        if (TurnCoordinator.CheckIsPlayable(step.CardModel) && TurnCoordinator.IsAffordable(step.CardModel, p1))
                        {
                            bestCard = step.CardModel;
                            bestTarget = step.TargetCreature;
                            bestScore = Math.Max(1.0, LearnedValueStore.ScoreCombatCardPlay(cs, p1, bestCard, bestTarget));
                            break;
                        }
                    }
                }
            }

            if (bestCard == null)
            for (int i = 0; i < hand.Count; i++)
            {
                CardModel c = hand[i];
                if (c == null) continue;
                if (object.ReferenceEquals(c, _p1LastPlayedCardInstance) && _p1LastPlayedCardRound == cs.RoundNumber && (nowTicks - _p1LastPlayedCardTicks) < 1200)
                {
                    continue;
                }
                if (!TurnCoordinator.CheckIsPlayable(c) || !TurnCoordinator.IsAffordable(c, p1)) continue;
                playableCount++;

                if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy)
                {
                    if (cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            MegaCrit.Sts2.Core.Entities.Creatures.Creature enemy = cs.Enemies[ei];
                            if (enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) continue;
                            double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, c, enemy);
                            if (bestCard == null || sc > bestScore)
                            {
                                bestCard = c;
                                bestTarget = enemy;
                                bestScore = sc;
                            }
                        }
                    }
                }
                else
                {
                    double mpBonus;
                    MegaCrit.Sts2.Core.Entities.Creatures.Creature tgt = LearnedValueStore.SelectBestFriendlyTarget(cs, p1, c, out mpBonus);
                    bool validTgt = true;
                    try { validTgt = c.IsValidTarget(tgt); } catch { }
                    if (!validTgt) continue;
                    double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, c, tgt);
                    if (bestCard == null || sc > bestScore)
                    {
                        bestCard = c;
                        bestTarget = tgt;
                        bestScore = sc;
                    }
                }
            }

            // Evaluate P1 potions for high-value / emergency / lethal usage.
            // #5.169: the unified beam plan (`p1Plan`) already schedules potions with the real
            // conservation price, optimal ordering and the survival exemption. Only fall back to the
            // legacy standalone scorer when the engine produced NO plan at all — otherwise this loop
            // would bypass the search tree's conservation logic entirely.
            if (p1Plan == null && p1.PotionSlots != null && !(_p1LastPotionRound == cs.RoundNumber && (nowTicks - _p1LastPotionTicks) < 1200))
            {
                PotionModel bestPot = null;
                int bestPotSlot = -1;
                MegaCrit.Sts2.Core.Entities.Creatures.Creature bestPotTarget = null;
                double bestPotScore = 74.99;
                if (!ObserverMode.IsObserverOnlyActive() && cs.Players != null && cs.Players.Count >= 2)
                {
                    bool p1PotBoss, p1PotElite;
                    NativeTacticalRlEngine.GetPotionRoomFlags(out p1PotBoss, out p1PotElite);
                    if (p1PotBoss)
                    {
                        int p1ActIdx = 0;
                        try
                        {
                            RunState rsP1 = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                            if (rsP1 != null && rsP1.CurrentActIndex >= 0) p1ActIdx = rsP1.CurrentActIndex;
                        }
                        catch (Exception exP1Act)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][Potion] P1 act read failed: " + exP1Act.Message);
                        }
                        if (p1ActIdx >= 2) bestPotScore = 35.0;
                        else if (p1ActIdx == 1) bestPotScore = 45.0;
                    }
                }
                for (int si = 0; si < p1.PotionSlots.Count; si++)
                {
                    PotionModel pot = p1.PotionSlots[si];
                    if (pot == null) continue;
                    MegaCrit.Sts2.Core.Entities.Creatures.Creature potTgt;
                    if (!LearnedValueStore.ResolvePotionTarget(cs, p1, pot, out potTgt)) continue;
                    double pScore = LearnedValueStore.ScoreCombatPotionUse(cs, p1, pot, si, potTgt);
                    // #5.182: same full-registry gate as P2 — never queue an unknown / non-playable
                    // model, and let KeepTier break near-ties in the standalone scorer.
                    PotionEntry pFull = PotionFullRegistry.GetById(pot.Id != null ? pot.Id.ToString() : "");
                    if (pFull == null || pFull.IsNonPlayable) continue;
                    pScore += (PotionTactics.RetentionTier(pFull.Token) - 50) * 0.05;
                    if (pScore > bestPotScore)
                    {
                        bestPotScore = pScore;
                        bestPot = pot;
                        bestPotSlot = si;
                        bestPotTarget = potTgt;
                    }
                }
                if (bestPot != null && (bestCard == null || bestPotScore > bestScore + 10.0))
                {
                    ulong? prevNetId = LocalContext.NetId;
                    try
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                        var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(bestPot, bestPotTarget, true);
                        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
                    }
                    finally
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                    }
                    _p1LastPotionRound = cs.RoundNumber;
                    _p1LastPotionTicks = nowTicks;
                    _autoTestNextActionAt = now + ActionDelay(0.65);
                    LogInfo(string.Format("[AiTeammate][Potion] P1 used potion={0} slot={1} target={2} score={3:F1}",
                        bestPot.Id != null ? bestPot.Id.Entry : "unknown",
                        bestPotSlot,
                        bestPotTarget != null ? bestPotTarget.Name : "none",
                        bestPotScore));
                    return true;
                }
            }

            if (bestCard != null && p1ShouldYieldToBots && (nowTicks - _p1PlayPhaseEnteredTicks) < 2500 &&
                bestCard.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && !CoopPhaseScheduler5_232.IsTeamSetupCard(bestCard))
            {
                // Non-attack interleave (#5.232): prefer a playable non-attack card while teammate finishes Setup/Cycle.
                CardModel nonAttackCard = null;
                MegaCrit.Sts2.Core.Entities.Creatures.Creature nonAttackTarget = null;
                double nonAttackScore = double.MinValue;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null || c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) continue;
                    if (object.ReferenceEquals(c, _p1LastPlayedCardInstance) && _p1LastPlayedCardRound == cs.RoundNumber && (nowTicks - _p1LastPlayedCardTicks) < 1200) continue;
                    if (!TurnCoordinator.CheckIsPlayable(c) || !TurnCoordinator.IsAffordable(c, p1)) continue;
                    double mpB;
                    MegaCrit.Sts2.Core.Entities.Creatures.Creature tgt = LearnedValueStore.SelectBestFriendlyTarget(cs, p1, c, out mpB);
                    bool validTgt = true;
                    try { validTgt = c.IsValidTarget(tgt); } catch { }
                    if (!validTgt) continue;
                    double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, c, tgt);
                    if (sc > 0.0 && (nonAttackCard == null || sc > nonAttackScore))
                    {
                        nonAttackCard = c;
                        nonAttackTarget = tgt;
                        nonAttackScore = sc;
                    }
                }
                if (nonAttackCard != null)
                {
                    bestCard = nonAttackCard;
                    bestTarget = nonAttackTarget;
                    bestScore = nonAttackScore;
                }
                else
                {
                    return false;
                }
            }

            if (bestCard != null && bestScore > 0.0)
            {
                int cost = 0;
                try
                {
                    if (bestCard.EnergyCost != null)
                        cost = Math.Max(0, bestCard.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All));
                }
                catch { }

                ulong? prevNetId = LocalContext.NetId;
                try
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                    var action = new MegaCrit.Sts2.Core.GameActions.PlayCardAction(bestCard, bestTarget);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
                    NativeTacticalRlEngine.MarkStepExecuted("P1");
                }
                finally
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                }

                _p1LastPlayedCardInstance = bestCard;
                _p1LastPlayedCardRound = cs.RoundNumber;
                _p1LastPlayedCardTicks = nowTicks;
                _autoTestNextActionAt = now + ActionDelay(0.65);
                var p1CardPhase = CoopPhaseScheduler5_232.ClassifyCardPhase(bestCard, p1, p1AllVuln);
                CoopPhaseScheduler5_232.NotifyCardPlayed(cs.RoundNumber, p1.NetId, p1CardPhase);
                if (HeadlessClimbRuntime.IsHeadlessActive
                    && !ObserverMode.IsObserverOnlyActive()
                    && cs.Players != null
                    && cs.Players.Count >= 2)
                {
                    InvalidateBotCombatPlans("headless-p1-card-" + p1CardPhase);
                }
                else if (p1CardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup
                    || p1CardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup
                    || IsDebuffOrSetupCard(bestCard))
                {
                    InvalidateBotCombatPlans("p1-card-" + p1CardPhase);
                }
                if (bestTarget != null && bestTarget != p1.Creature && (bestCard.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly || bestCard.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer))
                {
                    LogInfo(string.Format("[AiTeammate][Coop] played MP card={0} target={1}",
                        bestCard.Id != null ? bestCard.Id.Entry : "unknown", bestTarget.Name));
                }
                LogInfo(string.Format("[AiTeammate][AutoClimb] P1 auto-played card={0} cost={1} remEnergy={2} target={3} score={4:F1}",
                    bestCard.Id != null ? bestCard.Id.Entry : "unknown",
                    cost,
                    p1.PlayerCombatState.Energy,
                    bestTarget != null ? bestTarget.Name : "none",
                    bestScore));
                // #5.187: card plays are the finest-grained progress heartbeat for the stall watchdog.
                try { HeadlessClimbRuntime.NotifyProgress("card:" + (bestCard.Id != null ? bestCard.Id.Entry : "unknown")); } catch { }
                return true;
            }

            long minEndTurnMs = fastClimb ? 350 : 600;
            if ((nowTicks - _p1PlayPhaseEnteredTicks) >= minEndTurnMs && (playableCount == 0 || bestScore <= 0.0))
            {
                LogInfo("[AiTeammate][AutoClimb] P1 no playable cards -> ending turn");
                InvalidateBotCombatPlans("p1-endturn");
                EndTurnHandlerFallbackPatch.Submit("p1-auto-climb-no-more-cards");
                _autoTestNextActionAt = now + ActionDelay(1.0);
                return true;
            }
            return false;
        }

        /// <summary>
        /// #5.136 pure-parameter team combat readiness scorer (offline unit-testable).
        /// Replaces the old "deck.Count > 10 counts as progress" heuristic.
        /// </summary>
        public static double EvaluateTeamCombatReadinessCore(
            int nonBasicCardCount,
            int keyUpgradeCount,
            int nonStarterRelicCount,
            int usefulPotionCount,
            int totalDeckSize,
            int actIndex,
            out bool teamCombatReady)
        {
            return EvaluateTeamCombatReadinessCore(
                nonBasicCardCount, keyUpgradeCount, nonStarterRelicCount, usefulPotionCount,
                totalDeckSize, actIndex,
                nonBasicCardCount / 2, keyUpgradeCount / 2, 0.80, 5,
                out teamCombatReady);
        }

        /// <summary>
        /// #5.152 Dual-player bottleneck + real deck power + HP readiness evaluator.
        /// Prevents 1 strong card on P1 from masking an unbuilt P2 or weak early-Act1 deck.
        /// </summary>
        public static double EvaluateTeamCombatReadinessCore(
            int nonBasicCardCount,
            int keyUpgradeCount,
            int nonStarterRelicCount,
            int usefulPotionCount,
            int totalDeckSize,
            int actIndex,
            int minPlayerNonBasic,
            int minPlayerUpgrades,
            double teamMinHpRatio,
            int totalFloor,
            out bool teamCombatReady)
        {
            double score = 0.0;
            score += Math.Min(32.0, Math.Max(0, nonBasicCardCount) * 2.2);
            score += Math.Min(18.0, Math.Max(0, keyUpgradeCount) * 4.0);
            score += Math.Min(18.0, Math.Max(0, nonStarterRelicCount) * 4.0);
            score += Math.Min(10.0, Math.Max(0, usefulPotionCount) * 4.0);
            score += Math.Min(12.0, Math.Max(0, minPlayerNonBasic) * 3.0);
            score += Math.Min(10.0, Math.Max(0, minPlayerUpgrades) * 4.0);
            if (totalDeckSize >= 26) score += 6.0;
            else if (totalDeckSize >= 22) score += 3.0;
            if (score > 100.0) score = 100.0;

            double threshold = 44.0 - Math.Max(0, actIndex) * 4.0;
            if (threshold < 30.0) threshold = 30.0;
            bool act1EarlyLocked = (actIndex == 0 && totalFloor > 0 && totalFloor <= 4 && minPlayerNonBasic < 4);
            bool bottleneckWeak = minPlayerNonBasic < 3 || (actIndex == 0 && nonBasicCardCount < 7);
            bool hpTooLow = teamMinHpRatio < 0.62;
            teamCombatReady = (score >= threshold) && !act1EarlyLocked && !bottleneckWeak && !hpTooLow;
            return score;
        }

        private static bool IsBasicOrDeadCard(MegaCrit.Sts2.Core.Models.CardModel card)
        {
            if (card == null || card.Id == null) return true;
            if (card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse) return true;
            if (card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status) return true;
            string id = card.Id.Entry != null ? card.Id.Entry.ToUpperInvariant() : "";
            return id.StartsWith("STRIKE_", StringComparison.Ordinal) || id.StartsWith("DEFEND_", StringComparison.Ordinal);
        }

        /// <summary>
        /// #5.136 live wrapper: counts real deck quality (non-basic cards, key upgrades), non-starter
        /// relics and usable potions for both players, then scores readiness.
        /// </summary>
        public static bool ComputeTeamCombatReadiness(out double readinessScore)
        {
            readinessScore = 0.0;
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs == null || rs.Players == null || rs.Players.Count == 0) return false;

                int nonBasic = 0, keyUpgrades = 0, relics = 0, potions = 0, deckTotal = 0;
                int minPlayerNonBasic = int.MaxValue, minPlayerUpgrades = int.MaxValue;
                double minHpRatio = 1.0;
                for (int pi = 0; pi < rs.Players.Count; pi++)
                {
                    Player pl = rs.Players[pi];
                    if (pl == null) continue;
                    if (pl.Creature != null && pl.Creature.MaxHp > 0)
                    {
                        double r = (double)pl.Creature.CurrentHp / Math.Max(1, pl.Creature.MaxHp);
                        if (r < minHpRatio) minHpRatio = r;
                    }
                    if (pl.Relics != null) relics += pl.Relics.Count;
                    if (pl.PotionSlots != null)
                    {
                        for (int s = 0; s < pl.PotionSlots.Count; s++)
                        {
                            if (pl.PotionSlots[s] != null) potions++;
                        }
                    }
                    int pNonBasic = 0, pUpgrades = 0;
                    if (pl.Deck != null && pl.Deck.Cards != null)
                    {
                        deckTotal += pl.Deck.Cards.Count;
                        for (int ci = 0; ci < pl.Deck.Cards.Count; ci++)
                        {
                            var cm = pl.Deck.Cards[ci];
                            if (IsBasicOrDeadCard(cm)) continue;
                            nonBasic++;
                            pNonBasic++;
                            if (cm.IsUpgraded)
                            {
                                keyUpgrades++;
                                pUpgrades++;
                            }
                        }
                    }
                    if (pNonBasic < minPlayerNonBasic) minPlayerNonBasic = pNonBasic;
                    if (pUpgrades < minPlayerUpgrades) minPlayerUpgrades = pUpgrades;
                }
                if (minPlayerNonBasic == int.MaxValue) minPlayerNonBasic = 0;
                if (minPlayerUpgrades == int.MaxValue) minPlayerUpgrades = 0;
                // Two starter relics exist across the duo; anything above that is earned power.
                int nonStarterRelics = Math.Max(0, relics - 2);
                int usefulPotions = Math.Min(3, potions);
                int actIndex = rs.CurrentActIndex;
                bool ready;
                readinessScore = EvaluateTeamCombatReadinessCore(
                    nonBasic, keyUpgrades, nonStarterRelics, usefulPotions, deckTotal, actIndex,
                    minPlayerNonBasic, minPlayerUpgrades, minHpRatio, rs.TotalFloor, out ready);
                return ready;
            }
            catch
            {
                readinessScore = 0.0;
                return false;
            }
        }

        public static double ScoreMapNodeForTeam(
            string pointType,
            int stepOffset,
            int actIndex,
            int totalFloor,
            double teamMinHpRatio,
            double teamAvgHpRatio,
            int teamGold,
            bool teamHasProgress,
            bool connectsToRestSoon)
        {
            // #5.136: legacy 9-parameter signature kept verbatim for existing callers/tests; the
            // old "has progress" proxy is mapped onto teamCombatReady and no act-floor context is
            // assumed, so call sites that were not updated behave as before plus the new guards.
            return ScoreMapNodeForTeam(
                pointType, stepOffset, actIndex, totalFloor,
                teamMinHpRatio, teamAvgHpRatio, teamGold,
                teamHasProgress, connectsToRestSoon,
                teamHasProgress, 0, null);
        }

        public static double ScoreMapNodeForTeam(
            string pointType,
            int stepOffset,
            int actIndex,
            int totalFloor,
            double teamMinHpRatio,
            double teamAvgHpRatio,
            int teamGold,
            bool teamHasProgress,
            bool connectsToRestSoon,
            bool teamCombatReady,
            int floorInAct,
            string prevStepPointType)
        {
            if (string.IsNullOrEmpty(pointType)) return -999.0;
            double score = 40.0;
            bool healthy = teamMinHpRatio >= 0.60;
            bool lowHp = teamMinHpRatio < 0.45;
            bool act1Early = actIndex == 0 && floorInAct > 0 && floorInAct <= 4;
            bool eliteChainRisk = !string.IsNullOrEmpty(prevStepPointType)
                && string.Equals(prevStepPointType, "Elite", StringComparison.OrdinalIgnoreCase)
                && !connectsToRestSoon;
            bool elitePushAllowed = teamCombatReady && teamMinHpRatio >= 0.62 && !lowHp;

            // Directive #5.163: an available RestSite must beat a Monster by >=75 in EVERY HP /
            // readiness / Act bucket, even after the bounded RL route bonus (RestSite >= 0,
            // Monster <= +12). Base 190 with only a tiny capped step penalty guarantees that.
            int restStepPenalty = Math.Min(4, Math.Max(0, stepOffset)) * 2;
            if (act1Early)
            {
                // Act-1 opening. RestSite is highest priority; weak/early decks strictly avoid Elites.
                if (pointType == "RestSite") score = 190.0 - restStepPenalty;
                else if (pointType == "Monster") score = 88.0 - restStepPenalty;
                else if (pointType == "Treasure") score = 84.0;
                else if (pointType == "Ancient") score = 86.0;
                else if (pointType == "Unknown") score = 78.0;
                else if (pointType == "Shop") score = teamGold >= 140 ? 66.0 : 50.0;
                else if (pointType == "Elite")
                    score = (teamCombatReady && teamMinHpRatio >= 0.78 && connectsToRestSoon) ? 80.0 : -220.0;
            }
            else if (lowHp)
            {
                // Survival first - RestSite is the single best node, elites are strictly banned.
                if (pointType == "RestSite") score = 190.0 - restStepPenalty;
                else if (pointType == "Unknown") score = 74.0;
                else if (pointType == "Shop") score = teamGold >= 140 ? 82.0 : 62.0;
                else if (pointType == "Treasure") score = 68.0;
                else if (pointType == "Monster") score = 42.0;
                else if (pointType == "Elite") score = -280.0;
                else if (pointType == "Ancient") score = 84.0;
            }
            else if (elitePushAllowed || (teamCombatReady && teamMinHpRatio >= 0.65))
            {
                // Even when deck is ready, RestSite remains #1 highest-priority node.
                // #5.239 Task 2: Healthy ready teams score Elite at 98.0 (110.0 when connectsToRestSoon),
                // comfortably above Monster (80.0) while back-to-back Elites keep -90.0 guard below.
                if (pointType == "RestSite") score = 190.0 - restStepPenalty;
                else if (pointType == "Elite") score = connectsToRestSoon ? 110.0 : 98.0;
                else if (pointType == "Treasure") score = 86.0;
                else if (pointType == "Monster") score = 76.0;
                else if (pointType == "Unknown") score = 74.0;
                else if (pointType == "Shop") score = 64.0;
                else if (pointType == "Ancient") score = 88.0;
            }
            else
            {
                // Deck not yet ready or moderate HP -> RestSite is highest priority, Elite suppressed unless healthy+ready.
                if (pointType == "RestSite") score = 190.0 - restStepPenalty;
                else if (pointType == "Unknown") score = 80.0;
                else if (pointType == "Monster") score = 80.0;
                else if (pointType == "Treasure") score = 82.0;
                else if (pointType == "Elite")
                    score = (teamCombatReady && teamMinHpRatio >= 0.65)
                        ? (connectsToRestSoon ? 110.0 : 98.0)
                        : (teamCombatReady ? 72.0 : -220.0);
                else if (pointType == "Shop") score = 64.0;
                else if (pointType == "Ancient") score = 84.0;
            }

            if (pointType == "Shop")
            {
                // #5.136: no more gold-blind shop detours - an empty shop wastes a whole floor.
                if (teamGold >= 260) score += 44.0;
                else if (teamGold >= 160) score += 30.0;
                else if (teamGold >= 90) score += 6.0;
                else score -= 28.0;
            }

            // #5.136: two elites in a row without a rest site between them is the classic
            // "clear one elite at 20% HP, die to the next" run-ender.
            if (pointType == "Elite" && eliteChainRisk) score -= 90.0;
            if (pointType == "Elite" && (!teamCombatReady || lowHp) && score > -200.0) score = -220.0;

            score += LearnedValueStore.GetRouteNodeBonus(actIndex, teamMinHpRatio, pointType, teamCombatReady, floorInAct);
            // #5.184 Task 2: modifier route policy. Midas doubles Shop value and devalues RestSite
            // when healthy; BigGameHunter/DeadlyEvents raise Elite readiness; Terminal penalises
            // extra rooms; DeadlyEvents vetoes low-HP '?' rooms. Flight node unlocking is applied
            // by the reachability walker (FlightUnlocksAllNodes).
            try
            {
                RunRuleContext rules184 = DreadLiveBridge.CurrentRules();
                if (string.Equals(pointType, "Shop", StringComparison.OrdinalIgnoreCase))
                    score *= DreadModifierPolicy.ShopRouteMultiplier(rules184);
                else if (string.Equals(pointType, "RestSite", StringComparison.OrdinalIgnoreCase))
                    score *= DreadModifierPolicy.RestSiteRouteMultiplier(rules184, teamAvgHpRatio);
                score += DreadModifierPolicy.EliteReadinessBonus(rules184);
                score += DreadModifierPolicy.DeadlyEventPenalty(rules184, teamMinHpRatio, pointType);
                score += DreadModifierPolicy.TerminalRoutePenalty(rules184, stepOffset);
                score += DreadModifierPolicy.VintageShopBonus(rules184)
                    * (string.Equals(pointType, "Shop", StringComparison.OrdinalIgnoreCase) ? 0.25 : 0.0);
                // Flight unlocks the whole next row: remove the edge-connectivity preference so
                // the globally best node on the row is selected instead of the connected one.
                score += DreadModifierPolicy.FlightUnlockBonus(rules184);
            }
            catch { }
            // #5.163: hard ceiling after the bounded RL signal, so learned noise can never inflate a
            // Monster node into the RestSite's scoring band.
            if (pointType == "Monster" && score > 88.0) score = 88.0;
            return score;
        }

        private static bool HasRestSiteWithinHops(MapPoint pt, int maxHops)
        {
            if (pt == null || maxHops <= 0 || pt.Children == null) return false;
            foreach (MapPoint ch in pt.Children)
            {
                if (ch == null) continue;
                if (ch.PointType.ToString() == "RestSite") return true;
                if (maxHops > 1 && HasRestSiteWithinHops(ch, maxHops - 1)) return true;
            }
            return false;
        }

        private static double EvaluateMapPathLookahead(
            MapPoint pt,
            int stepOffset,
            int maxDepth,
            int actIndex,
            int totalFloor,
            double teamMinHpRatio,
            double teamAvgHpRatio,
            int teamGold,
            bool teamHasProgress,
            bool teamCombatReady,
            string prevStepPointType,
            Dictionary<string, double[]> memo)
        {
            if (pt == null) return -999.0;
            // #5.136: memo key includes the previous node type - an elite reached right after another
            // elite is scored differently from the same elite reached after a rest site.
            string memoKey = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(pt).ToString() + "|" + (prevStepPointType ?? "-");
            double[] arr;
            if (memo != null && memo.TryGetValue(memoKey, out arr) && stepOffset < arr.Length && !double.IsNaN(arr[stepOffset]))
            {
                return arr[stepOffset];
            }

            string ptype = pt.PointType.ToString();
            bool connectsRest = HasRestSiteWithinHops(pt, 2);
            int floorInAct = pt.coord.row + 1;
            double hereScore = ScoreMapNodeForTeam(
                ptype, stepOffset, actIndex, totalFloor,
                teamMinHpRatio, teamAvgHpRatio, teamGold, teamHasProgress, connectsRest,
                teamCombatReady, floorInAct, prevStepPointType);

            double futureBest = 0.0;
            if (stepOffset < maxDepth && pt.Children != null && pt.Children.Count > 0)
            {
                double bestChild = double.MinValue;
                foreach (MapPoint ch in pt.Children)
                {
                    if (ch == null) continue;
                    double cVal = EvaluateMapPathLookahead(
                        ch, stepOffset + 1, maxDepth, actIndex, totalFloor + 1,
                        teamMinHpRatio, teamAvgHpRatio, teamGold, teamHasProgress,
                        teamCombatReady, ptype, memo);
                    if (cVal > bestChild) bestChild = cVal;
                }
                if (bestChild > double.MinValue)
                {
                    double discount = (stepOffset == 0) ? 0.60 : (stepOffset == 1 ? 0.50 : 0.40);
                    futureBest = bestChild * discount;
                }
            }

            double total = hereScore + futureBest;
            // #5.144: never let downstream RestSite/Ancient/Boss lookahead rescue a stepOffset==0
            // Elite when teamMinHpRatio < 0.45 (e.g. floor 13 at 24% HP).
            if (stepOffset == 0 && ptype == "Elite" && teamMinHpRatio < 0.45)
            {
                total = Math.Min(hereScore, -200.0);
            }
            if (memo != null)
            {
                if (!memo.TryGetValue(memoKey, out arr))
                {
                    arr = new double[maxDepth + 2];
                    for (int k = 0; k < arr.Length; k++) arr[k] = double.NaN;
                    memo[memoKey] = arr;
                }
                if (stepOffset < arr.Length) arr[stepOffset] = total;
            }
            return total;
        }

        public sealed class GlobalMapNodeSpec
        {
            public string NodeId;
            public string PointType;
            public int Row;
            // #5.173 Task 2.3: quest routing bonus baked in at build time (SpoilsMap marked node,
            // Dowsing/LanternKey Unknown rooms, ByrdonisEgg rest site), so the route beam prices it
            // without needing the live MapPoint/Player objects again.
            public double QuestBonus;
            public readonly List<GlobalMapNodeSpec> Children = new List<GlobalMapNodeSpec>();
        }

        public sealed class GlobalRoutePlanResult
        {
            public GlobalMapNodeSpec BestFirstChild;
            public double TotalScore;
            public int PlannedElites;
            public int PlannedRestSites;
            public int PlannedShops;
            public double FinalMinHpRatio;
            public int FinalGold;
            public string RouteSummary;
        }

        private sealed class RouteSimState
        {
            public GlobalMapNodeSpec Node;
            public GlobalMapNodeSpec FirstChild;
            public double Score;
            public double MinHpRatio;
            public double AvgHpRatio;
            public int Gold;
            public double PowerBonus;
            public double SimulatedNonBasicCards;
            public int Elites;
            public int ConsecutiveElites;
            public int MaxConsecutiveElites;
            public int RestSites;
            public int Shops;
            public int UpgradesOrRelics;
            public int DeadlyLowHpSteps;
            public string PrevType;
            public readonly List<string> PathLabels = new List<string>();

            public RouteSimState Clone(GlobalMapNodeSpec nextNode, GlobalMapNodeSpec firstChild)
            {
                var s = new RouteSimState
                {
                    Node = nextNode,
                    FirstChild = firstChild,
                    Score = Score,
                    MinHpRatio = MinHpRatio,
                    AvgHpRatio = AvgHpRatio,
                    Gold = Gold,
                    PowerBonus = PowerBonus,
                    SimulatedNonBasicCards = SimulatedNonBasicCards,
                    Elites = Elites,
                    ConsecutiveElites = ConsecutiveElites,
                    MaxConsecutiveElites = MaxConsecutiveElites,
                    RestSites = RestSites,
                    Shops = Shops,
                    UpgradesOrRelics = UpgradesOrRelics,
                    DeadlyLowHpSteps = DeadlyLowHpSteps,
                    PrevType = PrevType
                };
                s.PathLabels.AddRange(PathLabels);
                return s;
            }
        }

        private static bool HasDescendantType(GlobalMapNodeSpec node, string targetType, int maxHops)
        {
            if (node == null || maxHops <= 0 || node.Children == null) return false;
            for (int i = 0; i < node.Children.Count; i++)
            {
                GlobalMapNodeSpec ch = node.Children[i];
                if (ch == null) continue;
                if (string.Equals(ch.PointType, targetType, StringComparison.OrdinalIgnoreCase)) return true;
                if (maxHops > 1 && HasDescendantType(ch, targetType, maxHops - 1)) return true;
            }
            return false;
        }

        private static RouteSimState AdvanceRouteSimState(
            RouteSimState prev,
            GlobalMapNodeSpec cur,
            int stepOffset,
            int actIndex,
            int baseTotalFloor,
            double initMinHpRatio,
            bool initCombatReady)
        {
            GlobalMapNodeSpec firstChild = prev.FirstChild ?? cur;
            RouteSimState st = prev.Clone(cur, firstChild);
            string ptype = cur.PointType ?? "Monster";
            int floorInAct = cur.Row + 1;
            int totalFloor = baseTotalFloor + stepOffset;
            bool connectsRest = HasDescendantType(cur, "RestSite", 2);
            bool simReady = initCombatReady || st.PowerBonus >= 0.30 || st.SimulatedNonBasicCards >= 4.0;

            // Step 0 low-HP Elite hard guard
            if (stepOffset == 0 && ptype == "Elite" && initMinHpRatio < 0.45)
            {
                st.DeadlyLowHpSteps++;
                st.Score -= 240.0;
            }

            double nodeScore = ScoreMapNodeForTeam(
                ptype, Math.Min(3, stepOffset), actIndex, totalFloor,
                st.MinHpRatio, st.AvgHpRatio, st.Gold, st.UpgradesOrRelics > 0 || simReady,
                connectsRest, simReady, floorInAct, st.PrevType);
            // #5.173: quest routing bonus (SpoilsMap node +180, Dowsing/LanternKey ? rooms,
            // ByrdonisEgg rest site). A marked node is allowed to outrank ANY normal node, but the
            // low-HP Elite guard already zeroed/ negated lethal Elites above.
            if (cur.QuestBonus != 0.0)
            {
                bool lethalElite = string.Equals(ptype, "Elite", StringComparison.OrdinalIgnoreCase) && initMinHpRatio < 0.45;
                if (!lethalElite) nodeScore += cur.QuestBonus * (stepOffset == 0 ? 1.0 : Math.Max(0.5, 1.0 - stepOffset * 0.15));
            }
            // Discount distant step noise slightly while keeping global utility dominant
            double stepWeight = stepOffset == 0 ? 1.0 : Math.Max(0.45, 0.90 - stepOffset * 0.04);
            st.Score += nodeScore * stepWeight;

            // Directive #5.163: an immediately available RestSite must dominate any Monster first
            // step even if the Monster branch accumulates an extra Elite/Shop over 10-14 downstream
            // floors. Waive only the genuinely forced lethal trap: critical HP and every continuation
            // is an Elite (no survivable non-Elite line through the RestSite node).
            if (stepOffset == 0 && string.Equals(ptype, "RestSite", StringComparison.OrdinalIgnoreCase))
            {
                bool forcedLethalTrap = false;
                if (initMinHpRatio < 0.35 && cur.Children != null && cur.Children.Count > 0)
                {
                    forcedLethalTrap = true;
                    for (int ci = 0; ci < cur.Children.Count; ci++)
                    {
                        GlobalMapNodeSpec ch = cur.Children[ci];
                        if (ch == null) continue;
                        if (!string.Equals(ch.PointType, "Elite", StringComparison.OrdinalIgnoreCase))
                        {
                            forcedLethalTrap = false;
                            break;
                        }
                    }
                }
                if (!forcedLethalTrap) st.Score += 200.0;
            }

            if (ptype == "Monster")
            {
                double hpCost = simReady ? 0.04 : 0.08;
                hpCost = Math.Max(0.02, hpCost - st.PowerBonus * 0.02);
                if (st.MinHpRatio < 0.20)
                {
                    st.DeadlyLowHpSteps++;
                    st.Score -= 110.0;
                }
                st.MinHpRatio = Math.Max(0.05, st.MinHpRatio - hpCost);
                st.AvgHpRatio = Math.Max(0.08, st.AvgHpRatio - hpCost * 0.8);
                st.Gold += 24;
                st.PowerBonus += 0.08;
                st.SimulatedNonBasicCards += 1.0;
                st.ConsecutiveElites = 0;
            }
            else if (ptype == "Elite")
            {
                if (st.MinHpRatio < 0.35)
                {
                    st.DeadlyLowHpSteps++;
                    st.Score -= 160.0;
                }
                double hpCost = (simReady ? 0.14 : 0.27) + (st.ConsecutiveElites >= 1 ? 0.10 : 0.0);
                hpCost = Math.Max(0.08, hpCost - st.PowerBonus * 0.04);
                st.MinHpRatio = Math.Max(0.05, st.MinHpRatio - hpCost);
                st.AvgHpRatio = Math.Max(0.08, st.AvgHpRatio - hpCost * 0.8);
                st.Gold += 52;
                st.PowerBonus += 0.22;
                st.SimulatedNonBasicCards += 1.2;
                st.Elites++;
                st.UpgradesOrRelics++;
                st.ConsecutiveElites++;
                if (st.ConsecutiveElites > st.MaxConsecutiveElites) st.MaxConsecutiveElites = st.ConsecutiveElites;
                if (st.ConsecutiveElites >= 2)
                {
                    st.Score -= 85.0 * (st.ConsecutiveElites - 1);
                }
            }
            else if (ptype == "RestSite")
            {
                if (st.MinHpRatio < 0.65)
                {
                    st.MinHpRatio = Math.Min(1.0, st.MinHpRatio + 0.28);
                    st.AvgHpRatio = Math.Min(1.0, st.AvgHpRatio + 0.22);
                    st.Score += 18.0;
                }
                else
                {
                    st.PowerBonus += 0.18;
                    st.UpgradesOrRelics++;
                    st.Score += 14.0;
                }
                st.RestSites++;
                st.ConsecutiveElites = 0;
            }
            else if (ptype == "Shop")
            {
                if (st.Gold >= 200)
                {
                    st.Score += 42.0 + Math.Min(20.0, (st.Gold - 200) * 0.08);
                    st.Gold -= 180;
                    st.PowerBonus += 0.24;
                    st.SimulatedNonBasicCards += 1.5;
                    st.UpgradesOrRelics++;
                    st.Shops++;
                }
                else if (st.Gold >= 130)
                {
                    st.Score += 14.0;
                    st.Gold -= 120;
                    st.PowerBonus += 0.12;
                    st.SimulatedNonBasicCards += 1.0;
                    st.Shops++;
                }
                else
                {
                    st.Score -= 34.0;
                }
                st.ConsecutiveElites = 0;
            }
            else if (ptype == "Treasure")
            {
                st.Gold += 35;
                st.UpgradesOrRelics++;
                st.PowerBonus += 0.14;
                st.ConsecutiveElites = 0;
            }
            else
            {
                st.MinHpRatio = Math.Max(0.08, st.MinHpRatio - 0.02);
                st.Gold += 15;
                st.PowerBonus += 0.08;
                st.ConsecutiveElites = 0;
            }

            st.PrevType = ptype;
            st.PathLabels.Add(ptype);
            return st;
        }

        private static double EvaluateTerminalGlobalUtility(RouteSimState st, double initMinHpRatio, bool initCombatReady = true)
        {
            double u = st.Score;
            u -= st.DeadlyLowHpSteps * 220.0;
            if (st.MinHpRatio < 0.22) u -= 90.0;

            // Directive #5.163: RestSites are the highest-value safe scaling/recovery anchor on any route.
            u += st.RestSites * 95.0;

            // #5.239 Task 2.2: Include simulated downstream deck growth so early Floor 1 routes don't
            // permanently condemn mid/late-Act Elites when initial nonBasicCardCount == 0.
            bool terminalReady = initCombatReady || st.PowerBonus >= 0.30 || st.SimulatedNonBasicCards >= 4.0;
            bool terminalHealthy = initMinHpRatio >= 0.58 || st.MinHpRatio >= 0.58;
            if (!terminalReady || !terminalHealthy)
            {
                // #5.152: Weak deck / low HP strictly avoids Elites whenever non-Elite paths exist.
                if (st.Elites > 0) u -= st.Elites * 260.0;
            }
            else
            {
                // Golden elite pacing when deck is genuinely ready & healthy
                if (st.Elites == 0 && initMinHpRatio >= 0.55) u -= 65.0;
                else if (st.Elites == 1) u += 10.0;
                else if (st.Elites == 2) u += 55.0;
                else if (st.Elites == 3) u += 65.0;
                else if (st.Elites >= 4) u += 65.0 - (st.Elites - 3) * 35.0;
            }

            if (st.MaxConsecutiveElites >= 2)
            {
                u -= 90.0 * (st.MaxConsecutiveElites - 1);
            }

            // Golden shop pacing: 1-2 rich shops
            if (st.Shops >= 1 && st.Shops <= 2) u += 18.0;
            else if (st.Shops >= 3) u -= (st.Shops - 2) * 22.0;

            u += st.UpgradesOrRelics * 12.0 + st.PowerBonus * 40.0 + st.MinHpRatio * 45.0;
            return u;
        }

        public static GlobalRoutePlanResult PlanBestGlobalActRoute(
            List<GlobalMapNodeSpec> firstStepCandidates,
            int actIndex,
            int totalFloor,
            double teamMinHpRatio,
            double teamAvgHpRatio,
            int teamGold,
            bool teamHasProgress,
            bool teamCombatReady,
            string prevStepPointType,
            int beamWidthPerNode = 12,
            int globalBeamCap = 128)
        {
            var res = new GlobalRoutePlanResult();
            if (firstStepCandidates == null || firstStepCandidates.Count == 0) return res;

            bool hasNonEliteOption = false;
            for (int i = 0; i < firstStepCandidates.Count; i++)
            {
                if (firstStepCandidates[i] != null && !string.Equals(firstStepCandidates[i].PointType, "Elite", StringComparison.OrdinalIgnoreCase))
                {
                    hasNonEliteOption = true;
                    break;
                }
            }

            var rootSeed = new RouteSimState
            {
                Node = null,
                FirstChild = null,
                Score = 0.0,
                MinHpRatio = teamMinHpRatio,
                AvgHpRatio = teamAvgHpRatio,
                Gold = teamGold,
                PowerBonus = teamHasProgress ? 0.15 : 0.0,
                PrevType = prevStepPointType ?? "-"
            };

            List<RouteSimState> frontier = new List<RouteSimState>();
            for (int i = 0; i < firstStepCandidates.Count; i++)
            {
                GlobalMapNodeSpec cand = firstStepCandidates[i];
                if (cand == null) continue;
                if (hasNonEliteOption && (!teamCombatReady || teamMinHpRatio < 0.58) && string.Equals(cand.PointType, "Elite", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                frontier.Add(AdvanceRouteSimState(rootSeed, cand, 0, actIndex, totalFloor, teamMinHpRatio, teamCombatReady));
            }
            if (frontier.Count == 0)
            {
                for (int i = 0; i < firstStepCandidates.Count; i++)
                {
                    if (firstStepCandidates[i] != null)
                        frontier.Add(AdvanceRouteSimState(rootSeed, firstStepCandidates[i], 0, actIndex, totalFloor, teamMinHpRatio, teamCombatReady));
                }
            }

            List<RouteSimState> completed = new List<RouteSimState>();
            for (int depth = 1; depth <= 18 && frontier.Count > 0; depth++)
            {
                var nextBuckets = new Dictionary<string, List<RouteSimState>>(StringComparer.Ordinal);
                for (int i = 0; i < frontier.Count; i++)
                {
                    RouteSimState st = frontier[i];
                    if (st.Node == null || st.Node.Children == null || st.Node.Children.Count == 0)
                    {
                        completed.Add(st);
                        continue;
                    }
                    for (int ci = 0; ci < st.Node.Children.Count; ci++)
                    {
                        GlobalMapNodeSpec ch = st.Node.Children[ci];
                        if (ch == null) continue;
                        RouteSimState nxt = AdvanceRouteSimState(st, ch, depth, actIndex, totalFloor, teamMinHpRatio, teamCombatReady);
                        string nid = (ch.NodeId ?? (ch.PointType + "@" + ch.Row)) + "|E" + nxt.Elites + "|R" + nxt.RestSites;
                        List<RouteSimState> list;
                        if (!nextBuckets.TryGetValue(nid, out list))
                        {
                            list = new List<RouteSimState>();
                            nextBuckets[nid] = list;
                        }
                        list.Add(nxt);
                    }
                }

                var nextFrontier = new List<RouteSimState>();
                foreach (var kv in nextBuckets)
                {
                    var list = kv.Value;
                    list.Sort(delegate(RouteSimState a, RouteSimState b)
                    {
                        return EvaluateTerminalGlobalUtility(b, teamMinHpRatio, teamCombatReady).CompareTo(EvaluateTerminalGlobalUtility(a, teamMinHpRatio, teamCombatReady));
                    });
                    int take = Math.Min(beamWidthPerNode, list.Count);
                    for (int k = 0; k < take; k++) nextFrontier.Add(list[k]);
                }
                if (nextFrontier.Count > globalBeamCap)
                {
                    nextFrontier.Sort(delegate(RouteSimState a, RouteSimState b)
                    {
                        return EvaluateTerminalGlobalUtility(b, teamMinHpRatio, teamCombatReady).CompareTo(EvaluateTerminalGlobalUtility(a, teamMinHpRatio, teamCombatReady));
                    });
                    nextFrontier.RemoveRange(globalBeamCap, nextFrontier.Count - globalBeamCap);
                }
                frontier = nextFrontier;
            }
            for (int i = 0; i < frontier.Count; i++) completed.Add(frontier[i]);

            RouteSimState best = null;
            double bestUtil = double.MinValue;
            for (int i = 0; i < completed.Count; i++)
            {
                double u = EvaluateTerminalGlobalUtility(completed[i], teamMinHpRatio, teamCombatReady);
                if (best == null || u > bestUtil)
                {
                    best = completed[i];
                    bestUtil = u;
                }
            }
            if (best != null)
            {
                res.BestFirstChild = best.FirstChild;
                res.TotalScore = bestUtil;
                res.PlannedElites = best.Elites;
                res.PlannedRestSites = best.RestSites;
                res.PlannedShops = best.Shops;
                res.FinalMinHpRatio = best.MinHpRatio;
                res.FinalGold = best.Gold;
                res.RouteSummary = string.Join(" -> ", best.PathLabels);
            }
            return res;
        }

        private static GlobalMapNodeSpec BuildGlobalMapSubgraph(MapPoint pt, Dictionary<MapPoint, GlobalMapNodeSpec> cache)
        {
            return BuildGlobalMapSubgraph(pt, cache, null);
        }

        private static GlobalMapNodeSpec BuildGlobalMapSubgraph(MapPoint pt, Dictionary<MapPoint, GlobalMapNodeSpec> cache, QuestMapContext questCtx)
        {
            if (pt == null) return null;
            GlobalMapNodeSpec spec;
            if (cache.TryGetValue(pt, out spec)) return spec;
            string ptype = pt.PointType.ToString();
            spec = new GlobalMapNodeSpec
            {
                NodeId = pt.coord.col + "," + pt.coord.row,
                PointType = ptype,
                Row = pt.coord.row
            };
            if (questCtx != null)
            {
                try { spec.QuestBonus = QuestMapRouting.ScoreQuestMapNodeBonus(questCtx, pt); }
                catch { spec.QuestBonus = 0.0; }
            }
            cache[pt] = spec;
            if (pt.Children != null)
            {
                foreach (MapPoint ch in pt.Children)
                {
                    GlobalMapNodeSpec chSpec = BuildGlobalMapSubgraph(ch, cache, questCtx);
                    if (chSpec != null) spec.Children.Add(chSpec);
                }
            }
            return spec;
        }

        public static double ApplyLookaheadSafetyClampForTest(string pointType, int stepOffset, double teamMinHpRatio, double hereScore, double bestChildScore)
        {
            double discount = (stepOffset == 0) ? 0.60 : (stepOffset == 1 ? 0.50 : 0.40);
            double total = hereScore + bestChildScore * discount;
            if (stepOffset == 0 && pointType == "Elite" && teamMinHpRatio < 0.45)
            {
                total = Math.Min(hereScore, -200.0);
            }
            return total;
        }

        private static bool _autoClimbWasInCombat = false;
        private static int _autoClimbStartTeamHp = 0;
        private static ulong _lastGameOverInstanceId = 0;
        private static double _gameOverDetectedAt = 0.0;

        // ============================================================================
        // Directive #5.165: Act 2/3 Starting Ancient room entry
        // ============================================================================
        public enum MapVoteTarget
        {
            None = 0,
            StartingAncient = 1,
            Children = 2
        }

        /// <summary>
        /// #5.165: In Standard Act 2 (Hive) / Act 3, RunManager.EnterAct does NOT auto-enter the starting
        /// node the way Act 1 does (StartedWithNeow): CurrentMapPoint / CurrentMapCoord stay null, while
        /// Map.StartingMapPoint is a (col,0) Ancient node and NMapScreen only enables _startingPointNode
        /// as travelable. Voting straight for StartingMapPoint.Children would skip the Ancient room, so
        /// detect that untouched-act-start state and vote for the Ancient node itself instead.
        /// </summary>
        public static MapVoteTarget DecideMapVoteTarget(
            bool hasCurrentMapPoint,
            bool hasCurrentMapCoord,
            bool hasStartingMapPoint,
            bool startingPointIsAncient,
            bool startingPointVisited,
            int visitedMapCoordCount)
        {
            if (!hasStartingMapPoint) return MapVoteTarget.None;
            bool noCurrentPoint = !hasCurrentMapPoint || !hasCurrentMapCoord;
            bool actStartUntouched = visitedMapCoordCount <= 0 && !startingPointVisited;
            if (noCurrentPoint && actStartUntouched && startingPointIsAncient)
            {
                return MapVoteTarget.StartingAncient;
            }
            return MapVoteTarget.Children;
        }

        /// <summary>
        /// #5.165: An EventRoom holds map voting until the event really finished AND the map screen is
        /// ready - same shape as the MerchantRoom / TreasureRoom room locks.
        /// </summary>
        public static bool EvaluateEventRoomMapVoteBlock(bool isEventRoom, bool eventFinished, bool mapScreenReady)
        {
            if (!isEventRoom) return false;
            return !(eventFinished && mapScreenReady);
        }

        public static bool EvaluateMapVoteGate(
            bool isChangingRooms,
            MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState combatSyncState,
            bool actionQueueEmpty,
            bool combatBusy,
            bool mapScreenReady,
            bool blockedByRoom,
            out string reason)
        {
            if (isChangingRooms) { reason = "changing_rooms"; return false; }
            if (combatSyncState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat)
            {
                reason = "combat_sync_" + combatSyncState.ToString();
                return false;
            }
            if (!actionQueueEmpty) { reason = "action_queue_not_empty"; return false; }
            if (combatBusy) { reason = "combat_busy"; return false; }
            if (!mapScreenReady) { reason = "map_screen_not_ready"; return false; }
            if (blockedByRoom) { reason = "room_not_finished"; return false; }
            reason = "ok";
            return true;
        }

        public static bool CanVoteMapNodeNow(RunState rs, out string reason)
        {
            reason = "null_runstate";
            if (rs == null || rs.Map == null || RunManager.Instance == null || RunManager.Instance.MapSelectionSynchronizer == null)
            {
                return false;
            }

            bool isChangingRooms = RunManager.Instance.IsChangingRooms;
            var sync = RunManager.Instance.ActionQueueSynchronizer;
            var combatSyncState = sync != null
                ? sync.CombatState
                : MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat;
            if (sync == null)
            {
                reason = "null_action_sync";
                return false;
            }

            var qSet = RunManager.Instance.ActionQueueSet;
            bool actionQueueEmpty = qSet == null || qSet.IsEmpty;

            CombatManager cm = CombatManager.Instance;
            bool combatBusy = cm != null && (cm.IsInProgress || cm.IsStarting || cm.IsEnding);

            var mapScreen = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
            bool mapScreenReady = mapScreen != null && GodotObject.IsInstanceValid(mapScreen) &&
                mapScreen.IsOpen && mapScreen.IsTravelEnabled && !mapScreen.IsTraveling;

            bool blockedByRoom = false;
            if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MerchantRoom)
            {
                if (_lastShopFloorVisited != rs.TotalFloor || FlowCoordinator.IsExecutingP2AutoShop)
                {
                    blockedByRoom = true;
                }
            }
            else if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.TreasureRoom)
            {
                var treasRoom = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom>();
                var treasSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
                bool hasSyncRelics = treasSync != null && treasSync.CurrentRelics != null && treasSync.CurrentRelics.Count > 0;
                if (treasRoom != null && GodotObject.IsInstanceValid(treasRoom))
                {
                    bool isRelicOpen = false;
                    try
                    {
                        FieldInfo fIsOpen = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_isRelicCollectionOpen");
                        if (fIsOpen != null) isRelicOpen = (bool)fIsOpen.GetValue(treasRoom);
                    }
                    catch { }
                    bool relicColVisible = false;
                    try
                    {
                        FieldInfo fRelicCol = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_relicCollection");
                        Control relicCol = fRelicCol != null ? fRelicCol.GetValue(treasRoom) as Control : null;
                        relicColVisible = relicCol != null && GodotObject.IsInstanceValid(relicCol) && relicCol.Visible;
                    }
                    catch { }
                    int proceedState = 0;
                    try
                    {
                        FieldInfo fProcState = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_proceedButtonState");
                        if (fProcState != null) proceedState = Convert.ToInt32(fProcState.GetValue(treasRoom));
                    }
                    catch { }
                    bool chestMissingOrDisabled = true;
                    try
                    {
                        FieldInfo fChest = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_chestButton");
                        object chestObj = fChest != null ? fChest.GetValue(treasRoom) : null;
                        Control chestCtrl = chestObj as Control;
                        if (chestObj != null && (chestCtrl == null || GodotObject.IsInstanceValid(chestCtrl)))
                        {
                            PropertyInfo pChestEn = AccessTools.Property(chestObj.GetType(), "IsEnabled");
                            bool chestEnabled = pChestEn != null ? (bool)pChestEn.GetValue(chestObj, null) : (chestCtrl != null && chestCtrl.Visible);
                            chestMissingOrDisabled = !chestEnabled;
                        }
                    }
                    catch { }

                    if (isRelicOpen || relicColVisible || proceedState == 3)
                    {
                        _lastOpenedTreasureFloor = rs.TotalFloor;
                    }
                    if (!EvaluateTreasureMapVoteReady(chestMissingOrDisabled, isRelicOpen, relicColVisible, hasSyncRelics, mapScreenReady, _lastTreasureProceedFloor, rs.TotalFloor))
                    {
                        blockedByRoom = true;
                    }
                }
                else if (hasSyncRelics)
                {
                    blockedByRoom = true;
                }
            }
            else if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom)
            {
                // #5.165: the event must really be finished (and the map screen ready) before the next map
                // node can be voted. Fail open on probe errors so a transient EventSynchronizer throw
                // ("Event is not in progress!") can never wedge the climb.
                bool eventFinished = true;
                try
                {
                    var evSync = RunManager.Instance.EventSynchronizer;
                    EventModel localEv = evSync != null ? evSync.GetLocalEvent() : null;
                    eventFinished = localEv == null || localEv.IsFinished;
                }
                catch { eventFinished = true; }
                if (EvaluateEventRoomMapVoteBlock(true, eventFinished, mapScreenReady))
                {
                    blockedByRoom = true;
                }
            }

            return EvaluateMapVoteGate(isChangingRooms, combatSyncState, actionQueueEmpty, combatBusy, mapScreenReady, blockedByRoom, out reason);
        }

        private static bool VoteBestMapNode(RunState rs, double now)
        {
            string gateReason;
            if (!CanVoteMapNodeNow(rs, out gateReason)) return false;

            MapPoint currentPt = rs.CurrentMapPoint;
            MapPoint startingPt = rs.Map != null ? rs.Map.StartingMapPoint : null;
            bool startingPointIsAncient = startingPt != null &&
                startingPt.PointType == MegaCrit.Sts2.Core.Map.MapPointType.Ancient;
            int visitedCoordCount = 0;
            bool startingPointVisited = false;
            try
            {
                var visitedCoords = rs.VisitedMapCoords;
                if (visitedCoords != null)
                {
                    visitedCoordCount = visitedCoords.Count;
                    if (startingPt != null)
                    {
                        for (int vi = 0; vi < visitedCoords.Count; vi++)
                        {
                            var vc = visitedCoords[vi];
                            if (vc.col == startingPt.coord.col && vc.row == startingPt.coord.row)
                            {
                                startingPointVisited = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            MapVoteTarget voteTarget = DecideMapVoteTarget(
                currentPt != null,
                rs.CurrentMapCoord.HasValue,
                startingPt != null,
                startingPointIsAncient,
                startingPointVisited,
                visitedCoordCount);
            if (voteTarget == MapVoteTarget.None) return false;

            MapPoint startPt = currentPt ?? startingPt;
            string startCoordKey = startPt != null ? (startPt.coord.col + "," + startPt.coord.row) : "none";
            string voteKey = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rs.Map) + "|" + rs.TotalFloor + "|" + startCoordKey + "|" + ((int)voteTarget);
            long nowTicks = (long)Time.GetTicksMsec();
            if (string.Equals(_lastVotedMapKey, voteKey, StringComparison.Ordinal) && (nowTicks - _lastVotedMapTicks) < 2500)
            {
                return false;
            }

            // #5.165: Act 2 / Act 3 start - the Ancient node itself is the only travelable node, so vote
            // for (col,0) directly instead of falling through to StartingMapPoint.Children (Row 1).
            if (voteTarget == MapVoteTarget.StartingAncient)
            {
                _lastVotedMapKey = voteKey;
                _lastVotedMapTicks = nowTicks;
                _autoTestNextActionAt = now + ActionDelay(1.5);
                int ancientCol = startingPt.coord.col;
                int ancientRow = startingPt.coord.row;
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][AutoClimb] Map voted next node type=Ancient coord=({0},{1}) act={2} floor={3} floorInAct={4} reason=starting_ancient_unvisited",
                    ancientCol, ancientRow, rs.CurrentActIndex, rs.TotalFloor, ancientRow + 1));
                try
                {
                    RunManager.Instance.MapSelectionSynchronizer.OnLocalPlayerVotedFor(startingPt.coord);
                }
                catch (Exception ex)
                {
                    LogInfo("[AiTeammate][AutoClimb] Ancient start vote failed: " + ex.Message);
                    return false;
                }
                return true;
            }

            Player p1 = (rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
            Player p2 = (rs.Players != null && rs.Players.Count >= 2) ? rs.Players[1] : null;
            double p1HpRatio = (p1 != null && p1.Creature != null && p1.Creature.MaxHp > 0)
                ? ((double)p1.Creature.CurrentHp / p1.Creature.MaxHp)
                : 1.0;
            double teamMinHpRatio = 1.0;
            double teamAvgHpRatio = 1.0;
            int teamGold = 0;
            int alivePartyCount = 0;
            double hpRatioSum = 0.0;
            if (rs.Players != null)
            {
                for (int pi = 0; pi < rs.Players.Count; pi++)
                {
                    Player pl = rs.Players[pi];
                    if (pl == null) continue;
                    teamGold += pl.Gold;
                    if (pl.Creature != null && pl.Creature.IsAlive && pl.Creature.MaxHp > 0)
                    {
                        double ratio = (double)pl.Creature.CurrentHp / (double)pl.Creature.MaxHp;
                        if (alivePartyCount == 0 || ratio < teamMinHpRatio)
                        {
                            teamMinHpRatio = ratio;
                        }
                        hpRatioSum += ratio;
                        alivePartyCount++;
                    }
                }
            }
            if (alivePartyCount > 0)
            {
                teamAvgHpRatio = hpRatioSum / (double)alivePartyCount;
            }
            else
            {
                teamMinHpRatio = p1HpRatio;
                teamAvgHpRatio = p1HpRatio;
            }
            int relicCount = 0;
            int upgradedOrAddedCount = 0;
            if (rs.Players != null)
            {
                for (int pi = 0; pi < rs.Players.Count; pi++)
                {
                    var pl = rs.Players[pi];
                    if (pl == null) continue;
                    if (pl.Relics != null) relicCount += pl.Relics.Count;
                    if (pl.Deck != null && pl.Deck.Cards != null)
                    {
                        for (int ci = 0; ci < pl.Deck.Cards.Count; ci++)
                        {
                            var cm = pl.Deck.Cards[ci];
                            if (cm == null) continue;
                            if (cm.IsUpgraded) upgradedOrAddedCount++;
                        }
                        if (pl.Deck.Cards.Count > 10) upgradedOrAddedCount += (pl.Deck.Cards.Count - 10);
                    }
                }
            }
            bool teamHasProgress = relicCount > 2 || upgradedOrAddedCount > 0;
            // #5.136: "has progress" is no longer the elite gate - real deck quality decides.
            double readinessScore;
            bool teamCombatReady = ComputeTeamCombatReadiness(out readinessScore);
            int actIdx = rs.CurrentActIndex;

            MapPoint bestDest = null;
            double bestMapScore = double.MinValue;
            string mapDecisionSource = "macro_rl";
            List<string> candidateTypes = new List<string>();
            GlobalRoutePlanResult globalPlan = null;
            if (startPt != null && startPt.Children != null)
            {
                List<MapPoint> travelableList = new List<MapPoint>();
                foreach (MapPoint child in startPt.Children)
                {
                    if (child == null) continue;
                    candidateTypes.Add(child.PointType.ToString());
                    travelableList.Add(child);
                }

                if (travelableList.Count > 0 && AlphaDefectSessionManager.IsMapCanaryEnabled() && rs.Players != null)
                {
                    try
                    {
                        string consensusSummary;
                        MacroDecisionResult adMap = AlphaDefectMacroEngine.ConsensusMapVote(
                            rs.Players, rs, travelableList, out consensusSummary);
                        if (adMap.Success && adMap.ChosenIndex >= 0 && adMap.ChosenIndex < travelableList.Count)
                        {
                            bestDest = travelableList[adMap.ChosenIndex];
                            bestMapScore = adMap.ChosenLogit;
                            mapDecisionSource = "alphadefect_onnx";
                            LogInfo("[AiTeammate][AlphaDefect] ConsensusMapVote: " + consensusSummary + " -> " + (bestDest.PointType.ToString()));
                        }
                    }
                    catch (Exception exAdMap)
                    {
                        HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] map-vote evaluate fallback: " + exAdMap.GetType().Name + ": " + exAdMap.Message);
                    }
                }

                if (bestDest == null)
                {
                    var graphCache = new Dictionary<MapPoint, GlobalMapNodeSpec>();
                    var specToPoint = new Dictionary<GlobalMapNodeSpec, MapPoint>();
                    var firstSpecs = new List<GlobalMapNodeSpec>();
                    // #5.173 Task 2.3: one party-wide quest context per map decision.
                    QuestMapContext questCtx = null;
                    try
                    {
                        questCtx = QuestMapRouting.BuildContext(p1, p2, rs);
                        questCtx.TeamMinHpRatio = teamMinHpRatio;
                        questCtx.LowHp = teamMinHpRatio < 0.45;
                        questCtx.SpoilsHolder = p1 != null ? p1 : p2;
                        bool anyoneSpoils = QuestCardSemanticRegistry.DeckHasQuest(p1, QuestKind.SpoilsMap)
                            || QuestCardSemanticRegistry.DeckHasQuest(p2, QuestKind.SpoilsMap);
                        questCtx.SpoilsJustCollected = !anyoneSpoils && p1 != null && p1.Gold >= 500;
                    }
                    catch { questCtx = null; }
                    int partyCount = (rs.Players != null) ? rs.Players.Count : 1;
                    bool vetoEliteByGuard = AlphaDefectMacroEngine.ShouldVetoEliteRoutePure(
                        actIdx, teamAvgHpRatio, teamMinHpRatio, partyCount);
                    bool hasNonEliteChild = false;
                    if (vetoEliteByGuard)
                    {
                        for (int ci = 0; ci < travelableList.Count; ci++)
                        {
                            if (travelableList[ci] != null && travelableList[ci].PointType != MapPointType.Elite)
                            {
                                hasNonEliteChild = true;
                                break;
                            }
                        }
                    }
                    int skippedElites = 0;
                    foreach (MapPoint child in travelableList)
                    {
                        if (vetoEliteByGuard && hasNonEliteChild && child.PointType == MapPointType.Elite)
                        {
                            skippedElites++;
                            continue;
                        }
                        GlobalMapNodeSpec spec = BuildGlobalMapSubgraph(child, graphCache, questCtx);
                        if (spec != null)
                        {
                            specToPoint[spec] = child;
                            firstSpecs.Add(spec);
                        }
                    }
                    if (skippedElites > 0)
                    {
                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AutoClimb] low-hp-elite-veto act={0} floor={1} party={2} avgHp={3:F2} minHp={4:F2} skippedElites={5}",
                            actIdx, rs.TotalFloor, partyCount, teamAvgHpRatio, teamMinHpRatio, skippedElites));
                    }
                    if (firstSpecs.Count > 0)
                    {
                        globalPlan = PlanBestGlobalActRoute(
                            firstSpecs, actIdx, rs.TotalFloor,
                            teamMinHpRatio, teamAvgHpRatio, teamGold, teamHasProgress,
                            teamCombatReady, startPt.PointType.ToString());
                        if (globalPlan != null && globalPlan.BestFirstChild != null && specToPoint.ContainsKey(globalPlan.BestFirstChild))
                        {
                            bestDest = specToPoint[globalPlan.BestFirstChild];
                            bestMapScore = globalPlan.TotalScore;
                        }
                    }
                }
            }
            if (bestDest != null)
            {
                _lastVotedMapKey = voteKey;
                _lastVotedMapTicks = nowTicks;
                _autoTestNextActionAt = now + ActionDelay(1.5);
                string chosenPt = bestDest.PointType.ToString();
                int chosenFloorInAct = bestDest.coord.row + 1;
                string routeKey = "ACT" + actIdx + ":" + LearnedValueStore.GetHpBucket(teamMinHpRatio) + ":" + chosenPt;
                LearnedValueStore.RecordRunMacroDecision("route", routeKey, rs.TotalFloor);
                MacroTraceRecorder.RecordMapRouteDecision("P1", candidateTypes, chosenPt, mapDecisionSource, teamCombatReady, chosenFloorInAct);
                if (globalPlan != null && !string.IsNullOrEmpty(globalPlan.RouteSummary))
                {
                    LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][AutoClimb] Global route plan (totalScore={0:F1} elites={1} rest={2} shop={3} ready={4} endHp={5:F2} endGold={6}): {7}",
                        globalPlan.TotalScore, globalPlan.PlannedElites, globalPlan.PlannedRestSites, globalPlan.PlannedShops,
                        teamCombatReady, globalPlan.FinalMinHpRatio, globalPlan.FinalGold, globalPlan.RouteSummary));
                }
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][AutoClimb] Map voted next node type={0} coord=({1},{2}) act={3} floor={4} floorInAct={5} teamMinHp={6:F2} teamAvgHp={7:F2} gold={8} ready={9} readiness={10:F1} score={11:F1}",
                    chosenPt, bestDest.coord.col, bestDest.coord.row, actIdx, rs.TotalFloor, chosenFloorInAct, teamMinHpRatio, teamAvgHpRatio, teamGold, teamCombatReady, readinessScore, bestMapScore));
                RunManager.Instance.MapSelectionSynchronizer.OnLocalPlayerVotedFor(bestDest.coord);
                return true;
            }
            return false;
        }

        private static bool IsInstanceInHand(Player p, CardModel card)
        {
            if (p == null || card == null) return false;
            try
            {
                var pcs = p.PlayerCombatState;
                if (pcs == null || pcs.Hand == null || pcs.Hand.Cards == null) return false;
                var cards = pcs.Hand.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    if (object.ReferenceEquals(cards[i], card)) return true;
                }
            }
            catch { }
            return false;
        }

        private static CombatBotStateFingerprint BuildCombatBotStateFingerprint(CombatState cs, Player bot)
        {
            var fp = new CombatBotStateFingerprint();
            try
            {
                fp.EnemyHpSum = SumAliveEnemyHp(cs);
                if (bot != null)
                {
                    if (bot.Creature != null)
                    {
                        fp.BotBlock = Math.Max(0, bot.Creature.Block);
                        if (bot.Creature.Powers != null)
                        {
                            int pCnt = 0;
                            int pSum = 0;
                            for (int i = 0; i < bot.Creature.Powers.Count; i++)
                            {
                                var pw = bot.Creature.Powers[i];
                                if (pw == null || pw.Amount == 0) continue;
                                pCnt++;
                                pSum += pw.Amount;
                            }
                            fp.BotPowerCount = pCnt;
                            fp.BotPowerStackSum = pSum;
                        }
                    }
                    var pcs = bot.PlayerCombatState;
                    if (pcs != null)
                    {
                        fp.Energy = pcs.Energy;
                        fp.Stars = pcs.Stars;
                        if (pcs.Hand != null && pcs.Hand.Cards != null)
                        {
                            fp.HandCount = pcs.Hand.Cards.Count;
                            fp.HandInstanceHash = CombatBotStateFingerprint.ComputeHandInstanceHash(pcs.Hand.Cards as System.Collections.IList);
                        }
                        if (pcs.DiscardPile != null && pcs.DiscardPile.Cards != null)
                        {
                            fp.DiscardCount = pcs.DiscardPile.Cards.Count;
                        }
                        if (pcs.ExhaustPile != null && pcs.ExhaustPile.Cards != null)
                        {
                            fp.ExhaustCount = pcs.ExhaustPile.Cards.Count;
                        }
                    }
                }
            }
            catch { }
            return fp;
        }

        private static bool IsP1ChoiceOrDragActiveSafe()
        {
            try
            {
                if (TurnCoordinator.IsPlayer1InChoiceScreen()) return true;
                var hand = MegaCrit.Sts2.Core.Nodes.Combat.NPlayerHand.Instance;
                if (hand != null && TurnCoordinator.IsPlayer1HandBusy(hand)) return true;
            }
            catch { }
            return false;
        }

        private static void UpdateP2BlockedCardTracking(CombatState cs, Player p2)
        {
            try
            {
                if (cs == null || p2 == null) return;
                int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
                CombatBotStateFingerprint nowFp = BuildCombatBotStateFingerprint(cs, p2);
                object newlyBlacklisted;
                int failCount;
                CardModel last = CombatCardBlacklistAndWatchdog.GetPendingCardForBot(p2.NetId, cs.RoundNumber, combatGen) as CardModel;
                bool lastInHand = (last != null && IsInstanceInHand(p2, last));
                if (CombatCardBlacklistAndWatchdog.ObserveBeforeNextDecision(
                    p2.NetId, cs.RoundNumber, combatGen, lastInHand, nowFp, out newlyBlacklisted, out failCount))
                {
                    CardModel blkCard = newlyBlacklisted as CardModel;
                    LogInfo(string.Format("[AiTeammate][LocalDuo] bot-card-blacklisted owner=P{0} card={1} round={2} attempts={3}",
                        p2.NetId, blkCard != null && blkCard.Id != null ? blkCard.Id.Entry : "unknown", cs.RoundNumber, failCount));
                }
            }
            catch { }
        }

        private static bool IsP2CardBlocked(CardModel card, int round)
        {
            return IsP2CardBlockedForBot(0UL, card, round);
        }

        private static bool IsP2CardBlockedForBot(ulong botNetId, CardModel card, int round)
        {
            if (card == null) return false;
            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            if (botNetId != 0UL)
            {
                if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(botNetId, card, round, combatGen)) return true;
            }
            if (_p2BlockedCardRound != round) return false;
            if (_p2BlockedCardCount < P2BlockedCardLimit) return false;
            return object.ReferenceEquals(card, _p2BlockedCardInstance);
        }

        private static void ResetP2EndTurnBackoff(ulong netId = 0UL)
        {
            lock (P2EndTurnBackoffLock)
            {
                if (netId == 0UL)
                {
                    foreach (var kv in _p2EndTurnGuardByBot) kv.Value.Reset();
                    _p2EndTurnGuardByBot.Clear();
                    _p2EndTurnBackoffUntilByBot.Clear();
                    _p2EndTurnBackoffReportedAtByBot.Clear();
                    _headlessEndTurnBackoffFramesByBot.Clear();
                    return;
                }
                EndTurnRepeatGuard guard;
                if (_p2EndTurnGuardByBot.TryGetValue(netId, out guard)) guard.Reset();
                _p2EndTurnBackoffUntilByBot.Remove(netId);
                _p2EndTurnBackoffReportedAtByBot.Remove(netId);
                _headlessEndTurnBackoffFramesByBot.Remove(netId);
            }
        }

        // #5.213: called from the per-round reset so no bot inherits another bot's cooldown.
        public static void ResetAllP2EndTurnBackoffForNewRound()
        {
            ResetP2EndTurnBackoff(0UL);
        }


        /// <summary>
        /// Directive #5.188 T4.5: the turn number <c>EndPlayerTurnAction</c> /
        /// <c>UndoEndPlayerTurnAction</c> validate against is <c>PlayerCombatState.TurnNumber</c>,
        /// not <c>CombatState.RoundNumber</c>. IL of <c>EndPlayerTurnAction.ExecuteAction</c> reads
        /// <c>player.PlayerCombatState.TurnNumber</c> and, on mismatch, logs
        /// "Ignoring end turn action. Current turn number: X action turn number: Y" instead of
        /// calling <c>PlayerCmd.EndTurn</c> (UndoEndPlayerTurnAction does the same before
        /// <c>CombatManager.TryUndoReadyToEndTurn</c>). The two numbers normally agree, but they
        /// diverge after an extra/duplicated turn: live batch run 3 (floor 7, 2026-11-22 17:42) sat
        /// at RoundNumber=4 while P2.PlayerCombatState.TurnNumber was 5, so every action we built
        /// was silently rejected and the battle never advanced. Always ask the player state.
        /// </summary>
        public static int ResolvePlayerTurnNumber(Player p, CombatState cs)
        {
            try
            {
                if (p != null)
                {
                    var pcs = p.PlayerCombatState;
                    if (pcs != null) return pcs.TurnNumber;
                }
            }
            catch { }
            return cs != null ? cs.RoundNumber : 1;
        }

        private sealed class CachedBotCombatPlan
        {
            public int Round;
            public int EnemyHpSum;
            public int CoopStateVersion;
            public long BoardSignature;
            public string BlackboardSig;
            public List<NativePlannedAction> Steps;
            public int NextIdx;
        }
        private static readonly Dictionary<ulong, CachedBotCombatPlan> _cachedBotCombatPlans = new Dictionary<ulong, CachedBotCombatPlan>();
        private static int _coopPlanStateVersion = 0;
        private static int _lastObservedEnemyWeakStacks = -1;
        private static double _lastEnemyWeakPollAtSec = -10.0;
        private static CombatState _lastEnemyWeakPollCombatRef;
        private const double RenderedEnemyWeakPollIntervalSec = 0.1;
        private static Type _cachedTreasureSyncType;
        private static FieldInfo _cachedTreasureCurrentRoundField;
        private static bool _loggedTreasureRoundReadErr = false;
        private static readonly List<Player> _reusableLivingHumansBuf = new List<Player>(4);

        public static int CoopPlanStateVersion { get { return _coopPlanStateVersion; } }

        public static void InvalidateBotCombatPlans(string reason)
        {
            _coopPlanStateVersion++;
            _cachedBotCombatPlans.Clear();
            _lastEnemyWeakPollAtSec = -10.0;
            NativeTacticalRlEngine.ClearAllTimeSliceSearches(reason);
        }

        private static int ComputeTotalEnemyWeakStacks(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return 0;
            int total = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                total += LearnedValueStore.GetPowerAmountExact(e, "WEAK_POWER", "WeakPower");
            }
            return total;
        }

        private static int ComputeTotalEnemyVulnerableStacks(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return 0;
            int total = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                total += LearnedValueStore.GetPowerAmountExact(e, "VULNERABLE_POWER", "VulnerablePower");
            }
            return total;
        }

        private static long ComputeCoopBoardSignature(CombatState cs, Player actor)
        {
            long sig = 17L;
            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    var e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    sig = sig * 31L + e.CurrentHp;
                    sig = sig * 31L + Math.Max(0, e.Block);
                    if (e.Powers != null)
                    {
                        for (int pi = 0; pi < e.Powers.Count; pi++)
                        {
                            var pw = e.Powers[pi];
                            if (pw == null || pw.Amount == 0) continue;
                            sig = sig * 31L + pw.Amount + pw.GetType().Name.GetHashCode();
                        }
                    }
                }
            }
            if (actor != null && actor.PlayerCombatState != null)
            {
                sig = sig * 31L + actor.PlayerCombatState.Energy;
                int handCnt = (actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                    ? actor.PlayerCombatState.Hand.Cards.Count : 0;
                sig = sig * 31L + handCnt;
                if (actor.Creature != null && actor.Creature.Powers != null)
                {
                    for (int pi = 0; pi < actor.Creature.Powers.Count; pi++)
                    {
                        var pw = actor.Creature.Powers[pi];
                        if (pw == null || pw.Amount == 0) continue;
                        sig = sig * 31L + pw.Amount + pw.GetType().Name.GetHashCode();
                    }
                }
            }
            return sig;
        }

        private static int SumAliveEnemyHp(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return 0;
            int sum = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var e = cs.Enemies[i];
                if (e != null && e.IsAlive && e.CurrentHp > 0) sum += e.CurrentHp;
            }
            return sum;
        }

        private static bool BotHandContainsCard(Player bot, CardModel card)
        {
            if (bot == null || card == null || bot.PlayerCombatState == null || bot.PlayerCombatState.Hand == null || bot.PlayerCombatState.Hand.Cards == null)
                return false;
            var cards = bot.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                if (object.ReferenceEquals(cards[i], card)) return true;
            }
            return false;
        }

        private static bool HasPlayableNonStatusNonCurseCard(
            Player bot,
            int round,
            CardModel cooldownCard,
            bool inCooldownWindow,
            out CardModel firstUnblockedPlayable,
            out CardModel firstCooldownOnlyPlayable)
        {
            firstUnblockedPlayable = null;
            firstCooldownOnlyPlayable = null;
            if (bot == null || bot.PlayerCombatState == null || bot.PlayerCombatState.Energy < 1) return false;
            var hand = bot.PlayerCombatState.Hand;
            if (hand == null || hand.Cards == null) return false;
            for (int i = 0; i < hand.Cards.Count; i++)
            {
                CardModel c = hand.Cards[i];
                if (c == null) continue;
                if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse
                    || c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status)
                {
                    continue;
                }
                if (!TurnCoordinator.CheckIsPlayable(c)) continue;
                if (!TurnCoordinator.IsAffordable(c, bot)) continue;
                if (IsP2CardBlockedForBot(bot.NetId, c, round)) continue;
                if (inCooldownWindow && object.ReferenceEquals(c, cooldownCard))
                {
                    if (firstCooldownOnlyPlayable == null) firstCooldownOnlyPlayable = c;
                    continue;
                }
                if (firstUnblockedPlayable == null) firstUnblockedPlayable = c;
            }
            return firstUnblockedPlayable != null;
        }

        private static NativePlannedAction PickFirstLegalPlanStep(
            List<NativePlannedAction> plan,
            int startIdx,
            CombatState cs,
            Player p2,
            long nowTicks,
            out int chosenIdx)
        {
            chosenIdx = -1;
            if (plan == null || cs == null || p2 == null) return null;
            bool skipWallCooldowns = HeadlessClimbRuntime.IsHeadlessActive;
            for (int i = Math.Max(0, startIdx); i < plan.Count; i++)
            {
                var step = plan[i];
                if (step == null || step.Action == null) continue;
                if (step.Action.Kind == "use_potion" && step.PotionModel != null)
                {
                    if (IsPotionBlacklistedForTurn(p2.NetId, step.PotionModel, cs.RoundNumber))
                    {
                        continue;
                    }
                    if (!skipWallCooldowns && _p2LastPotionRound == cs.RoundNumber && (nowTicks - _p2LastPotionTicks) < 1200)
                    {
                        continue;
                    }
                    chosenIdx = i;
                    return step;
                }
                if (step.Action.Kind != "play_card" || step.CardModel == null) continue;
                if (!BotHandContainsCard(p2, step.CardModel)) continue;
                if (!TurnCoordinator.CheckIsPlayable(step.CardModel) || !TurnCoordinator.IsAffordable(step.CardModel, p2)) continue;
                if (IsP2CardBlockedForBot(p2.NetId, step.CardModel, cs.RoundNumber)) continue;
                if (!skipWallCooldowns
                    && IsBotLastPlayedCardInCooldown(p2.NetId, step.CardModel, cs.RoundNumber, nowTicks))
                {
                    continue;
                }
                chosenIdx = i;
                return step;
            }
            return null;
        }

        private static readonly HashSet<string> _failedPotionBlacklistThisTurn = new HashSet<string>();
        private static int _failedPotionBlacklistRound = -1;
        private static ulong _lastDispatchedPotionBotId = 0UL;
        private static MegaCrit.Sts2.Core.Models.PotionModel _lastDispatchedPotion = null;
        private static int _lastDispatchedPotionRound = -1;

        public static void ClearFailedPotionBlacklist()
        {
            _failedPotionBlacklistThisTurn.Clear();
            _failedPotionBlacklistRound = -1;
            _lastDispatchedPotionBotId = 0UL;
            _lastDispatchedPotion = null;
            _lastDispatchedPotionRound = -1;
        }

        private static string BuildFailedPotionKey(ulong botNetId, MegaCrit.Sts2.Core.Models.PotionModel potion)
        {
            string entry = (potion != null && potion.Id != null) ? potion.Id.Entry : "unknown";
            return botNetId + ":" + entry + ":" + (potion != null ? potion.GetHashCode() : 0);
        }

        public static void RefreshFailedPotionBlacklistForRound(CombatState cs, int round)
        {
            if (round != _failedPotionBlacklistRound)
            {
                _failedPotionBlacklistThisTurn.Clear();
                _failedPotionBlacklistRound = round;
                _lastDispatchedPotionBotId = 0UL;
                _lastDispatchedPotion = null;
                _lastDispatchedPotionRound = -1;
                return;
            }
            if (_lastDispatchedPotion != null && _lastDispatchedPotionRound == round && _lastDispatchedPotionBotId != 0UL
                && TurnCoordinator.P2PotionOpInFlightCount == 0 && cs != null && cs.Players != null)
            {
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    Player bp = cs.Players[i];
                    if (bp != null && bp.NetId == _lastDispatchedPotionBotId && bp.PotionSlots != null)
                    {
                        for (int s = 0; s < bp.PotionSlots.Count; s++)
                        {
                            if (object.ReferenceEquals(bp.PotionSlots[s], _lastDispatchedPotion))
                            {
                                string key = BuildFailedPotionKey(bp.NetId, _lastDispatchedPotion);
                                if (_failedPotionBlacklistThisTurn.Add(key))
                                {
                                    LogInfo("[AiTeammate][Potion] blacklisted-unconsumed-potion-for-turn key=" + key);
                                }
                                break;
                            }
                        }
                        break;
                    }
                }
                _lastDispatchedPotion = null;
            }
        }

        public static bool IsPotionBlacklistedForTurn(ulong botNetId, MegaCrit.Sts2.Core.Models.PotionModel potion, int round)
        {
            if (round != _failedPotionBlacklistRound)
            {
                _failedPotionBlacklistThisTurn.Clear();
                _failedPotionBlacklistRound = round;
                return false;
            }
            return potion != null && _failedPotionBlacklistThisTurn.Contains(BuildFailedPotionKey(botNetId, potion));
        }

        public static void MarkPotionFailedForTurn(ulong botNetId, MegaCrit.Sts2.Core.Models.PotionModel potion, int round)
        {
            if (potion == null) return;
            if (round != _failedPotionBlacklistRound)
            {
                _failedPotionBlacklistThisTurn.Clear();
                _failedPotionBlacklistRound = round;
            }
            _failedPotionBlacklistThisTurn.Add(BuildFailedPotionKey(botNetId, potion));
        }

        public static bool ValidatePotionTargetForBot(Player bot, MegaCrit.Sts2.Core.Models.PotionModel potion, MegaCrit.Sts2.Core.Entities.Creatures.Creature target)
        {
            if (bot == null || bot.Creature == null || !bot.Creature.IsAlive) return false;
            if (potion == null || potion.Owner != bot) return false;
            var tt = potion.TargetType;
            if (tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy ||
                tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly ||
                tt == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer)
            {
                if (target == null || !target.IsAlive) return false;
            }
            try
            {
                if (!potion.IsValidTarget(target)) return false;
            }
            catch
            {
                return false;
            }
            return true;
        }

        private static bool CanSwapLocalContextForBot(Player bot)
        {
            if (ObserverMode.IsObserverOnlyActive()) return false;
            if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return false;
            if (bot != null && HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot)) return false;
            return true;
        }

        public static bool CanSwapLocalContextForManualBotAction(Player bot)
        {
            return CanSwapLocalContextForBot(bot);
        }

        private static bool TryDispatchBotActionStep(
            CombatState cs,
            Player p2,
            NativePlannedAction nextPlay,
            CachedBotCombatPlan cachedPlan,
            int chosenPlanIdx,
            double now,
            long nowTicks)
        {
            if (nextPlay == null || nextPlay.Action == null || cs == null || p2 == null) return false;
            RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);
            if (nextPlay.Action.Kind == "use_potion" && nextPlay.PotionModel != null)
            {
                if (IsPotionBlacklistedForTurn(p2.NetId, nextPlay.PotionModel, cs.RoundNumber))
                {
                    LogInfo("[AiTeammate][Potion] skipped-blacklisted-potion P" + p2.NetId);
                    return false;
                }
                if (!ValidatePotionTargetForBot(p2, nextPlay.PotionModel, nextPlay.TargetCreature))
                {
                    LogInfo(string.Format("[AiTeammate][Potion] skipped-invalid-target bot=P{0} potion={1} target={2}",
                        p2.NetId,
                        nextPlay.PotionModel.Id != null ? nextPlay.PotionModel.Id.Entry : "unknown",
                        nextPlay.TargetCreature != null ? nextPlay.TargetCreature.Name : "null"));
                    MarkPotionFailedForTurn(p2.NetId, nextPlay.PotionModel, cs.RoundNumber);
                    return false;
                }
                _lastDispatchedPotionBotId = p2.NetId;
                _lastDispatchedPotion = nextPlay.PotionModel;
                _lastDispatchedPotionRound = cs.RoundNumber;
                bool allowPotCtxSwap = CanSwapLocalContextForBot(p2);
                ulong? prevNetId = allowPotCtxSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedPotCtx = false;
                try
                {
                    if (allowPotCtxSwap)
                    {
                        LocalContext.NetId = p2.NetId;
                        swappedPotCtx = true;
                    }
                    var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(nextPlay.PotionModel, nextPlay.TargetCreature, true);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
                }
                finally
                {
                    if (swappedPotCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevNetId;
                    }
                }
                _p2LastPotionRound = cs.RoundNumber;
                _p2LastPotionTicks = nowTicks;
                _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.55 : 0.18);
                LocalSquadManager5_209.RecordCombatBotActed(p2.NetId);
                CoopIntentBlackboard5_320.NotifyActionDispatched(cs, p2.NetId, null, nextPlay.TargetCreature);
                InvalidateBotCombatPlans("bot-potion");
                string potIdStr = nextPlay.PotionModel.Id != null ? nextPlay.PotionModel.Id.Entry : "unknown";
                LogInfo(string.Format("[AiTeammate][Potion] P{0} used potion={1} slot={2} target={3}",
                    p2.NetId, potIdStr,
                    nextPlay.PotionSlot,
                    nextPlay.TargetCreature != null ? nextPlay.TargetCreature.Name : "none"));
                LogInfo(string.Format("[AiTeammate][NativeP2] P{0} used potion={1} target={2}",
                    p2.NetId, potIdStr,
                    nextPlay.TargetCreature != null ? nextPlay.TargetCreature.Name : "none"));
                try { HeadlessClimbRuntime.NotifyProgress("bot_potion:" + potIdStr); } catch { }
                return true;
            }

            if (nextPlay.Action.Kind == "play_card" && nextPlay.CardModel != null)
            {
                int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
                CombatBotStateFingerprint beforeFp = BuildCombatBotStateFingerprint(cs, p2);
                bool allowCardCtxSwap = CanSwapLocalContextForBot(p2);
                ulong? prevNetId = allowCardCtxSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedCardCtx = false;
                try
                {
                    if (allowCardCtxSwap)
                    {
                        LocalContext.NetId = p2.NetId;
                        swappedCardCtx = true;
                    }
                    var action = new MegaCrit.Sts2.Core.GameActions.PlayCardAction(nextPlay.CardModel, nextPlay.TargetCreature);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
                    string stepActorTag = NativeTacticalRlEngine.ResolveActorTag(cs, p2);
                    NativeTacticalRlEngine.MarkStepExecuted(stepActorTag);
                }
                catch (Exception exPlay)
                {
                    int exFailCnt = CombatCardBlacklistAndWatchdog.RecordDispatchException(p2.NetId, nextPlay.CardModel, cs.RoundNumber, combatGen);
                    InvalidateBotCombatPlans("play-card-exception");
                    _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.25 : 0.12);
                    LogInfo(string.Format("[AiTeammate][LocalDuo] play-card-exception owner=P{0} card={1} failCount={2} ex={3}: {4}",
                        p2.NetId, nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown", exFailCnt, exPlay.GetType().Name, exPlay.Message));
                    return false;
                }
                finally
                {
                    if (swappedCardCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevNetId;
                    }
                }
                CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(p2.NetId, nextPlay.CardModel, cs.RoundNumber, combatGen, beforeFp);
                RecordP2LastPlayedCard(p2.NetId, nextPlay.CardModel, cs.RoundNumber, nowTicks);
                _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.55 : 0.18);
                LocalSquadManager5_209.RecordCombatBotActed(p2.NetId);
                var botCardPhase = CoopPhaseScheduler5_232.ClassifyCardPhase(nextPlay.CardModel, p2, CoopPhaseScheduler5_232.AllAliveEnemiesVulnerable(cs));
                CoopPhaseScheduler5_232.NotifyCardPlayed(cs.RoundNumber, p2.NetId, botCardPhase);
                CoopIntentBlackboard5_320.NotifyActionDispatched(cs, p2.NetId, nextPlay.CardModel, nextPlay.TargetCreature);
                if (HeadlessClimbRuntime.IsHeadlessActive
                    && !ObserverMode.IsObserverOnlyActive()
                    && cs.Players != null
                    && cs.Players.Count >= 2)
                {
                    InvalidateBotCombatPlans("headless-bot-card-" + botCardPhase);
                }
                else if (botCardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup
                    || botCardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup
                    || IsDebuffOrSetupCard(nextPlay.CardModel))
                {
                    InvalidateBotCombatPlans("bot-card-" + botCardPhase);
                }
                else if (cachedPlan != null && chosenPlanIdx >= 0)
                {
                    cachedPlan.NextIdx = chosenPlanIdx + 1;
                }
                if (nextPlay.TargetCreature != null && nextPlay.TargetCreature != p2.Creature &&
                    (nextPlay.CardModel.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly ||
                     nextPlay.CardModel.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer))
                {
                    LogInfo(string.Format("[AiTeammate][Coop] played MP card={0} target={1}",
                        nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown", nextPlay.TargetCreature.Name));
                }
                if (nextPlay.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack &&
                    nextPlay.TargetCreature != null &&
                    _lastTeamLethalLoggedRound != cs.RoundNumber &&
                    LearnedValueStore.IsTeamLethalOnTarget(cs, p2, nextPlay.TargetCreature))
                {
                    _lastTeamLethalLoggedRound = cs.RoundNumber;
                    LogInfo(string.Format("[AiTeammate][Coop] team-lethal-focus card={0} target={1} round={2}",
                        nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown",
                        nextPlay.TargetCreature.Name,
                        cs.RoundNumber));
                }
                LogInfo(string.Format("[AiTeammate][NativeP2] P{0} played card={1} target={2} remEnergy={3}",
                    p2.NetId,
                    nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown",
                    nextPlay.TargetCreature != null ? nextPlay.TargetCreature.Name : "none",
                    p2.PlayerCombatState != null ? p2.PlayerCombatState.Energy : 0));
                try { HeadlessClimbRuntime.NotifyProgress("bot_card:" + (nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown")); } catch { }
                return true;
            }
            return false;
        }

        private static double _playPhaseIdleSinceSec = 0.0;
        private static int _playPhaseIdleRound = -1;
        private static double _lastIdleRecoveryAtSec = 0.0;

        private static Player FindFirstAliveUnreadyBot(CombatState cs, CombatManager cm)
        {
            if (cs == null || cm == null || cs.Players == null) return null;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player pl = cs.Players[i];
                if (pl != null && LocalSquadManager5_209.IsAiBot(pl) && pl.Creature != null && pl.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(pl))
                {
                    return pl;
                }
            }
            return null;
        }

        private sealed class BotEndTurnSnapshot
        {
            public int RoundNumber;
            public int EndTurnEnergy;
            public int EndTurnHandCount;
            public int EndTurnStars;
            public int EndTurnEnemyVulnStacks;
            public bool P1WasReadyAtEnd;
            public int UndoCountThisRound;
            public long LastUndoTicks;
        }

        private static readonly Dictionary<ulong, BotEndTurnSnapshot> _botEndTurnSnapshots = new Dictionary<ulong, BotEndTurnSnapshot>();

        /// <summary>
        /// #5.242 Task 1: Pure gating check for auto-undoing a bot's EndPlayerTurn when a teammate
        /// grants resources (Energy, Hand cards, or Stars) mid-turn and the bot has a playable card.
        /// </summary>
        public static bool ShouldBotUndoEndTurn(
            bool botReadyToEnd,
            bool otherAliveNotReady,
            int undoCountThisRound,
            int energyNow,
            int energyAtEnd,
            int handNow,
            int handAtEnd,
            int starsNow,
            int starsAtEnd,
            bool hasPlayableCard)
        {
            if (!botReadyToEnd || !otherAliveNotReady) return false;
            if (undoCountThisRound >= 2) return false;
            if (!hasPlayableCard) return false;
            return energyNow > energyAtEnd || handNow > handAtEnd || starsNow > starsAtEnd;
        }

        /// <summary>
        /// v1.1.0 Sync-mode cooperative undo check: also triggers when P1 applies new Vulnerable
        /// AND the bot actually holds a playable Attack card (anti-churn debounce), or when P1 clicks UndoEndTurn.
        /// </summary>
        public static bool ShouldBotUndoEndTurnV110(
            bool botReadyToEnd,
            bool otherAliveNotReady,
            int undoCountThisRound,
            int energyNow,
            int energyAtEnd,
            int handNow,
            int handAtEnd,
            int starsNow,
            int starsAtEnd,
            bool hasPlayableCard,
            bool waitForHumanFirst,
            int enemyVulnNow,
            int enemyVulnAtEnd,
            bool hasPlayableAttackCard,
            bool p1WasReadyAtEnd,
            bool p1ReadyNow)
        {
            if (!botReadyToEnd || !otherAliveNotReady) return false;
            if (undoCountThisRound >= 2) return false;
            if (!hasPlayableCard) return false;
            if (energyNow > energyAtEnd || handNow > handAtEnd || starsNow > starsAtEnd)
            {
                return true;
            }
            if (!waitForHumanFirst)
            {
                if (enemyVulnNow > enemyVulnAtEnd && hasPlayableAttackCard)
                {
                    return true;
                }
                if (p1WasReadyAtEnd && !p1ReadyNow)
                {
                    return true;
                }
            }
            return false;
        }

        private static void ReadBotCombatResources(Player bot, out int energy, out int handCount, out int stars)
        {
            energy = 0;
            handCount = 0;
            stars = 0;
            if (bot == null) return;
            try
            {
                var pcs = bot.PlayerCombatState;
                if (pcs != null)
                {
                    energy = pcs.Energy;
                    stars = pcs.Stars;
                    if (pcs.Hand != null && pcs.Hand.Cards != null)
                    {
                        handCount = pcs.Hand.Cards.Count;
                    }
                }
            }
            catch { }
        }

        private static void RecordBotEndTurnSnapshot(Player bot, CombatState cs)
        {
            if (bot == null || cs == null) return;
            int e, h, s;
            ReadBotCombatResources(bot, out e, out h, out s);
            int vuln = ComputeTotalEnemyVulnerableStacks(cs);
            bool p1Ready = false;
            try
            {
                CombatManager cm = CombatManager.Instance;
                Player p1 = (cs.Players != null && cs.Players.Count > 0) ? cs.Players[0] : null;
                p1Ready = cm != null && p1 != null && cm.IsPlayerReadyToEndTurn(p1);
            }
            catch { }
            BotEndTurnSnapshot snap;
            if (_botEndTurnSnapshots.TryGetValue(bot.NetId, out snap) && snap != null && snap.RoundNumber == cs.RoundNumber)
            {
                snap.EndTurnEnergy = e;
                snap.EndTurnHandCount = h;
                snap.EndTurnStars = s;
                snap.EndTurnEnemyVulnStacks = vuln;
                snap.P1WasReadyAtEnd = p1Ready;
            }
            else
            {
                _botEndTurnSnapshots[bot.NetId] = new BotEndTurnSnapshot
                {
                    RoundNumber = cs.RoundNumber,
                    EndTurnEnergy = e,
                    EndTurnHandCount = h,
                    EndTurnStars = s,
                    EndTurnEnemyVulnStacks = vuln,
                    P1WasReadyAtEnd = p1Ready,
                    UndoCountThisRound = 0,
                    LastUndoTicks = 0
                };
            }
        }

        private static bool HasBotPlayableAttackCardForUndo(Player bot, int round)
        {
            if (bot == null) return false;
            try
            {
                var pcs = bot.PlayerCombatState;
                if (pcs == null || pcs.Hand == null || pcs.Hand.Cards == null) return false;
                var hand = pcs.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel hc = hand[i];
                    if (hc == null || hc.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) continue;
                    if (IsP2CardBlockedForBot(bot.NetId, hc, round)) continue;
                    if (!TurnCoordinator.CheckIsPlayable(hc, false)) continue;
                    int eCost = Math.Max(0, TurnCoordinator.GetCardEnergyCost(hc) + AfflictionSemanticRegistry.GetEffectiveCostDelta(hc));
                    if (eCost > pcs.Energy) continue;
                    int sCost = 0;
                    try { sCost = Math.Max(0, hc.CurrentStarCost); } catch { }
                    if (sCost > pcs.Stars) continue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool HasBotPlayableCardForUndo(Player bot)
        {
            if (bot == null) return false;
            try
            {
                if (TurnCoordinator.HasPlayableCards(bot)) return true;
                var pcs = bot.PlayerCombatState;
                if (pcs == null || pcs.Hand == null || pcs.Hand.Cards == null) return false;
                var hand = pcs.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel hc = hand[i];
                    if (hc == null) continue;
                    if (!TurnCoordinator.CheckIsPlayable(hc, false)) continue;
                    int eCost = TurnCoordinator.GetCardEnergyCost(hc) + AfflictionSemanticRegistry.GetEffectiveCostDelta(hc);
                    if (eCost > pcs.Energy) continue;
                    int sCost = 0;
                    try { sCost = Math.Max(0, hc.CurrentStarCost); } catch { }
                    if (sCost > pcs.Stars) continue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static readonly object _hybridUndoLock = new object();
        private static readonly HashSet<string> _hybridInFlightUndoKeys = new HashSet<string>();

        public static bool TryReserveHybridUndoEndTurnKey(int combatGen, int roundNumber, ulong botNetId)
        {
            string key = combatGen + ":" + roundNumber + ":" + botNetId;
            lock (_hybridUndoLock)
            {
                return _hybridInFlightUndoKeys.Add(key);
            }
        }

        public static void ClearHybridUndoEndTurnKeyForBot(ulong botNetId)
        {
            string suffix = ":" + botNetId;
            lock (_hybridUndoLock)
            {
                _hybridInFlightUndoKeys.RemoveWhere(delegate(string k) { return k != null && k.EndsWith(suffix, StringComparison.Ordinal); });
            }
        }

        public static void ClearAllHybridUndoEndTurnKeys()
        {
            lock (_hybridUndoLock)
            {
                _hybridInFlightUndoKeys.Clear();
            }
        }

        private static bool TryAutoUndoEndTurnForBots(double now, CombatManager cm, CombatState cs)
        {
            if (cm == null || cs == null || cs.Players == null || RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null)
            {
                return false;
            }
            long nowTicks = (long)Time.GetTicksMsec();
            int enemyVulnNow = ComputeTotalEnemyVulnerableStacks(cs);
            Player p1Check = (cs.Players != null && cs.Players.Count > 0) ? cs.Players[0] : null;
            bool p1ReadyNow = p1Check != null && cm.IsPlayerReadyToEndTurn(p1Check);
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player bot = cs.Players[i];
                if (bot == null || !LocalSquadManager5_209.IsAiBot(bot) || bot.Creature == null || !bot.Creature.IsAlive) continue;
                if (ManualBotPotionCommand5_330.IsBotBusyWithManualPotion(bot.NetId)) continue;
                if (!cm.IsPlayerReadyToEndTurn(bot))
                {
                    ClearHybridUndoEndTurnKeyForBot(bot.NetId);
                    continue;
                }

                int energyNow, handNow, starsNow;
                ReadBotCombatResources(bot, out energyNow, out handNow, out starsNow);

                BotEndTurnSnapshot snap;
                if (!_botEndTurnSnapshots.TryGetValue(bot.NetId, out snap) || snap == null || snap.RoundNumber != cs.RoundNumber)
                {
                    _botEndTurnSnapshots[bot.NetId] = new BotEndTurnSnapshot
                    {
                        RoundNumber = cs.RoundNumber,
                        EndTurnEnergy = energyNow,
                        EndTurnHandCount = handNow,
                        EndTurnStars = starsNow,
                        EndTurnEnemyVulnStacks = enemyVulnNow,
                        P1WasReadyAtEnd = p1ReadyNow,
                        UndoCountThisRound = 0,
                        LastUndoTicks = 0
                    };
                    continue;
                }

                if (!HeadlessClimbRuntime.IsHeadlessActive && (nowTicks - snap.LastUndoTicks) < 600) continue;

                bool otherAliveNotReady = false;
                for (int j = 0; j < cs.Players.Count; j++)
                {
                    Player other = cs.Players[j];
                    if (other == null || other.NetId == bot.NetId || other.Creature == null || !other.Creature.IsAlive) continue;
                    if (!cm.IsPlayerReadyToEndTurn(other))
                    {
                        otherAliveNotReady = true;
                        break;
                    }
                }
                if (!otherAliveNotReady) continue;

                bool canUnEnd = false;
                try { canUnEnd = cm.CanUnEndTurn(bot); } catch { }
                if (!canUnEnd) continue;

                bool hasPlayable = HasBotPlayableCardForUndo(bot);
                bool hasPlayableAttack = (enemyVulnNow > snap.EndTurnEnemyVulnStacks) && HasBotPlayableAttackCardForUndo(bot, cs.RoundNumber);
                if (!ShouldBotUndoEndTurnV110(
                    true, otherAliveNotReady, snap.UndoCountThisRound,
                    energyNow, snap.EndTurnEnergy,
                    handNow, snap.EndTurnHandCount,
                    starsNow, snap.EndTurnStars,
                    hasPlayable,
                    FlowCoordinator.IsSequentialBotTurnEffective(),
                    enemyVulnNow, snap.EndTurnEnemyVulnStacks,
                    hasPlayableAttack,
                    snap.P1WasReadyAtEnd, p1ReadyNow))
                {
                    if (!p1ReadyNow && snap.P1WasReadyAtEnd) snap.P1WasReadyAtEnd = false;
                    continue;
                }

                int prevE = snap.EndTurnEnergy;
                int prevH = snap.EndTurnHandCount;
                int prevS = snap.EndTurnStars;
                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot))
                {
                    int combatGenUndo = ReloadGenerationWatchdog5_262.CombatGen;
                    if (!TryReserveHybridUndoEndTurnKey(combatGenUndo, cs.RoundNumber, bot.NetId))
                    {
                        continue;
                    }
                    var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(bot, ResolvePlayerTurnNumber(bot, cs));
                    if (!HybridVirtualPeerPump.EnqueueBotActionToHost(bot.NetId, undoAct, "TryAutoUndoEndTurn"))
                    {
                        ClearHybridUndoEndTurnKeyForBot(bot.NetId);
                        continue;
                    }
                }
                else
                {
                    bool allowUndoCtxSwap = CanSwapLocalContextForBot(bot);
                    ulong? prevNetId = allowUndoCtxSwap ? LocalContext.NetId : (ulong?)null;
                    bool swappedUndoCtx = false;
                    try
                    {
                        if (allowUndoCtxSwap)
                        {
                            LocalContext.NetId = bot.NetId;
                            swappedUndoCtx = true;
                        }
                        var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(bot, ResolvePlayerTurnNumber(bot, cs));
                        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(undoAct);
                    }
                    finally
                    {
                        if (swappedUndoCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            LocalContext.NetId = prevNetId;
                        }
                    }
                }

                snap.UndoCountThisRound++;
                snap.LastUndoTicks = nowTicks;
                snap.EndTurnEnergy = energyNow;
                snap.EndTurnHandCount = handNow;
                snap.EndTurnStars = starsNow;
                snap.EndTurnEnemyVulnStacks = enemyVulnNow;
                snap.P1WasReadyAtEnd = p1ReadyNow;

                TurnCoordinator.ClearPerBotEndTurnStateForBot(bot.NetId, "bot-auto-undo-endturn");
                lock (P2EndTurnBackoffLock)
                {
                    _p2EndTurnBackoffUntilByBot.Remove(bot.NetId);
                    _p2EndTurnBackoffReportedAtByBot.Remove(bot.NetId);
                }
                GetP2EndTurnGuard(bot.NetId).ClearCount();
                _cachedBotCombatPlans.Remove(bot.NetId);
                CoopPhaseScheduler5_232.ClearDeferState(bot.NetId);
                CoopIntentBlackboard5_320.ClearActorIntent(bot.NetId, "bot-undo-endturn");
                TurnCoordinator.PendingP2EndTurn = false;
                TurnCoordinator.HasCompletedDeploymentThisTurn = false;
                _coopPlanStateVersion++;
                _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.15 : 0.10);

                LogInfo(string.Format(
                    "[AiTeammate][Coop] Bot P{0} auto UndoEndTurn triggered (energy/hand/stars changed: E {1}->{2}, H {3}->{4}, S {5}->{6}) -> resuming play!",
                    bot.NetId, prevE, energyNow, prevH, handNow, prevS, starsNow));
                return true;
            }
            return false;
        }

        private static bool TryP1EmergencyPotionRescueForBots(double now, CombatManager cm, CombatState cs)
        {
            if (cm == null || cs == null || RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null)
            {
                return false;
            }
            P1EmergencyPotionRescue.LiveRescuePlan plan;
            if (!P1EmergencyPotionRescue.TryFindLiveRescuePlan(cm, cs, out plan) || plan == null || plan.Bot == null || plan.Potion == null)
            {
                return false;
            }

            Player bot = plan.Bot;
            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            long nowMs = (long)Time.GetTicksMsec();

            if (cm.IsPlayerReadyToEndTurn(bot))
            {
                if (!cm.CanUnEndTurn(bot)) return false;
                if (!P1EmergencyPotionRescue.CanBotUndoForRescue(combatGen, cs.RoundNumber, bot.NetId, nowMs)) return false;

                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot))
                {
                    if (!TryReserveHybridUndoEndTurnKey(combatGen, cs.RoundNumber, bot.NetId)) return false;
                    var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(bot, ResolvePlayerTurnNumber(bot, cs));
                    if (!HybridVirtualPeerPump.EnqueueBotActionToHost(bot.NetId, undoAct, "TryP1EmergencyPotionRescue"))
                    {
                        ClearHybridUndoEndTurnKeyForBot(bot.NetId);
                        return false;
                    }
                }
                else
                {
                    bool allowUndoCtxSwap = CanSwapLocalContextForBot(bot);
                    ulong? prevNetId = allowUndoCtxSwap ? LocalContext.NetId : (ulong?)null;
                    bool swappedUndoCtx = false;
                    try
                    {
                        if (allowUndoCtxSwap)
                        {
                            LocalContext.NetId = bot.NetId;
                            swappedUndoCtx = true;
                        }
                        var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(bot, ResolvePlayerTurnNumber(bot, cs));
                        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(undoAct);
                    }
                    finally
                    {
                        if (swappedUndoCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            LocalContext.NetId = prevNetId;
                        }
                    }
                }

                P1EmergencyPotionRescue.MarkRescueUndoExecuted(combatGen, cs.RoundNumber, bot.NetId, nowMs);
                TurnCoordinator.ClearPerBotEndTurnStateForBot(bot.NetId, "coop-p1-rescue-undo");
                lock (P2EndTurnBackoffLock)
                {
                    _p2EndTurnBackoffUntilByBot.Remove(bot.NetId);
                    _p2EndTurnBackoffReportedAtByBot.Remove(bot.NetId);
                }
                GetP2EndTurnGuard(bot.NetId).ClearCount();
                _cachedBotCombatPlans.Remove(bot.NetId);
                CoopPhaseScheduler5_232.ClearDeferState(bot.NetId);
                CoopIntentBlackboard5_320.ClearActorIntent(bot.NetId, "bot-undo-endturn");
                TurnCoordinator.PendingP2EndTurn = false;
                _coopPlanStateVersion++;
                _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.15 : 0.12);

                LogInfo(string.Format(
                    "[AiTeammate][CoopRescue] bot=P{0} action=UndoEndTurn potion={1} target={2} reason={3} p1Hp={4}/{5} p1Blk={6} p1Inc={7}",
                    bot.NetId, plan.PotionId, plan.TargetLabel, plan.Reason, plan.P1Hp, plan.P1MaxHp, plan.P1Block, plan.P1Incoming));
                return true;
            }

            if (!P1EmergencyPotionRescue.CanBotExecuteRescuePotion(combatGen, cs.RoundNumber, bot.NetId, nowMs))
            {
                return false;
            }
            RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);
            if (IsPotionBlacklistedForTurn(bot.NetId, plan.Potion, cs.RoundNumber) ||
                !ValidatePotionTargetForBot(bot, plan.Potion, plan.TargetCreature))
            {
                LogInfo(string.Format("[AiTeammate][Potion] skipped-invalid-target bot=P{0} potion={1} target={2}",
                    bot.NetId, plan.PotionId ?? "unknown", plan.TargetCreature != null ? plan.TargetCreature.Name : "null"));
                MarkPotionFailedForTurn(bot.NetId, plan.Potion, cs.RoundNumber);
                return false;
            }
            _lastDispatchedPotionBotId = bot.NetId;
            _lastDispatchedPotion = plan.Potion;
            _lastDispatchedPotionRound = cs.RoundNumber;

            bool allowRescuePotCtxSwap = CanSwapLocalContextForBot(bot);
            ulong? prevPotNetId = allowRescuePotCtxSwap ? LocalContext.NetId : (ulong?)null;
            bool swappedRescuePotCtx = false;
            try
            {
                if (allowRescuePotCtxSwap)
                {
                    LocalContext.NetId = bot.NetId;
                    swappedRescuePotCtx = true;
                }
                var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(plan.Potion, plan.TargetCreature, true);
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
            }
            finally
            {
                if (swappedRescuePotCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                {
                    LocalContext.NetId = prevPotNetId;
                }
            }

            P1EmergencyPotionRescue.MarkRescuePotionExecuted(combatGen, cs.RoundNumber, bot.NetId, nowMs);
            _cachedBotCombatPlans.Remove(bot.NetId);
            _coopPlanStateVersion++;
            _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.20 : 0.25);

            LogInfo(string.Format(
                "[AiTeammate][CoopRescue] bot=P{0} potion={1} target={2} reason={3} p1Hp={4}/{5} p1Blk={6} p1Inc={7}",
                bot.NetId, plan.PotionId, plan.TargetLabel, plan.Reason, plan.P1Hp, plan.P1MaxHp, plan.P1Block, plan.P1Incoming));
            return true;
        }

        private static bool TrySoloSurvivorIdleRecovery(double now, CombatManager cm, CombatState cs)
        {
            if (cm == null || cs == null) return false;
            Player idleBot = FindFirstAliveUnreadyBot(cs, cm);
            if (idleBot != null && ManualBotPotionCommand5_330.IsBotBusyWithManualPotion(idleBot.NetId))
            {
                return false;
            }
            bool hasAliveUnreadyBot = idleBot != null;
            if (!hasAliveUnreadyBot)
            {
                _playPhaseIdleSinceSec = 0.0;
                return false;
            }
            if (_playPhaseIdleRound != cs.RoundNumber || _playPhaseIdleSinceSec <= 0.0)
            {
                _playPhaseIdleRound = cs.RoundNumber;
                _playPhaseIdleSinceSec = now;
                return false;
            }
            double idleSec = now - _playPhaseIdleSinceSec;
            bool isPlayerSide = cs.CurrentSide == MegaCrit.Sts2.Core.Combat.CombatSide.Player;
            bool isPlayPhase = RunManager.Instance != null
                && RunManager.Instance.ActionQueueSynchronizer != null
                && RunManager.Instance.ActionQueueSynchronizer.CombatState == MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase;
            bool isQueueEmpty = RunManager.Instance != null
                && RunManager.Instance.ActionQueueSet != null
                && RunManager.Instance.ActionQueueSet.IsEmpty;

            if (!SoloSurvivorIdleRecoveryPolicy5_238.ShouldTriggerIdleRecovery(
                isPlayerSide, isPlayPhase, isQueueEmpty, hasAliveUnreadyBot, idleSec))
            {
                return false;
            }
            if ((now - _lastIdleRecoveryAtSec) < 3.0) return false;
            _lastIdleRecoveryAtSec = now;

            // Clear stale backoff, repeat guard, plan cache, and CoopPhaseScheduler defer state.
            lock (P2EndTurnBackoffLock)
            {
                _p2EndTurnBackoffUntilByBot.Remove(idleBot.NetId);
                _p2EndTurnBackoffReportedAtByBot.Remove(idleBot.NetId);
            }
            GetP2EndTurnGuard(idleBot.NetId).ClearCount();
            _cachedBotCombatPlans.Remove(idleBot.NetId);
            CoopPhaseScheduler5_232.ClearDeferState(idleBot.NetId);
            CoopIntentBlackboard5_320.ClearActorIntent(idleBot.NetId, "idle-recovery");

            if (cm.PlayerActionsDisabled)
            {
                bool allHumansDead = LocalSquadManager5_209.FillLivingHumanPlayers(cs, _reusableLivingHumansBuf).Count == 0;
                if (allHumansDead)
                {
                    try
                    {
                        MethodInfo mSetDisabled = AccessTools.PropertySetter(typeof(CombatManager), "PlayerActionsDisabled");
                        if (mSetDisabled != null) mSetDisabled.Invoke(cm, new object[] { false });
                    }
                    catch { }
                }
            }

            long nowTicks = (long)Time.GetTicksMsec();
            if (SpireNetBrainAdapter.IsEnabled && !ObserverMode.IsObserverOnlyActive())
            {
                RunState snIdleRun = RunManager.Instance != null ? RunManager.Instance.State : null;
                if (!SpireNetBrainAdapter.HasThirdPartyCombatEntities(snIdleRun, cs, idleBot))
                {
                    RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);
                    if (TryExecuteSpireNetCombatStep(now, cm, cs, idleBot, false))
                    {
                        _playPhaseIdleSinceSec = now;
                        return true;
                    }
                }
            }

            var engine = P2DecisionEngineRegistry.GetNativeFallback();
            var replan = (engine != null) ? engine.DecideLiveDetailed(cs, idleBot) : null;
            int replanIdx;
            NativePlannedAction step = PickFirstLegalPlanStep(replan, 0, cs, idleBot, nowTicks, out replanIdx);
            string actionKind = SoloSurvivorIdleRecoveryPolicy5_238.ResolveRecoveryAction(step != null);

            LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "[AiTeammate][Coord] combat-idle-bot-recovery round={0} owner=P{1} idleSec={2:F1} action={3}",
                cs.RoundNumber, idleBot.NetId, idleSec, actionKind));

            if (step != null && TryDispatchBotActionStep(cs, idleBot, step, null, -1, now, nowTicks))
            {
                _playPhaseIdleSinceSec = now;
                return true;
            }

            string dedupReason;
            // Directive #5.332 (C-1): Clear stale ledger and pass isRetry=true when bot is still unready and queue is empty.
            if (!cm.IsPlayerReadyToEndTurn(idleBot) && RunManager.Instance != null && RunManager.Instance.ActionQueueSet != null && RunManager.Instance.ActionQueueSet.IsEmpty)
            {
                TurnCoordinator.ClearPerBotEndTurnStateForBot(idleBot.NetId, "SoloSurvivorIdleRecovery");
            }
            if (TurnCoordinator.TryRegisterP2EndTurnForRound(idleBot.NetId, cs.RoundNumber, "SoloSurvivorIdleRecovery", out dedupReason, true))
            {
                int endTurnNumber = ResolvePlayerTurnNumber(idleBot, cs);
                bool allowIdleEndCtxSwap = CanSwapLocalContextForBot(idleBot);
                ulong? prevEndNetId = allowIdleEndCtxSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedIdleEndCtx = false;
                try
                {
                    if (allowIdleEndCtxSwap)
                    {
                        LocalContext.NetId = idleBot.NetId;
                        swappedIdleEndCtx = true;
                    }
                    var endAct = new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(idleBot, endTurnNumber);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(endAct);
                }
                finally
                {
                    if (swappedIdleEndCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevEndNetId;
                    }
                }
                TurnCoordinator.HasCompletedDeploymentThisTurn = true;
                RecordBotEndTurnSnapshot(idleBot, cs);
                CoopIntentBlackboard5_320.NotifyActorEndTurn(cs, idleBot.NetId);
                InvalidateBotCombatPlans("idle-recovery-endturn");
                TurnCoordinator.RefreshP1EndTurnButtonState("idle-recovery-endturn");
                _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.9 : 0.18);
                _playPhaseIdleSinceSec = now;
                return true;
            }
            return false;
        }

        private static double _p1DragDeferStartedAtSec = 0.0;
        public const double MaxP1DragDeferSec = 4.0;
        private static double _renderBusyWaitStartedAtSec = 0.0;
        private static double _lastRenderBusyLogAtSec = -10.0;
        public const double MaxRenderBusyWaitSec = 8.0;

        public static bool ShouldWaitForRenderActionOrOverlay(
            bool isHeadless,
            bool executorRunning,
            int overlayScreenCount,
            double busyWaitSec,
            double maxWaitSec)
        {
            if (isHeadless) return false;
            if (!executorRunning && overlayScreenCount <= 0) return false;
            if (maxWaitSec > 0.0 && busyWaitSec >= maxWaitSec) return false;
            return true;
        }

        private static bool IsRenderActionOrOverlayBusySafe(out bool executorRunning, out int overlayScreenCount)
        {
            executorRunning = false;
            overlayScreenCount = 0;
            try
            {
                if (RunManager.Instance != null)
                {
                    var actionExecutor = RunManager.Instance.ActionExecutor;
                    if (actionExecutor != null && actionExecutor.IsRunning)
                    {
                        executorRunning = true;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] render-busy actionExecutor probe failed: " + ex.Message);
            }
            try
            {
                var stack = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance;
                if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0)
                {
                    overlayScreenCount = stack.ScreenCount;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] render-busy overlay probe failed: " + ex.Message);
            }
            return executorRunning || overlayScreenCount > 0;
        }
        private static double _lastMobileSearchAtSec = -10.0;
        public const double MobileSmoothSearchCooldownSec = 0.25;

        public static bool ShouldDeferBotForP1Drag(bool isHeadlessOrAutoP1, bool p1ChoiceOrDrag, double nowSec, out double deferredSec)
        {
            deferredSec = 0.0;
            if (isHeadlessOrAutoP1 || !p1ChoiceOrDrag)
            {
                _p1DragDeferStartedAtSec = 0.0;
                return false;
            }
            if (_p1DragDeferStartedAtSec <= 0.0 || nowSec < _p1DragDeferStartedAtSec)
            {
                _p1DragDeferStartedAtSec = nowSec;
            }
            deferredSec = nowSec - _p1DragDeferStartedAtSec;
            if (deferredSec >= MaxP1DragDeferSec)
            {
                return false;
            }
            return true;
        }

        public static void ResetP1DragDeferState()
        {
            _p1DragDeferStartedAtSec = 0.0;
        }

        public static double GetLastMobileSearchAtSecForTest()
        {
            return _lastMobileSearchAtSec;
        }

        public static bool CanRunMobileSmoothSearchCore(
            bool isHeadlessOrDualAi,
            bool isMobilePlatform,
            bool isHighPerfCombatAi,
            double nowSec)
        {
            if (isHeadlessOrDualAi)
            {
                return true;
            }
            if (!isMobilePlatform || isHighPerfCombatAi)
            {
                return true;
            }
            if (_lastMobileSearchAtSec > 0.0 && nowSec >= _lastMobileSearchAtSec && (nowSec - _lastMobileSearchAtSec) < MobileSmoothSearchCooldownSec)
            {
                return false;
            }
            return true;
        }

        public static bool CanRunMobileSmoothSearch(double nowSec)
        {
            return CanRunMobileSmoothSearchCore(
                HeadlessClimbRuntime.IsHeadlessActive || IsDualAiTestEnv(),
                FlowCoordinator.IsMobilePlatform(),
                FlowCoordinator.IsHighPerformanceCombatAiEffective(),
                nowSec);
        }

        public static void RecordMobileSmoothSearchAt(double nowSec)
        {
            _lastMobileSearchAtSec = nowSec;
        }

        public static void ResetMobileSmoothSearchCooldown()
        {
            _lastMobileSearchAtSec = -10.0;
        }

        public static void ResetCombatTickStateForCombatEndForTest()
        {
            ResetCombatTickStateForCombatEnd();
        }

        private static void ResetCombatTickStateForCombatEnd()
        {
            ResetP2EndTurnBackoff();
            EndTurnReplanGuard5_236.Reset();
            _lastObservedEnemyWeakStacks = -1;
            _lastEnemyWeakPollAtSec = -10.0;
            _lastEnemyWeakPollCombatRef = null;
            _playPhaseIdleSinceSec = 0.0;
            _playPhaseIdleRound = -1;
            _cachedBotCombatPlans.Clear();
            NativeTacticalRlEngine.ClearAllTimeSliceSearches("combat-end");
            _botEndTurnSnapshots.Clear();
            CoopIntentBlackboard5_320.ResetAll();
            _p1HeadlessUndoRound = -1;
            _p1HeadlessUndoCombatGen = -1;
            _p1HeadlessUndoCountThisRound = 0;
            _headlessLastSlotNetId = 0UL;
            _headlessLastSlotRound = -1;
            _headlessLastSlotGen = -1;
            TurnCoordinator.ResetHoldKillForCombatEnd("tick-not-in-combat");
            HumanFirstTurnGate.ResetAll("tick-not-in-combat");
            CombatCardBlacklistAndWatchdog.ResetAll("tick-not-in-combat");
            P1EmergencyPotionRescue.ResetAll();
            ManualBotPotionCommand5_330.ClearPendingUndoThrowSequence("combat-end");
            ResetP1DragDeferState();
            _renderBusyWaitStartedAtSec = 0.0;
            _lastRenderBusyLogAtSec = -10.0;
            ResetMobileSmoothSearchCooldown();
            ObserverMode.InvalidateCache();
        }

        private static bool TickP2NativeCombat(double now)
        {
            if (now < _p2NativeNextActionAt) return false;
            CombatManager cm = CombatManager.Instance;
            if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding)
            {
                // #5.188 T4.5: leaving combat must clear the stale-turn backoff so the next battle's
                // turn 1 is never pre-suppressed. (PlayerActionsDisabled is deliberately checked
                // *after* this: it flips on/off inside every P2 action scope and would otherwise
                // erase the repeat streak mid-storm.)
                ResetCombatTickStateForCombatEnd();
                return false;
            }
            CombatState cs = cm.DebugOnlyGetState();
            if (cs == null || cs.CurrentSide != MegaCrit.Sts2.Core.Combat.CombatSide.Player)
            {
                _playPhaseIdleSinceSec = 0.0;
                HumanFirstTurnGate.Evaluate(FlowCoordinator.IsSequentialBotTurnEffective(), HeadlessClimbRuntime.IsHeadlessActive || IsAutoClimbP1Active, true, false, cs != null ? cs.RoundNumber : 0, ReloadGenerationWatchdog5_262.CombatGen, true, false);
                return false;
            }
            bool shouldPollWeak = HeadlessClimbRuntime.IsHeadlessActive
                || _lastObservedEnemyWeakStacks < 0
                || !object.ReferenceEquals(_lastEnemyWeakPollCombatRef, cs)
                || now < _lastEnemyWeakPollAtSec
                || (now - _lastEnemyWeakPollAtSec) >= RenderedEnemyWeakPollIntervalSec;
            if (shouldPollWeak)
            {
                int enemyWeakStacksNow = ComputeTotalEnemyWeakStacks(cs);
                if (_lastObservedEnemyWeakStacks >= 0 && enemyWeakStacksNow != _lastObservedEnemyWeakStacks)
                {
                    InvalidateBotCombatPlans("enemy-weak-changed");
                }
                _lastObservedEnemyWeakStacks = enemyWeakStacksNow;
                _lastEnemyWeakPollAtSec = now;
                _lastEnemyWeakPollCombatRef = cs;
            }
            List<Player> livingHumansGate = LocalSquadManager5_209.FillLivingHumanPlayers(cs, _reusableLivingHumansBuf);
            Player p1Gate = (cs.Players != null && cs.Players.Count > 0) ? cs.Players[0] : null;
            bool p1DeadOrReady = true;
            if (livingHumansGate.Count > 0)
            {
                for (int hi = 0; hi < livingHumansGate.Count; hi++)
                {
                    if (!cm.IsPlayerReadyToEndTurn(livingHumansGate[hi]))
                    {
                        p1DeadOrReady = false;
                        break;
                    }
                }
            }
            if (cm.PlayerActionsDisabled && !p1DeadOrReady) return false;
            if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || cm.IsEnemyTurnStarted) return false;
            if (RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null || RunManager.Instance.ActionQueueSet == null) return false;
            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase) return false;
            if (!RunManager.Instance.ActionQueueSet.IsEmpty)
            {
                _playPhaseIdleSinceSec = 0.0;
                return false;
            }
            if (!ObserverMode.IsObserverOnlyActive()
                && cs.Players != null
                && cs.Players.Count >= 2
                && !HeadlessClimbRuntime.IsHeadlessActive)
            {
                bool execRunning;
                int overlayCount;
                if (IsRenderActionOrOverlayBusySafe(out execRunning, out overlayCount))
                {
                    if (_renderBusyWaitStartedAtSec <= 0.0)
                    {
                        _renderBusyWaitStartedAtSec = now;
                    }
                    double busyWaitSec = now - _renderBusyWaitStartedAtSec;
                    if (ShouldWaitForRenderActionOrOverlay(false, execRunning, overlayCount, busyWaitSec, MaxRenderBusyWaitSec))
                    {
                        if ((now - _lastRenderBusyLogAtSec) >= 2.0)
                        {
                            _lastRenderBusyLogAtSec = now;
                            BattleTraceRecorder.SafePrint(string.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "[AiTeammate][Coord] render-busy-wait executorRunning={0} overlayScreens={1} waitSec={2:F1}",
                                execRunning, overlayCount, busyWaitSec));
                        }
                        return false;
                    }
                    if ((now - _lastRenderBusyLogAtSec) >= 2.0)
                    {
                        _lastRenderBusyLogAtSec = now;
                        BattleTraceRecorder.SafePrint(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][Watchdog] render-busy-wait-cap-reached executorRunning={0} overlayScreens={1} waitSec={2:F1}",
                            execRunning, overlayCount, busyWaitSec));
                    }
                }
                else
                {
                    _renderBusyWaitStartedAtSec = 0.0;
                }
            }
            if (FlowCoordinator.CheckCombatReviewPause(cs)) return false;

            bool isHeadlessOrAutoP1 = HeadlessClimbRuntime.IsHeadlessActive || IsAutoClimbP1Active;
            bool p1AliveForGate = livingHumansGate.Count > 0 || (p1Gate != null && p1Gate.Creature != null && p1Gate.Creature.IsAlive && !LocalSquadManager5_209.IsAiBot(p1Gate));
            bool p1ReadyForGate = livingHumansGate.Count > 0 ? p1DeadOrReady : (p1Gate != null && cm.IsPlayerReadyToEndTurn(p1Gate));
            bool wasWaitingForHuman = HumanFirstTurnGate.IsWaitingForP1;
            HumanFirstTurnGate.GateState gateState = HumanFirstTurnGate.Evaluate(
                FlowCoordinator.IsSequentialBotTurnEffective(),
                isHeadlessOrAutoP1,
                true,
                true,
                cs.RoundNumber,
                ReloadGenerationWatchdog5_262.CombatGen,
                p1AliveForGate,
                p1ReadyForGate);
            if (gateState == HumanFirstTurnGate.GateState.WaitingForP1)
            {
                _playPhaseIdleSinceSec = 0.0;
                return false;
            }
            if (wasWaitingForHuman && gateState == HumanFirstTurnGate.GateState.ReleasedForRound)
            {
                _p2NativeNextActionAt = 0.0;
            }

            // v1.2.5 P0: Protect P1 drag/choice window from Bot enqueue preemption (with 4.0s deadlock cap).
            bool p1ChoiceOrDrag = !isHeadlessOrAutoP1 && IsP1ChoiceOrDragActiveSafe();
            double p1DragDeferredSec;
            if (ShouldDeferBotForP1Drag(isHeadlessOrAutoP1, p1ChoiceOrDrag, now, out p1DragDeferredSec))
            {
                return false;
            }

            if (TryP1EmergencyPotionRescueForBots(now, cm, cs)) return true;

            if (TryAutoUndoEndTurnForBots(now, cm, cs)) return true;

            if (TrySoloSurvivorIdleRecovery(now, cm, cs)) return true;

            if (SpireNetBrainAdapter.IsEnabled
                && !HeadlessClimbRuntime.IsHeadlessActive
                && !ObserverMode.IsObserverOnlyActive())
            {
                bool heldForHumanVuln;
                if (TryExecuteSpireNetLiveBotsJointStep(now, cm, cs, livingHumansGate, out heldForHumanVuln))
                {
                    return true;
                }
                if (heldForHumanVuln)
                {
                    _p2NativeNextActionAt = now + ActionDelay(0.18);
                    return false;
                }
            }

            Player p2 = LocalSquadManager5_209.PickNextActiveCombatBot(cs, cm);
            if (p2 != null && (ManualBotPotionCommand5_330.IsBotBusyWithManualPotion(p2.NetId) || IsBotInEndTurnBackoff(p2.NetId, now)))
            {
                p2 = PickNextNonBusyCombatBotFallback(cs, cm, now);
            }
            if (p2 == null || p2.Creature == null || !p2.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(p2)) return false;
            // #5.188 T4.5 + #5.213: honor the stale-turn backoff of THIS bot only.
            if (IsBotInEndTurnBackoff(p2.NetId, now)) return false;

            // Directive #5.170 Task 1.4 & #5.263 Module 2.3: update expanded per-bot card failure blacklist.
            UpdateP2BlockedCardTracking(cs, p2);

            // v1.1.0 Module 2.3: 8.0s turn stall watchdog (respects WaitForP1 and P1 choice/hand-drag).
            double botStalledSec;
            int curCombatGen = ReloadGenerationWatchdog5_262.CombatGen;
            if (CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(
                p2.NetId,
                cs.RoundNumber,
                curCombatGen,
                false,
                true,
                RunManager.Instance.ActionQueueSet.IsEmpty,
                p1ChoiceOrDrag,
                true,
                BuildCombatBotStateFingerprint(cs, p2),
                now,
                out botStalledSec))
            {
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][Watchdog] bot-turn-stall-force-endturn owner=P{0} round={1} gen={2} stalledSec={3:F1}",
                    p2.NetId, cs.RoundNumber, curCombatGen, botStalledSec));
                lock (P2EndTurnBackoffLock)
                {
                    _p2EndTurnBackoffUntilByBot.Remove(p2.NetId);
                    _p2EndTurnBackoffReportedAtByBot.Remove(p2.NetId);
                }
                GetP2EndTurnGuard(p2.NetId).ClearCount();
                _cachedBotCombatPlans.Remove(p2.NetId);
                CoopPhaseScheduler5_232.ClearDeferState(p2.NetId);

                string wdDedup;
                // Directive #5.332 (C-1): Clear stale ledger and pass isRetry=true for StallWatchdog8s recovery.
                if (!cm.IsPlayerReadyToEndTurn(p2))
                {
                    TurnCoordinator.ClearPerBotEndTurnStateForBot(p2.NetId, "StallWatchdog8s");
                }
                if (ReloadGenerationWatchdog5_262.IsCombatGenCurrent(curCombatGen)
                    && TurnCoordinator.TryRegisterP2EndTurnForRound(p2.NetId, cs.RoundNumber, "StallWatchdog8s", out wdDedup, true))
                {
                    int wdTurn = ResolvePlayerTurnNumber(p2, cs);
                    bool allowWdCtxSwap = CanSwapLocalContextForBot(p2);
                    ulong? prevWdNetId = allowWdCtxSwap ? LocalContext.NetId : (ulong?)null;
                    bool swappedWdCtx = false;
                    try
                    {
                        if (allowWdCtxSwap)
                        {
                            LocalContext.NetId = p2.NetId;
                            swappedWdCtx = true;
                        }
                        var wdEndAct = new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(p2, wdTurn);
                        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(wdEndAct);
                    }
                    finally
                    {
                        if (swappedWdCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            LocalContext.NetId = prevWdNetId;
                        }
                    }
                    RecordBotEndTurnSnapshot(p2, cs);
                    CoopIntentBlackboard5_320.NotifyActorEndTurn(cs, p2.NetId);
                    InvalidateBotCombatPlans("watchdog-8s-endturn");
                    TurnCoordinator.RefreshP1EndTurnButtonState("watchdog-8s-endturn");
                    _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.5 : 0.18);
                    return true;
                }
            }

            long nowTicks = (long)Time.GetTicksMsec();
            int enemyHpSum = SumAliveEnemyHp(cs);
            long boardSig = ComputeCoopBoardSignature(cs, p2);
            string bbSig = CoopIntentBlackboard5_320.GetTeammateIntentVersionSignature(cs, p2.NetId);
            List<NativePlannedAction> plan = null;
            int planStartIdx = 0;
            CachedBotCombatPlan cachedPlan = null;
            if (!HeadlessClimbRuntime.IsHeadlessActive &&
                _cachedBotCombatPlans.TryGetValue(p2.NetId, out cachedPlan) &&
                cachedPlan != null &&
                cachedPlan.Round == cs.RoundNumber &&
                cachedPlan.EnemyHpSum == enemyHpSum &&
                cachedPlan.CoopStateVersion == _coopPlanStateVersion &&
                cachedPlan.BoardSignature == boardSig &&
                cachedPlan.BlackboardSig == bbSig &&
                cachedPlan.Steps != null &&
                cachedPlan.NextIdx < cachedPlan.Steps.Count)
            {
                var peek = cachedPlan.Steps[cachedPlan.NextIdx];
                if (peek != null && peek.Action != null &&
                    ((peek.Action.Kind == "play_card" && peek.CardModel != null &&
                      BotHandContainsCard(p2, peek.CardModel) &&
                      TurnCoordinator.CheckIsPlayable(peek.CardModel) &&
                      TurnCoordinator.IsAffordable(peek.CardModel, p2) &&
                      !IsP2CardBlockedForBot(p2.NetId, peek.CardModel, cs.RoundNumber)) ||
                     peek.Action.Kind == "end_turn"))
                {
                    plan = cachedPlan.Steps;
                    planStartIdx = cachedPlan.NextIdx;
                }
            }
            if (plan == null)
            {
                string tsActorTag = NativeTacticalRlEngine.ResolveActorTag(cs, p2);
                bool resumingSlice = NativeTacticalRlEngine.HasActiveTimeSliceSearch(tsActorTag);
                if (!resumingSlice && !CanRunMobileSmoothSearch(now)) return false;
                if (!TryConsumePerFrameSearchQuota()) return false;
                var engine = P2DecisionEngineRegistry.GetNativeFallback();
                if (NativeTacticalRlEngine.ShouldUseMobileTimeSliceSearch())
                {
                    List<NativePlannedAction> tsPlan;
                    NativeTacticalRlEngine.TimeSliceSearchStatus status = engine.StepDecideLiveTimeSlice(
                        cs, p2, false, now, NativeTacticalRlEngine.GetEffectiveSliceBudgetMs(), out tsPlan);
                    if (status == NativeTacticalRlEngine.TimeSliceSearchStatus.InProgress)
                    {
                        return false;
                    }
                    plan = tsPlan;
                    RecordMobileSmoothSearchAt(now);
                }
                else
                {
                    plan = engine.DecideLiveDetailed(cs, p2);
                    RecordMobileSmoothSearchAt(now);
                }
                planStartIdx = 0;
                if (!HeadlessClimbRuntime.IsHeadlessActive)
                {
                    _cachedBotCombatPlans[p2.NetId] = new CachedBotCombatPlan
                    {
                        Round = cs.RoundNumber,
                        EnemyHpSum = enemyHpSum,
                        CoopStateVersion = _coopPlanStateVersion,
                        BoardSignature = boardSig,
                        BlackboardSig = bbSig,
                        Steps = plan,
                        NextIdx = 0
                    };
                    cachedPlan = _cachedBotCombatPlans[p2.NetId];
                }
            }
            NativePlannedAction nextPlay = null;
            int chosenPlanIdx = -1;
            bool skipWallCooldowns529 = HeadlessClimbRuntime.IsHeadlessActive;
            for (int i = planStartIdx; i < plan.Count; i++)
            {
                var step = plan[i];
                if (step == null || step.Action == null) continue;
                if (step.Action.Kind == "use_potion" && step.PotionModel != null)
                {
                    if (IsPotionBlacklistedForTurn(p2.NetId, step.PotionModel, cs.RoundNumber))
                    {
                        continue;
                    }
                    if (!skipWallCooldowns529 && _p2LastPotionRound == cs.RoundNumber && (nowTicks - _p2LastPotionTicks) < 1200)
                    {
                        continue;
                    }
                    nextPlay = step;
                    chosenPlanIdx = i;
                    break;
                }
                if (step.Action.Kind != "play_card" || step.CardModel == null) continue;
                if (IsP2CardBlockedForBot(p2.NetId, step.CardModel, cs.RoundNumber)) continue;
                if (!skipWallCooldowns529 && IsBotLastPlayedCardInCooldown(p2.NetId, step.CardModel, cs.RoundNumber, nowTicks))
                {
                    continue;
                }
                nextPlay = step;
                chosenPlanIdx = i;
                break;
            }

            Player p1 = (cs.Players != null && cs.Players.Count >= 1) ? cs.Players[0] : null;
            List<Player> livingHumans = LocalSquadManager5_209.FillLivingHumanPlayers(cs, _reusableLivingHumansBuf);
            bool p1StillActing = false;
            int p1KillRewardDmg = 0;
            bool p1HasKillReward = false;
            bool anyActingHumanHasVuln = false;
            if (livingHumans.Count > 0)
            {
                for (int hi = 0; hi < livingHumans.Count; hi++)
                {
                    Player h = livingHumans[hi];
                    if (h == null || h.Creature == null || !h.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(h)) continue;
                    p1StillActing = true;
                    if (!HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active)
                    {
                        int hKillDmg = 0;
                        if (HasPlayableKillRewardCard(cs, h, out hKillDmg))
                        {
                            p1HasKillReward = true;
                            if (hKillDmg > p1KillRewardDmg) p1KillRewardDmg = hKillDmg;
                        }
                        if (HasPlayableVulnerableCard(cs, h))
                        {
                            anyActingHumanHasVuln = true;
                        }
                    }
                }
            }
            else if (p1 != null && p1.Creature != null && p1.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(p1))
            {
                p1StillActing = true;
                p1HasKillReward = !HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active
                    && HasPlayableKillRewardCard(cs, p1, out p1KillRewardDmg);
                anyActingHumanHasVuln = !HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active
                    && HasPlayableVulnerableCard(cs, p1);
            }

            // #5.216 Task 2 & Task 3: Hold-Kill (F9) or ANY acting human kill-reward card (Feed/RitualDagger/LessonLearned/HandOfGreed)
            bool holdKillNow = ResolveHoldKillNow(TurnCoordinator.HoldKillEnabled, livingHumansGate.Count);
            if ((holdKillNow || p1HasKillReward) && nextPlay != null && WouldStepKillEnemy(cs, p2, nextPlay, holdKillNow, p1KillRewardDmg))
            {
                NativePlannedAction safeAlt = null;
                int safeAltIdx = -1;
                if (plan != null)
                {
                    for (int ni = chosenPlanIdx + 1; ni < plan.Count; ni++)
                    {
                        var alt = plan[ni];
                        if (alt == null || alt.Action == null) continue;
                        if (alt.Action.Kind == "play_card" && alt.CardModel != null && IsP2CardBlockedForBot(p2.NetId, alt.CardModel, cs.RoundNumber)) continue;
                        if (!WouldStepKillEnemy(cs, p2, alt, holdKillNow, p1KillRewardDmg))
                        {
                            safeAlt = alt;
                            safeAltIdx = ni;
                            break;
                        }
                    }
                }
                nextPlay = safeAlt;
                chosenPlanIdx = safeAltIdx;
                if (nextPlay == null)
                {
                    LogInfo(string.Format("[AiTeammate][Coop] hold-kill-skip P{0} reason={1}",
                        p2.NetId, holdKillNow ? "F9-hold-kill" : "p1-kill-reward-card"));
                }
            }
            if (!HeadlessClimbRuntime.IsHeadlessActive && p1StillActing)
            {
                bool p2NextIsTeamBuff = nextPlay != null && nextPlay.Action != null && nextPlay.Action.Kind == "play_card" && nextPlay.CardModel != null &&
                    (nextPlay.CardModel.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyAlly ||
                     nextPlay.CardModel.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyPlayer ||
                     nextPlay.CardModel.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllAllies);
                bool p2NextIsPureAttack = nextPlay != null && nextPlay.Action != null && nextPlay.Action.Kind == "play_card" &&
                    nextPlay.CardModel != null && nextPlay.CardModel.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack &&
                    !IsDebuffOrSetupCard(nextPlay.CardModel);
                bool p2WantsEndTurn = nextPlay == null;
                bool isHumanP1Rendered = !HeadlessClimbRuntime.IsHeadlessActive && !IsAutoClimbP1Active;
                bool p1HasPlayableVuln = isHumanP1Rendered && anyActingHumanHasVuln;
                bool allEnemiesVulnNow = CoopPhaseScheduler5_232.AllAliveEnemiesVulnerable(cs);
                var p1Phase = isHumanP1Rendered ? CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn : CoopPhaseScheduler5_232.EvaluatePlayerPhase(cs, cm, p1, allEnemiesVulnNow);
                var p2Phase = isHumanP1Rendered ? CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn : CoopPhaseScheduler5_232.EvaluatePlayerPhase(cs, cm, p2, allEnemiesVulnNow);
                bool aiP1HigherPriority = !isHumanP1Rendered && CoopPhaseScheduler5_232.ShouldYieldPureAttackByPhase(p2Phase, p1Phase);
                bool p1AiHasSetupOrCycle = !isHumanP1Rendered && (p1Phase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup
                    || p1Phase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup
                    || p1Phase == CoopPhaseScheduler5_232.CoopTurnPhase.LethalBypass);
                bool shouldYieldForOpener = p1HasPlayableVuln || (!isHumanP1Rendered && (aiP1HigherPriority || (HasPlayableOpenerOrDebuff(cs, p1) && p2Phase == CoopPhaseScheduler5_232.CoopTurnPhase.DamageOrBlock)));
                long yieldCapMs = p1HasPlayableVuln ? 5000L : (p2WantsEndTurn ? CoopPhaseScheduler5_232.MaxEndTurnDeferMs : 2500L);

                if (p2NextIsTeamBuff)
                {
                    LogInfo(string.Format("[AiTeammate][Coop] p2-buff-for-p1 card={0} round={1}",
                        nextPlay.CardModel.Id != null ? nextPlay.CardModel.Id.Entry : "unknown", cs.RoundNumber));
                }
                else if ((p2WantsEndTurn && (isHumanP1Rendered || p1AiHasSetupOrCycle)) || (p2NextIsPureAttack && shouldYieldForOpener))
                {
                    // #5.215 Task 5 + #5.232: If teammate has Vulnerable/Setup/Cycle and bot has non-attack cards
                    // (Block/Power/Setup/Debuff) later in the plan, interleave those first instead of idling!
                    if ((p1HasPlayableVuln || aiP1HigherPriority) && p2NextIsPureAttack && plan != null)
                    {
                        bool teammateHasPlayableWeak = HasAnyTeammatePlayableWeakOrAtkDown(cs, cm, p2, isHumanP1Rendered);
                        for (int ni = chosenPlanIdx + 1; ni < plan.Count; ni++)
                        {
                            var alt = plan[ni];
                            if (alt == null || alt.Action == null || alt.Action.Kind != "play_card" || alt.CardModel == null) continue;
                            if (IsP2CardBlockedForBot(p2.NetId, alt.CardModel, cs.RoundNumber)) continue;
                            if (IsAllowedOpenerInterleaveCard(alt.CardModel, teammateHasPlayableWeak))
                            {
                                nextPlay = alt;
                                chosenPlanIdx = ni;
                                p2NextIsPureAttack = false;
                                break;
                            }
                        }
                    }
                    if ((p2WantsEndTurn && (isHumanP1Rendered || p1AiHasSetupOrCycle)) || (p2NextIsPureAttack && shouldYieldForOpener))
                    {
                        int botYieldedRound = -1;
                        _p2YieldedRoundByBot.TryGetValue(p2.NetId, out botYieldedRound);
                        long botYieldStartTicks = 0L;
                        _p2YieldStartTicksByBot.TryGetValue(p2.NetId, out botYieldStartTicks);
                        if (botYieldedRound != cs.RoundNumber)
                        {
                            _p2YieldedRoundByBot[p2.NetId] = cs.RoundNumber;
                            _p2YieldStartTicksByBot[p2.NetId] = nowTicks;
                            botYieldStartTicks = nowTicks;
                        }
                        if ((nowTicks - botYieldStartTicks) < yieldCapMs)
                        {
                            int botYieldLoggedRound = -1;
                            _p2YieldLoggedRoundByBot.TryGetValue(p2.NetId, out botYieldLoggedRound);
                            if (botYieldLoggedRound != cs.RoundNumber)
                            {
                                _p2YieldLoggedRoundByBot[p2.NetId] = cs.RoundNumber;
                                LogInfo(string.Format("[AiTeammate][Coop] p1-opener-first owner=P{0} round={1} reason={2} capMs={3}",
                                    p2.NetId,
                                    cs.RoundNumber,
                                    p2WantsEndTurn ? "wait_p1_before_end_turn" : (p1HasPlayableVuln ? "wait_p1_vulnerable" : (p1Phase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup ? "p1_cycle_setup" : "p1_has_opener_debuff")),
                                    yieldCapMs));
                            }
                            _p2NativeNextActionAt = now + ActionDelay(0.18);
                            return false;
                        }
                    }
                }
            }

            if (nextPlay != null)
            {
                if (TryDispatchBotActionStep(cs, p2, nextPlay, cachedPlan, chosenPlanIdx, now, nowTicks))
                {
                    return true;
                }
            }

            // Directive #5.236 Task 1.1: Never end turn prematurely when bot still has energy >= 1 and a playable non-status/non-curse card.
            if (TryExecuteBotReplanStep(now, nowTicks, cs, p2, holdKillNow, p1KillRewardDmg, false))
            {
                return true;
            }
            if (p2.PlayerCombatState != null && p2.PlayerCombatState.Energy >= 1)
            {
                CardModel botLastCard;
                int botLastRound;
                long botLastTicks;
                GetP2LastPlayedCard(p2.NetId, out botLastCard, out botLastRound, out botLastTicks);
                bool inCardCooldown = !HeadlessClimbRuntime.IsHeadlessActive && botLastRound == cs.RoundNumber && (nowTicks - botLastTicks) < 1200;
                CardModel unblockedPlayableCard;
                CardModel cooldownOnlyPlayableCard;
                if (!HasPlayableNonStatusNonCurseCard(p2, cs.RoundNumber, botLastCard, inCardCooldown, out unblockedPlayableCard, out cooldownOnlyPlayableCard)
                    && cooldownOnlyPlayableCard != null)
                {
                    _p2NativeNextActionAt = now + ActionDelay(0.25);
                    return false;
                }
            }

            return TryExecuteBotEndTurnStep(now, cm, cs, p2, "NativeTacticalRlEngine");
        }

        private static bool TryExecuteBotReplanStep(
            double now,
            long nowTicks,
            CombatState cs,
            Player p2,
            bool holdKillNow,
            int p1KillRewardDmg,
            bool bypassPerFrameQuota)
        {
            if (p2 == null || p2.PlayerCombatState == null || p2.PlayerCombatState.Energy < 1) return false;
            CardModel botLastCard;
            int botLastRound;
            long botLastTicks;
            GetP2LastPlayedCard(p2.NetId, out botLastCard, out botLastRound, out botLastTicks);
            bool inCardCooldown = !HeadlessClimbRuntime.IsHeadlessActive && botLastRound == cs.RoundNumber && (nowTicks - botLastTicks) < 1200;
            CardModel unblockedPlayableCard;
            CardModel cooldownOnlyPlayableCard;
            if (!HasPlayableNonStatusNonCurseCard(p2, cs.RoundNumber, botLastCard, inCardCooldown, out unblockedPlayableCard, out cooldownOnlyPlayableCard))
            {
                return false;
            }
            if (!bypassPerFrameQuota && !TryConsumePerFrameSearchQuota()) return false;
            if (!EndTurnReplanGuard5_236.TryConsume(p2.NetId, cs.RoundNumber)) return false;

            _cachedBotCombatPlans.Remove(p2.NetId);
            if (SpireNetBrainAdapter.IsEnabled && !ObserverMode.IsObserverOnlyActive())
            {
                RunState snReplanRun = RunManager.Instance != null ? RunManager.Instance.State : null;
                if (!SpireNetBrainAdapter.HasThirdPartyCombatEntities(snReplanRun, cs, p2))
                {
                    RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);
                    if (CombatManager.Instance != null && TryExecuteSpireNetCombatStep(now, CombatManager.Instance, cs, p2, false))
                    {
                        _playPhaseIdleSinceSec = now;
                        return true;
                    }
                }
            }
            var replanEngine = P2DecisionEngineRegistry.GetNativeFallback();
            var replan = (replanEngine != null) ? replanEngine.DecideLiveDetailed(cs, p2) : null;
            int replanIdx;
            NativePlannedAction replanPlay = PickFirstLegalPlanStep(replan, 0, cs, p2, nowTicks, out replanIdx);
            if (replanPlay != null && (holdKillNow || p1KillRewardDmg > 0) && WouldStepKillEnemy(cs, p2, replanPlay, holdKillNow, p1KillRewardDmg))
            {
                NativePlannedAction safeReplanAlt = null;
                int safeReplanAltIdx = -1;
                if (replan != null)
                {
                    for (int ni = replanIdx + 1; ni < replan.Count; ni++)
                    {
                        var alt = replan[ni];
                        if (alt == null || alt.Action == null) continue;
                        if (alt.Action.Kind == "play_card" && alt.CardModel != null && IsP2CardBlockedForBot(p2.NetId, alt.CardModel, cs.RoundNumber)) continue;
                        if (!WouldStepKillEnemy(cs, p2, alt, holdKillNow, p1KillRewardDmg))
                        {
                            safeReplanAlt = alt;
                            safeReplanAltIdx = ni;
                            break;
                        }
                    }
                }
                replanPlay = safeReplanAlt;
                replanIdx = safeReplanAltIdx;
            }
            if (replanPlay != null)
            {
                string savedCardName = replanPlay.CardModel != null && replanPlay.CardModel.Id != null
                    ? replanPlay.CardModel.Id.Entry
                    : (replanPlay.PotionModel != null && replanPlay.PotionModel.Id != null ? replanPlay.PotionModel.Id.Entry : "unknown");
                LogInfo(string.Format("[AiTeammate][NativeP2] endturn-replan-saved P{0} round={1} energy={2} card={3}",
                    p2.NetId, cs.RoundNumber, p2.PlayerCombatState.Energy, savedCardName));
                if (TryDispatchBotActionStep(cs, p2, replanPlay, null, -1, now, nowTicks))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryExecuteBotEndTurnStep(
            double now,
            CombatManager cm,
            CombatState cs,
            Player p2,
            string caller)
        {
            // No more playable cards for this bot -> end THIS bot's turn.
            int endTurnNumber = ResolvePlayerTurnNumber(p2, cs);
            EndTurnRepeatGuard botEndTurnGuard = GetP2EndTurnGuard(p2.NetId);
            if (botEndTurnGuard.ShouldBackOff(endTurnNumber))
            {
                // Directive #5.188 T4.5: the native is rejecting our end turn for this turn number
                // (see ResolvePlayerTurnNumber). Stop hammering it - the previous loop enqueued 157
                // rejected actions in one minute, which also starved the room/map progression path
                // because TickP2NativeCombat returns true and short-circuits TickDualAiAutoClimb.
                botEndTurnGuard.ClearCount();
                if (HeadlessClimbRuntime.IsHeadlessActive)
                {
                    lock (P2EndTurnBackoffLock)
                    {
                        _headlessEndTurnBackoffFramesByBot[p2.NetId] = EndTurnRepeatBackoffLimit;
                    }
                    LogInfo(string.Format("[AiTeammate][LocalDuo] headless-endturn-repeat-backoff turn={0} owner=P{1} repeats={2} frames={3}",
                        endTurnNumber, p2.NetId, EndTurnRepeatBackoffLimit, EndTurnRepeatBackoffLimit));
                    return false;
                }
                bool shouldLogBackoff = false;
                lock (P2EndTurnBackoffLock)
                {
                    _p2EndTurnBackoffUntilByBot[p2.NetId] = now + EndTurnRepeatBackoffSeconds;
                    double lastReport;
                    _p2EndTurnBackoffReportedAtByBot.TryGetValue(p2.NetId, out lastReport);
                    if (now - lastReport >= 5.0)
                    {
                        _p2EndTurnBackoffReportedAtByBot[p2.NetId] = now;
                        shouldLogBackoff = true;
                    }
                }
                _p2NativeNextActionAt = now + 0.25;
                if (shouldLogBackoff)
                {
                    LogInfo(string.Format("[AiTeammate][LocalDuo] p2-endturn-repeat-backoff turn={0} owner=P{1} repeats={2} cooldown={3:F0}s",
                        endTurnNumber, p2.NetId, EndTurnRepeatBackoffLimit, EndTurnRepeatBackoffSeconds));
                }
                return false;
            }

            // #5.213 + #5.332 (C-1/C-3): Construct EndPlayerTurnAction first and pass it into CheckP2EndTurnGate
            // so per-bot isolation applies (Bot A's in-flight cards never block Bot B) and never burn ledger on blocked requests.
            var endAct = new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(p2, endTurnNumber);
            if (!TurnCoordinator.CheckP2EndTurnGate(p2, caller, endAct))
            {
                _p2NativeNextActionAt = now + ActionDelay(0.9);
                return false;
            }

            // #5.213: register with the shared per-bot ledger BEFORE enqueuing. A second call
            // from the same bot in the same round is a no-op; other bots remain unaffected.
            if (FlowCoordinator.IsDecisionXrayLogEffective())
            {
                try { NativeTacticalRlEngine.ReconcileAndClearSimExpectation(cs, p2); } catch { }
            }
            string dedupReason;
            if (!TurnCoordinator.TryRegisterP2EndTurnForRound(p2.NetId, cs.RoundNumber, caller, out dedupReason))
            {
                LogInfo(string.Format("[AiTeammate][NativeP2] p2-end-turn-deduped turn={0} owner=P{1} reason={2}",
                    cs.RoundNumber, p2.NetId, dedupReason));
                _p2NativeNextActionAt = now + ActionDelay(0.9);
                return false;
            }

            bool allowEndCtxSwap = CanSwapLocalContextForBot(p2);
            ulong? prevEndNetId = allowEndCtxSwap ? LocalContext.NetId : (ulong?)null;
            bool swappedEndCtx = false;
            try
            {
                if (allowEndCtxSwap)
                {
                    LocalContext.NetId = p2.NetId;
                    swappedEndCtx = true;
                }
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(endAct);
            }
            catch (Exception exEndEnq)
            {
                TurnCoordinator.ClearPerBotEndTurnStateForBot(p2.NetId, "bot-endturn-enqueue-exception");
                BattleTraceRecorder.SafePrintErr("[AiTeammate][NativeP2] RequestEnqueue(EndPlayerTurnAction) error: " + exEndEnq.Message);
                return false;
            }
            finally
            {
                if (swappedEndCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                {
                    LocalContext.NetId = prevEndNetId;
                }
            }
            botEndTurnGuard.Observe(endTurnNumber);
            TurnCoordinator.HasCompletedDeploymentThisTurn = true;
            RecordBotEndTurnSnapshot(p2, cs);
            CoopIntentBlackboard5_320.NotifyActorEndTurn(cs, p2.NetId);
            InvalidateBotCombatPlans("bot-endturn");
            TurnCoordinator.RefreshP1EndTurnButtonState("native-bot-endturn");
            _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.9 : 0.18);
            LogInfo(string.Format("[AiTeammate][NativeP2] P{0} ended turn via {1}", p2.NetId, caller));
            try { HeadlessClimbRuntime.NotifyProgress("bot_endturn:P" + p2.NetId); } catch { }
            return true;
        }

        private static int _p1HeadlessUndoRound = -1;
        private static int _p1HeadlessUndoCombatGen = -1;
        private static int _p1HeadlessUndoCountThisRound = 0;
        private static ulong _headlessLastSlotNetId = 0UL;
        private static int _headlessLastSlotRound = -1;
        private static int _headlessLastSlotGen = -1;

        private static Player PickNextNonBusyCombatBotFallback(CombatState cs, CombatManager cm, double nowSec)
        {
            if (cs == null || cm == null || cs.Players == null) return null;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player cand = cs.Players[i];
                if (cand == null || !LocalSquadManager5_209.IsAiBot(cand)) continue;
                if (cand.Creature == null || !cand.Creature.IsAlive || cand.Creature.CurrentHp <= 0) continue;
                if (ManualBotPotionCommand5_330.IsBotBusyWithManualPotion(cand.NetId)) continue;
                if (IsBotInEndTurnBackoff(cand.NetId, nowSec)) continue;
                try
                {
                    if (!cm.IsPlayerReadyToEndTurn(cand))
                    {
                        return cand;
                    }
                }
                catch (Exception exReady)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] PickNextNonBusyCombatBotFallback error: " + exReady.Message);
                }
            }
            return null;
        }

        private static bool TryAutoUndoEndTurnForHeadlessP1(double now, CombatManager cm, CombatState cs, Player p1)
        {
            if (cm == null || cs == null || p1 == null || p1.Creature == null || !p1.Creature.IsAlive) return false;
            if (!cm.IsPlayerReadyToEndTurn(p1) || !cm.CanUnEndTurn(p1)) return false;
            if (_p1HeadlessUndoCountThisRound >= 2) return false;
            bool otherAliveNotReady = false;
            if (cs.Players != null)
            {
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    Player pl = cs.Players[i];
                    if (pl == null || pl.NetId == p1.NetId || pl.Creature == null || !pl.Creature.IsAlive) continue;
                    if (!cm.IsPlayerReadyToEndTurn(pl))
                    {
                        otherAliveNotReady = true;
                        break;
                    }
                }
            }
            if (!otherAliveNotReady) return false;
            if (p1.PlayerCombatState == null || p1.PlayerCombatState.Hand == null || p1.PlayerCombatState.Hand.Cards == null) return false;

            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            var p1Hand = p1.PlayerCombatState.Hand.Cards;
            CardModel undoTriggerCard = null;
            for (int hi = 0; hi < p1Hand.Count; hi++)
            {
                CardModel hc = p1Hand[hi];
                if (hc == null) continue;
                if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(p1.NetId, hc, cs.RoundNumber, combatGen)) continue;
                if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, p1)) continue;
                double sc = 0.0;
                if (hc.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy && cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        var en = cs.Enemies[ei];
                        if (en != null && en.IsAlive && en.CurrentHp > 0)
                        {
                            sc = Math.Max(sc, LearnedValueStore.ScoreCombatCardPlay(cs, p1, hc, en));
                        }
                    }
                }
                else
                {
                    double mpB;
                    var ft = LearnedValueStore.SelectBestFriendlyTarget(cs, p1, hc, out mpB);
                    sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, hc, ft);
                }
                if (sc > 5.0)
                {
                    undoTriggerCard = hc;
                    break;
                }
            }
            if (undoTriggerCard == null) return false;

            ulong? prevNetId = LocalContext.NetId;
            try
            {
                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                var undoAct = new MegaCrit.Sts2.Core.GameActions.UndoEndPlayerTurnAction(p1, ResolvePlayerTurnNumber(p1, cs));
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(undoAct);
            }
            finally
            {
                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
            }
            _p1HeadlessUndoCountThisRound++;
            CoopIntentBlackboard5_320.ClearActorIntent(p1.NetId, "headless-p1-undo-endturn");
            _autoTestNextActionAt = now + ActionDelay(0.25);
            LogInfo(string.Format("[AiTeammate][Coop] Headless P1 auto UndoEndTurn triggered (card={0}, energy={1}) -> resuming P1 play!",
                undoTriggerCard.Id != null ? undoTriggerCard.Id.Entry : "unknown",
                p1.PlayerCombatState.Energy));
            return true;
        }

        private static bool TryDispatchSpireNetCombatAction(double now, CombatManager cm, CombatState cs, Player actor, bool isP1, SpireHost.Driver.LegalAction act, int combatGen)
        {
            RunManager rm = RunManager.Instance;
            if (rm == null || cs == null || actor == null) return false;
            if (act.Verb == SpireHost.Driver.Verb.UsePotion && act.Source.Kind == SpireHost.Driver.RefKind.PotionSlot)
            {
                int slotIdx = act.Source.Index;
                if (actor.PotionSlots == null || slotIdx < 0 || slotIdx >= actor.PotionSlots.Count) return false;
                PotionModel pot = actor.PotionSlots[slotIdx];
                if (pot == null || IsPotionBlacklistedForTurn(actor.NetId, pot, cs.RoundNumber)) return false;
                MegaCrit.Sts2.Core.Entities.Creatures.Creature target = act.Target.IsNone ? null : act.Target.Creature;
                if (!ValidatePotionTargetForBot(actor, pot, target))
                {
                    MarkPotionFailedForTurn(actor.NetId, pot, cs.RoundNumber);
                    return false;
                }
                _lastDispatchedPotionBotId = actor.NetId;
                _lastDispatchedPotion = pot;
                _lastDispatchedPotionRound = cs.RoundNumber;
                bool allowPotSwap = isP1 || CanSwapLocalContextForBot(actor);
                ulong? prevNetId = allowPotSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedPotCtx = false;
                try
                {
                    if (allowPotSwap && !ObserverMode.IsObserverOnlyActive())
                    {
                        LocalContext.NetId = actor.NetId;
                        swappedPotCtx = true;
                    }
                    var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(pot, target, true);
                    rm.ActionQueueSynchronizer.RequestEnqueue(potAct);
                }
                catch (Exception exPot)
                {
                    MarkPotionFailedForTurn(actor.NetId, pot, cs.RoundNumber);
                    LogInfo(string.Format("[AiTeammate][SpireNet] P{0} potion-ex={1}: {2}", actor.NetId, exPot.GetType().Name, exPot.Message));
                    return false;
                }
                finally
                {
                    if (swappedPotCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevNetId;
                    }
                }
                _autoTestNextActionAt = now + ActionDelay(0.25);
                if (!isP1)
                {
                    _p2LastPotionRound = cs.RoundNumber;
                    _p2LastPotionTicks = (long)Time.GetTicksMsec();
                    _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.25 : 0.45);
                }
                CoopIntentBlackboard5_320.NotifyActionDispatched(cs, actor.NetId, null, target);
                InvalidateBotCombatPlans("spirenet-potion");
                try { HeadlessClimbRuntime.NotifyProgress("sn-potion:" + (pot.Id != null ? pot.Id.Entry : "unknown")); } catch { }
                return true;
            }
            else if (act.Verb == SpireHost.Driver.Verb.PlayCard && act.Source.Kind == SpireHost.Driver.RefKind.Card)
            {
                CardModel card = act.Source.Card;
                if (card == null) return false;
                if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(actor.NetId, card, cs.RoundNumber, combatGen)) return false;
                MegaCrit.Sts2.Core.Entities.Creatures.Creature target = act.Target.IsNone ? null : act.Target.Creature;
                CombatBotStateFingerprint beforeFp = BuildCombatBotStateFingerprint(cs, actor);
                bool allowCardSwap = isP1 || CanSwapLocalContextForBot(actor);
                ulong? prevNetId = allowCardSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedCardCtx = false;
                try
                {
                    if (allowCardSwap && !ObserverMode.IsObserverOnlyActive())
                    {
                        LocalContext.NetId = actor.NetId;
                        swappedCardCtx = true;
                    }
                    var playAct = new MegaCrit.Sts2.Core.GameActions.PlayCardAction(card, target);
                    rm.ActionQueueSynchronizer.RequestEnqueue(playAct);
                }
                catch (Exception exPlay)
                {
                    CombatCardBlacklistAndWatchdog.RecordDispatchException(actor.NetId, card, cs.RoundNumber, combatGen);
                    LogInfo(string.Format("[AiTeammate][SpireNet] P{0} card-ex={1}: {2}", actor.NetId, exPlay.GetType().Name, exPlay.Message));
                    return false;
                }
                finally
                {
                    if (swappedCardCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevNetId;
                    }
                }
                CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(actor.NetId, card, cs.RoundNumber, combatGen, beforeFp);
                _autoTestNextActionAt = now + ActionDelay(0.25);
                if (!isP1)
                {
                    _p2NativeNextActionAt = now + ActionDelay(HeadlessClimbRuntime.IsHeadlessActive ? 0.25 : 0.45);
                }
                CoopIntentBlackboard5_320.NotifyActionDispatched(cs, actor.NetId, card, target);
                InvalidateBotCombatPlans("spirenet-card");
                try { HeadlessClimbRuntime.NotifyProgress("sn-card:" + (card.Id != null ? card.Id.Entry : "unknown")); } catch { }
                return true;
            }
            else if (act.Verb == SpireHost.Driver.Verb.EndTurn)
            {
                if (isP1)
                {
                    ulong? prevEndId = LocalContext.NetId;
                    try
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = actor.NetId; }
                        if (EndTurnHandlerFallbackPatch.IsP1TurnActive())
                        {
                            CoopIntentBlackboard5_320.NotifyActorEndTurn(cs, actor.NetId);
                            InvalidateBotCombatPlans("spirenet-p1-endturn");
                            EndTurnHandlerFallbackPatch.Submit("spirenet-p1-endturn");
                            _autoTestNextActionAt = now + ActionDelay(0.25);
                            return true;
                        }
                    }
                    finally
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevEndId; }
                    }
                }
                else
                {
                    if (TryExecuteBotEndTurnStep(now, cm, cs, actor, "SpireNet"))
                    {
                        _autoTestNextActionAt = now + ActionDelay(0.25);
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsBotWithinHumanVulnYieldCap(ulong botNetId, int roundNumber, long nowTicks, long capMs)
        {
            int yieldedRound = -1;
            _p2YieldedRoundByBot.TryGetValue(botNetId, out yieldedRound);
            long yieldStartTicks = 0L;
            _p2YieldStartTicksByBot.TryGetValue(botNetId, out yieldStartTicks);
            if (yieldedRound != roundNumber)
            {
                _p2YieldedRoundByBot[botNetId] = roundNumber;
                _p2YieldStartTicksByBot[botNetId] = nowTicks;
                yieldStartTicks = nowTicks;
            }
            return (nowTicks - yieldStartTicks) < capMs;
        }

        private static bool BotHasPlayablePureAttackCard(Player bot, CombatState cs, int combatGen)
        {
            if (bot == null || bot.PlayerCombatState == null || bot.PlayerCombatState.Hand == null || bot.PlayerCombatState.Hand.Cards == null)
            {
                return false;
            }
            var cards = bot.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                if (c == null) continue;
                if (c.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack || IsDebuffOrSetupCard(c)) continue;
                if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(bot.NetId, c, cs.RoundNumber, combatGen)) continue;
                if (TurnCoordinator.CheckIsPlayable(c) && TurnCoordinator.IsAffordable(c, bot))
                {
                    return true;
                }
            }
            return false;
        }

        private static int _lastVulnYieldHoldRound = -1;
        private static long _lastVulnYieldHoldFp = 0L;
        private static long _lastVulnYieldHoldStartedTicks = 0L;

        private static long ComputeHumanVulnYieldFingerprint(CombatState cs, List<Player> livingHumansGate)
        {
            long fp = 17L;
            fp = fp * 31L + (cs != null ? cs.RoundNumber : -1);
            int enemyVulnTotal = 0;
            if (cs != null && cs.HittableEnemies != null)
            {
                for (int i = 0; i < cs.HittableEnemies.Count; i++)
                {
                    var e = cs.HittableEnemies[i];
                    if (e == null || !e.IsAlive) continue;
                    enemyVulnTotal += e.GetPowerAmount<MegaCrit.Sts2.Core.Models.Powers.VulnerablePower>();
                }
            }
            fp = fp * 31L + enemyVulnTotal;
            if (cs != null && cs.Players != null)
            {
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    Player p = cs.Players[i];
                    if (p == null || p.Creature == null || !p.Creature.IsAlive) continue;
                    int hc = (p.PlayerCombatState != null && p.PlayerCombatState.Hand != null && p.PlayerCombatState.Hand.Cards != null)
                        ? p.PlayerCombatState.Hand.Cards.Count : 0;
                    int en = p.PlayerCombatState != null ? p.PlayerCombatState.Energy : 0;
                    fp = fp * 31L + ((long)p.NetId << 16) + (hc << 6) + en;
                }
            }
            return fp;
        }

        private static bool TryExecuteSpireNetLiveBotsJointStep(
            double now,
            CombatManager cm,
            CombatState cs,
            List<Player> livingHumansGate,
            out bool heldForHumanVuln)
        {
            heldForHumanVuln = false;
            RunManager rm = RunManager.Instance;
            if (rm == null || rm.State == null || rm.State.Players == null || cs == null || cm == null)
            {
                return false;
            }

            long nowTicks = (long)Time.GetTicksMsec();
            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            bool sequentialBotTurn = FlowCoordinator.IsSequentialBotTurnEffective();

            // Task 2: Check if any living, still-acting human has a playable Vulnerable card
            // while at least one alive enemy is not Vulnerable yet (concurrent play mode only).
            bool anyActingHumanHasVuln = false;
            if (!IsAutoClimbP1Active && !sequentialBotTurn)
            {
                if (livingHumansGate != null && livingHumansGate.Count > 0)
                {
                    for (int hi = 0; hi < livingHumansGate.Count; hi++)
                    {
                        Player h = livingHumansGate[hi];
                        if (h == null || h.Creature == null || !h.Creature.IsAlive) continue;
                        if (cm.IsPlayerReadyToEndTurn(h)) continue;
                        if (HasPlayableVulnerableCard(cs, h))
                        {
                            anyActingHumanHasVuln = true;
                            break;
                        }
                    }
                }
                else
                {
                    Player p1 = cs.Players != null && cs.Players.Count > 0 ? cs.Players[0] : null;
                    if (p1 != null && !LocalSquadManager5_209.IsAiBot(p1) && p1.Creature != null && p1.Creature.IsAlive && !cm.IsPlayerReadyToEndTurn(p1))
                    {
                        anyActingHumanHasVuln = HasPlayableVulnerableCard(cs, p1);
                    }
                }
            }

            Func<Player, bool> isEligibleBot = delegate(Player p)
            {
                if (p == null || !LocalSquadManager5_209.IsAiBot(p)) return false;
                if (p.Creature == null || !p.Creature.IsAlive) return false;
                if (cm.IsPlayerReadyToEndTurn(p)) return false;
                if (ManualBotPotionCommand5_330.IsBotBusyWithManualPotion(p.NetId)) return false;
                if (IsBotInEndTurnBackoff(p.NetId, now)) return false;
                return true;
            };

            bool anyEligibleBot = false;
            for (int i = 0; i < rm.State.Players.Count; i++)
            {
                Player p = rm.State.Players[i];
                if (isEligibleBot(p))
                {
                    anyEligibleBot = true;
                    UpdateP2BlockedCardTracking(cs, p);
                }
            }
            if (!anyEligibleBot) return false;
            RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);

            const long HumanVulnYieldCapMs = 5000L;
            long vulnYieldFp = anyActingHumanHasVuln ? ComputeHumanVulnYieldFingerprint(cs, livingHumansGate) : 0L;
            if (anyActingHumanHasVuln
                && _lastVulnYieldHoldRound == cs.RoundNumber
                && _lastVulnYieldHoldFp == vulnYieldFp
                && (nowTicks - _lastVulnYieldHoldStartedTicks) < HumanVulnYieldCapMs)
            {
                heldForHumanVuln = true;
                return false;
            }
            bool localHeldForVuln = false;
            Func<Player, SpireHost.Driver.LegalAction, bool> isActionAllowed = delegate(Player actor, SpireHost.Driver.LegalAction act)
            {
                if (actor == null) return false;
                if (act.Verb == SpireHost.Driver.Verb.PlayCard && act.Source.Kind == SpireHost.Driver.RefKind.Card)
                {
                    CardModel card = act.Source.Card;
                    if (card == null) return false;
                    if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(actor.NetId, card, cs.RoundNumber, combatGen)) return false;
                    if (anyActingHumanHasVuln
                        && card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack
                        && !IsDebuffOrSetupCard(card))
                    {
                        if (IsBotWithinHumanVulnYieldCap(actor.NetId, cs.RoundNumber, nowTicks, HumanVulnYieldCapMs))
                        {
                            localHeldForVuln = true;
                            return false;
                        }
                    }
                    return true;
                }
                if (act.Verb == SpireHost.Driver.Verb.UsePotion && act.Source.Kind == SpireHost.Driver.RefKind.PotionSlot)
                {
                    int slotIdx = act.Source.Index;
                    if (actor.PotionSlots == null || slotIdx < 0 || slotIdx >= actor.PotionSlots.Count) return false;
                    PotionModel pot = actor.PotionSlots[slotIdx];
                    if (pot == null || IsPotionBlacklistedForTurn(actor.NetId, pot, cs.RoundNumber)) return false;
                    return true;
                }
                if (act.Verb == SpireHost.Driver.Verb.EndTurn)
                {
                    if (anyActingHumanHasVuln
                        && BotHasPlayablePureAttackCard(actor, cs, combatGen)
                        && IsBotWithinHumanVulnYieldCap(actor.NetId, cs.RoundNumber, nowTicks, HumanVulnYieldCapMs))
                    {
                        localHeldForVuln = true;
                        return false;
                    }
                    return true;
                }
                return true;
            };

            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!SpireNetBrainAdapter.TryDecideCombatJointForBotsOnly(rm, isEligibleBot, isActionAllowed, out chosen, out ranked)
                || ranked == null || ranked.Count == 0)
            {
                heldForHumanVuln = localHeldForVuln;
                if (localHeldForVuln)
                {
                    _lastVulnYieldHoldRound = cs.RoundNumber;
                    _lastVulnYieldHoldFp = vulnYieldFp;
                    _lastVulnYieldHoldStartedTicks = nowTicks;
                    int loggedRound = -1;
                    _p2YieldLoggedRoundByBot.TryGetValue(0UL, out loggedRound);
                    if (loggedRound != cs.RoundNumber)
                    {
                        _p2YieldLoggedRoundByBot[0UL] = cs.RoundNumber;
                        LogInfo(string.Format("[AiTeammate][Coop] spirenet-yield-for-human-vuln round={0} capMs={1}", cs.RoundNumber, HumanVulnYieldCapMs));
                    }
                }
                else
                {
                    _lastVulnYieldHoldRound = -1;
                }
                return false;
            }

            _lastVulnYieldHoldRound = -1;

            for (int i = 0; i < ranked.Count; i++)
            {
                var act = ranked[i];
                if (act.Seat < 0 || act.Seat >= rm.State.Players.Count) continue;
                Player actor = rm.State.Players[act.Seat];
                if (!isEligibleBot(actor)) continue;
                if (TryDispatchSpireNetCombatAction(now, cm, cs, actor, false, act, combatGen))
                {
                    SpireNetBrainAdapter.RecordJointSeatStep(cs.RoundNumber, combatGen, act.Seat);
                    _playPhaseIdleSinceSec = now;
                    return true;
                }
            }
            heldForHumanVuln = localHeldForVuln;
            return false;
        }

        private static bool TryExecuteSpireNetJointCombatStep(double now, CombatManager cm, CombatState cs)
        {
            RunManager rm = RunManager.Instance;
            if (rm == null || rm.State == null || rm.State.Players == null || cs == null) return false;

            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!SpireNetBrainAdapter.TryDecideCombatJoint(rm, out chosen, out ranked) || ranked == null || ranked.Count == 0)
            {
                return false;
            }

            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            for (int i = 0; i < ranked.Count; i++)
            {
                var act = ranked[i];
                if (act.Seat < 0 || act.Seat >= rm.State.Players.Count) continue;
                Player actor = rm.State.Players[act.Seat];
                if (actor == null || actor.Creature == null || !actor.Creature.IsAlive) continue;
                bool readyToEnd = true;
                try { readyToEnd = cm.IsPlayerReadyToEndTurn(actor); } catch { readyToEnd = true; }
                if (readyToEnd) continue;

                UpdateP2BlockedCardTracking(cs, actor);
                RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);

                bool isP1 = (act.Seat == 0);
                if (TryDispatchSpireNetCombatAction(now, cm, cs, actor, isP1, act, combatGen))
                {
                    _headlessLastSlotRound = cs.RoundNumber;
                    _headlessLastSlotGen = combatGen;
                    _headlessLastSlotNetId = actor.NetId;
                    SpireNetBrainAdapter.RecordJointSeatStep(cs.RoundNumber, combatGen, act.Seat);
                    return true;
                }
            }
            SpireNetBrainAdapter.RecordFallback("CombatJoint", "all-ranked-dispatch-failed");
            return false;
        }

        private static bool TryExecuteSpireNetCombatStep(double now, CombatManager cm, CombatState cs, Player actor, bool isP1)
        {
            RunManager rm = RunManager.Instance;
            if (rm == null || rm.State == null || cs == null || actor == null) return false;
            int seat = SpireNetBrainAdapter.SeatOf(rm.State, actor);
            if (seat < 0) return false;

            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!SpireNetBrainAdapter.TryDecideCombat(rm, seat, out chosen, out ranked) || ranked == null || ranked.Count == 0)
            {
                return false;
            }

            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            for (int i = 0; i < ranked.Count; i++)
            {
                if (TryDispatchSpireNetCombatAction(now, cm, cs, actor, isP1, ranked[i], combatGen))
                {
                    return true;
                }
            }
            SpireNetBrainAdapter.RecordFallback("Combat", "all-ranked-dispatch-failed");
            return false;
        }

        private static bool ExecuteHeadlessP1CombatStep(double now, CombatManager cm, CombatState cs, Player p1)
        {
            if (cs == null || p1 == null || p1.PlayerCombatState == null || p1.PlayerCombatState.Hand == null || p1.PlayerCombatState.Hand.Cards == null)
            {
                return false;
            }
            int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            UpdateP2BlockedCardTracking(cs, p1);
            RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);

            if (SpireNetBrainAdapter.IsEnabled)
            {
                if (TryExecuteSpireNetCombatStep(now, cm, cs, p1, true))
                {
                    return true;
                }
            }

            IReadOnlyList<CardModel> hand = p1.PlayerCombatState.Hand.Cards;
            CardModel bestCard = null;
            MegaCrit.Sts2.Core.Entities.Creatures.Creature bestTarget = null;
            double bestScore = double.MinValue;
            int playableCount = 0;

            var p1Plan = new NativeTacticalRlEngine().DecideLiveDetailed(cs, p1);
            if (p1Plan != null)
            {
                for (int pi = 0; pi < p1Plan.Count; pi++)
                {
                    var step = p1Plan[pi];
                    if (step == null || step.Action == null || step.Action.Kind == "end_turn") break;
                    if (step.Action.Kind == "use_potion" && step.PotionModel != null)
                    {
                        if (IsPotionBlacklistedForTurn(p1.NetId, step.PotionModel, cs.RoundNumber)) continue;
                        if (!ValidatePotionTargetForBot(p1, step.PotionModel, step.TargetCreature))
                        {
                            MarkPotionFailedForTurn(p1.NetId, step.PotionModel, cs.RoundNumber);
                            continue;
                        }
                        _lastDispatchedPotionBotId = p1.NetId;
                        _lastDispatchedPotion = step.PotionModel;
                        _lastDispatchedPotionRound = cs.RoundNumber;
                        ulong? prevNetIdPot = LocalContext.NetId;
                        try
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                            var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(step.PotionModel, step.TargetCreature, true);
                            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
                        }
                        finally
                        {
                            if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetIdPot; }
                        }
                        _autoTestNextActionAt = now + ActionDelay(0.25);
                        CoopIntentBlackboard5_320.NotifyActionDispatched(cs, p1.NetId, null, step.TargetCreature);
                        InvalidateBotCombatPlans("p1-potion");
                        LogInfo(string.Format("[AiTeammate][Potion] P1 beam-planned potion={0} slot={1} target={2}",
                            step.PotionModel.Id != null ? step.PotionModel.Id.Entry : "unknown",
                            step.PotionSlot,
                            step.TargetCreature != null ? step.TargetCreature.Name : "none"));
                        return true;
                    }
                    else if (step.Action.Kind == "play_card" && step.CardModel != null)
                    {
                        if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(p1.NetId, step.CardModel, cs.RoundNumber, combatGen))
                        {
                            continue;
                        }
                        if (TurnCoordinator.CheckIsPlayable(step.CardModel) && TurnCoordinator.IsAffordable(step.CardModel, p1))
                        {
                            bestCard = step.CardModel;
                            bestTarget = step.TargetCreature;
                            bestScore = Math.Max(1.0, LearnedValueStore.ScoreCombatCardPlay(cs, p1, bestCard, bestTarget));
                            break;
                        }
                    }
                }
            }

            if (bestCard == null)
            {
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null) continue;
                    if (CombatCardBlacklistAndWatchdog.IsCardBlacklisted(p1.NetId, c, cs.RoundNumber, combatGen)) continue;
                    if (!TurnCoordinator.CheckIsPlayable(c) || !TurnCoordinator.IsAffordable(c, p1)) continue;
                    playableCount++;

                    if (c.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AnyEnemy)
                    {
                        if (cs.Enemies != null)
                        {
                            for (int ei = 0; ei < cs.Enemies.Count; ei++)
                            {
                                var enemy = cs.Enemies[ei];
                                if (enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) continue;
                                double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, c, enemy);
                                if (bestCard == null || sc > bestScore)
                                {
                                    bestCard = c;
                                    bestTarget = enemy;
                                    bestScore = sc;
                                }
                            }
                        }
                    }
                    else
                    {
                        double mpBonus;
                        var tgt = LearnedValueStore.SelectBestFriendlyTarget(cs, p1, c, out mpBonus);
                        bool validTgt = true;
                        try { validTgt = c.IsValidTarget(tgt); } catch { }
                        if (!validTgt) continue;
                        double sc = LearnedValueStore.ScoreCombatCardPlay(cs, p1, c, tgt);
                        if (bestCard == null || sc > bestScore)
                        {
                            bestCard = c;
                            bestTarget = tgt;
                            bestScore = sc;
                        }
                    }
                }
            }

            if (p1Plan == null && p1.PotionSlots != null)
            {
                PotionModel bestPot = null;
                int bestPotSlot = -1;
                MegaCrit.Sts2.Core.Entities.Creatures.Creature bestPotTarget = null;
                double bestPotScore = 74.99;
                if (!ObserverMode.IsObserverOnlyActive() && cs.Players != null && cs.Players.Count >= 2)
                {
                    bool p1PotBoss, p1PotElite;
                    NativeTacticalRlEngine.GetPotionRoomFlags(out p1PotBoss, out p1PotElite);
                    if (p1PotBoss)
                    {
                        int p1ActIdx = 0;
                        try
                        {
                            RunState rsP1 = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                            if (rsP1 != null && rsP1.CurrentActIndex >= 0) p1ActIdx = rsP1.CurrentActIndex;
                        }
                        catch (Exception exP1Act)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][Potion] P1 headless act read failed: " + exP1Act.Message);
                        }
                        if (p1ActIdx >= 2) bestPotScore = 35.0;
                        else if (p1ActIdx == 1) bestPotScore = 45.0;
                    }
                }
                for (int si = 0; si < p1.PotionSlots.Count; si++)
                {
                    PotionModel pot = p1.PotionSlots[si];
                    if (pot == null || IsPotionBlacklistedForTurn(p1.NetId, pot, cs.RoundNumber)) continue;
                    MegaCrit.Sts2.Core.Entities.Creatures.Creature potTgt;
                    if (!LearnedValueStore.ResolvePotionTarget(cs, p1, pot, out potTgt)) continue;
                    if (!ValidatePotionTargetForBot(p1, pot, potTgt)) continue;
                    double pScore = LearnedValueStore.ScoreCombatPotionUse(cs, p1, pot, si, potTgt);
                    PotionEntry pFull = PotionFullRegistry.GetById(pot.Id != null ? pot.Id.ToString() : "");
                    if (pFull == null || pFull.IsNonPlayable) continue;
                    pScore += (PotionTactics.RetentionTier(pFull.Token) - 50) * 0.05;
                    if (pScore > bestPotScore)
                    {
                        bestPotScore = pScore;
                        bestPot = pot;
                        bestPotSlot = si;
                        bestPotTarget = potTgt;
                    }
                }
                if (bestPot != null && (bestCard == null || bestPotScore > bestScore + 10.0))
                {
                    _lastDispatchedPotionBotId = p1.NetId;
                    _lastDispatchedPotion = bestPot;
                    _lastDispatchedPotionRound = cs.RoundNumber;
                    ulong? prevNetId = LocalContext.NetId;
                    try
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                        var potAct = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(bestPot, bestPotTarget, true);
                        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(potAct);
                    }
                    finally
                    {
                        if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                    }
                    _autoTestNextActionAt = now + ActionDelay(0.25);
                    if (!ObserverMode.IsObserverOnlyActive() && cs.Players != null && cs.Players.Count >= 2)
                    {
                        CoopIntentBlackboard5_320.NotifyActionDispatched(cs, p1.NetId, null, bestPotTarget);
                        InvalidateBotCombatPlans("headless-p1-potion");
                    }
                    LogInfo(string.Format("[AiTeammate][Potion] P1 used potion={0} slot={1} target={2} score={3:F1}",
                        bestPot.Id != null ? bestPot.Id.Entry : "unknown",
                        bestPotSlot,
                        bestPotTarget != null ? bestPotTarget.Name : "none",
                        bestPotScore));
                    return true;
                }
            }

            if (bestCard != null && bestScore > 0.0)
            {
                int cost = 0;
                try
                {
                    if (bestCard.EnergyCost != null)
                        cost = Math.Max(0, bestCard.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All));
                }
                catch { }
                CombatBotStateFingerprint beforeFp = BuildCombatBotStateFingerprint(cs, p1);
                ulong? prevNetId = LocalContext.NetId;
                try
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                    var action = new MegaCrit.Sts2.Core.GameActions.PlayCardAction(bestCard, bestTarget);
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
                    NativeTacticalRlEngine.MarkStepExecuted("P1");
                }
                catch (Exception exPlay)
                {
                    int exFailCnt = CombatCardBlacklistAndWatchdog.RecordDispatchException(p1.NetId, bestCard, cs.RoundNumber, combatGen);
                    _autoTestNextActionAt = now + ActionDelay(0.25);
                    LogInfo(string.Format("[AiTeammate][AutoClimb] P1 play-card-exception card={0} failCount={1} ex={2}: {3}",
                        bestCard.Id != null ? bestCard.Id.Entry : "unknown", exFailCnt, exPlay.GetType().Name, exPlay.Message));
                    return false;
                }
                finally
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                }
                CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(p1.NetId, bestCard, cs.RoundNumber, combatGen, beforeFp);
                _autoTestNextActionAt = now + ActionDelay(0.25);
                var p1CardPhase = CoopPhaseScheduler5_232.ClassifyCardPhase(bestCard, p1, CoopPhaseScheduler5_232.AllAliveEnemiesVulnerable(cs));
                CoopPhaseScheduler5_232.NotifyCardPlayed(cs.RoundNumber, p1.NetId, p1CardPhase);
                CoopIntentBlackboard5_320.NotifyActionDispatched(cs, p1.NetId, bestCard, bestTarget);
                if (HeadlessClimbRuntime.IsHeadlessActive
                    && !ObserverMode.IsObserverOnlyActive()
                    && cs.Players != null
                    && cs.Players.Count >= 2)
                {
                    InvalidateBotCombatPlans("headless-p1-card-" + p1CardPhase);
                }
                else if (p1CardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup
                    || p1CardPhase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup
                    || IsDebuffOrSetupCard(bestCard))
                {
                    InvalidateBotCombatPlans("p1-card-" + p1CardPhase);
                }
                LogInfo(string.Format("[AiTeammate][AutoClimb] P1 auto-played card={0} cost={1} remEnergy={2} target={3} score={4:F1}",
                    bestCard.Id != null ? bestCard.Id.Entry : "unknown",
                    cost,
                    p1.PlayerCombatState.Energy,
                    bestTarget != null ? bestTarget.Name : "none",
                    bestScore));
                try { HeadlessClimbRuntime.NotifyProgress("card:" + (bestCard.Id != null ? bestCard.Id.Entry : "unknown")); } catch { }
                return true;
            }

            if (playableCount == 0 || bestScore <= 0.0)
            {
                ulong? prevEndId = LocalContext.NetId;
                try
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1.NetId; }
                    if (EndTurnHandlerFallbackPatch.IsP1TurnActive())
                    {
                        LogInfo("[AiTeammate][AutoClimb] Headless P1 no playable cards -> ending turn");
                        CoopIntentBlackboard5_320.NotifyActorEndTurn(cs, p1.NetId);
                        InvalidateBotCombatPlans("p1-endturn");
                        EndTurnHandlerFallbackPatch.Submit("headless-p1-deterministic-endturn");
                        _autoTestNextActionAt = now + ActionDelay(0.25);
                        return true;
                    }
                }
                finally
                {
                    if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevEndId; }
                }
            }
            return false;
        }

        public static bool CanAdvanceHeadlessCombatSlot(bool isPlayPhase, bool queueIsEmpty, bool executorIsRunning, int overlayScreenCount)
        {
            return isPlayPhase && queueIsEmpty && !executorIsRunning && overlayScreenCount <= 0;
        }

        private static bool ExecuteHeadlessBotCombatStep(double now, CombatManager cm, CombatState cs, Player bot)
        {
            if (cs == null || bot == null || bot.Creature == null || !bot.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(bot)) return false;
            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                if (TryConsumeHeadlessEndTurnBackoffFrame(bot.NetId)) return false;
            }
            else if (now < GetP2EndTurnBackoffUntil(bot.NetId))
            {
                return false;
            }

            UpdateP2BlockedCardTracking(cs, bot);
            RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);

            if (SpireNetBrainAdapter.IsEnabled)
            {
                if (TryExecuteSpireNetCombatStep(now, cm, cs, bot, false))
                {
                    return true;
                }
            }

            long nowTicks = (long)Time.GetTicksMsec();
            var engine = P2DecisionEngineRegistry.GetNativeFallback();
            List<NativePlannedAction> plan = engine != null ? engine.DecideLiveDetailed(cs, bot) : null;
            int chosenPlanIdx;
            NativePlannedAction nextPlay = PickFirstLegalPlanStep(plan, 0, cs, bot, nowTicks, out chosenPlanIdx);

            if (nextPlay != null)
            {
                if (TryDispatchBotActionStep(cs, bot, nextPlay, null, -1, now, nowTicks))
                {
                    _autoTestNextActionAt = now + ActionDelay(0.25);
                    return true;
                }
            }

            if (TryExecuteBotReplanStep(now, nowTicks, cs, bot, false, 0, true))
            {
                _autoTestNextActionAt = now + ActionDelay(0.25);
                return true;
            }

            if (TryExecuteBotEndTurnStep(now, cm, cs, bot, "HeadlessDeterministic"))
            {
                _autoTestNextActionAt = now + ActionDelay(0.25);
                return true;
            }
            return false;
        }

        /// <summary>
        /// v1.3.0: Headless-only strict sequential combat scheduler (P1 -> P2 -> P3 -> P4).
        /// Waits for ActionQueueSet.IsEmpty before selecting the next living unready slot,
        /// eliminating all wall-clock timers and multi-bot race conditions while leaving rendered play untouched.
        /// </summary>
        private static bool TickHeadlessDeterministicCombat(double now, CombatManager cm)
        {
            if (cm == null || !cm.IsInProgress || cm.IsOverOrEnding)
            {
                ResetCombatTickStateForCombatEnd();
                return false;
            }
            CombatState cs = cm.DebugOnlyGetState();
            if (cs == null || cs.CurrentSide != MegaCrit.Sts2.Core.Combat.CombatSide.Player) return false;
            if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || cm.IsEnemyTurnStarted) return false;
            if (RunManager.Instance == null || RunManager.Instance.ActionQueueSynchronizer == null || RunManager.Instance.ActionQueueSet == null) return false;
            if (RunManager.Instance.ActionQueueSynchronizer.CombatState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase) return false;

            Player p1 = (cs.Players != null && cs.Players.Count >= 1) ? cs.Players[0] : null;
            if (TryHandleP1HandCardSelection(now, p1))
            {
                return true;
            }

            if (!RunManager.Instance.ActionQueueSet.IsEmpty) return false;
            var actionExecutor = RunManager.Instance.ActionExecutor;
            if (actionExecutor != null && actionExecutor.IsRunning) return false;

            var stack = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0) return false;

            LocalSquadManager5_209.ResetCombatTurnPipelineForNewRound(cs.RoundNumber);
            int curCombatGen = ReloadGenerationWatchdog5_262.CombatGen;
            if (_p1HeadlessUndoRound != cs.RoundNumber || _p1HeadlessUndoCombatGen != curCombatGen)
            {
                _p1HeadlessUndoRound = cs.RoundNumber;
                _p1HeadlessUndoCombatGen = curCombatGen;
                _p1HeadlessUndoCountThisRound = 0;
            }

            int enemyWeakStacksNow = ComputeTotalEnemyWeakStacks(cs);
            if (_lastObservedEnemyWeakStacks >= 0 && enemyWeakStacksNow != _lastObservedEnemyWeakStacks)
            {
                InvalidateBotCombatPlans("enemy-weak-changed");
            }
            _lastObservedEnemyWeakStacks = enemyWeakStacksNow;

            if (!SpireNetBrainAdapter.IsEnabled)
            {
                if (TryP1EmergencyPotionRescueForBots(now, cm, cs))
                {
                    _autoTestNextActionAt = now + ActionDelay(0.25);
                    return true;
                }
                if (TryAutoUndoEndTurnForBots(now, cm, cs))
                {
                    _autoTestNextActionAt = now + ActionDelay(0.25);
                    return true;
                }
                if (TryAutoUndoEndTurnForHeadlessP1(now, cm, cs, p1))
                {
                    return true;
                }
            }
            else if (!ObserverMode.IsObserverOnlyActive() && cs.Players != null && cs.Players.Count >= 2)
            {
                if (TryExecuteSpireNetJointCombatStep(now, cm, cs))
                {
                    return true;
                }
            }

            ulong nextSlotId = 0UL;
            bool useDeterministicCoopScheduler = !ObserverMode.IsObserverOnlyActive()
                && cs.Players != null
                && cs.Players.Count >= 2
                && !LocalSquadManager5_209.IsHeadlessLegacyOrderEnabled();
            if (useDeterministicCoopScheduler)
            {
                var schedDecision = CoopPhaseScheduler5_232.PickNextHeadlessTeamActor(cs, cm);
                LocalSquadManager5_209.LastPhaseDecision = schedDecision;
                nextSlotId = schedDecision.ShouldDeferEndTurn ? 0UL : schedDecision.ChosenNetId;
            }
            else
            {
                var slots = new List<LocalSquadManager5_209.BotTurnSnapshot>(cs.Players != null ? cs.Players.Count : 0);
                if (cs.Players != null)
                {
                    for (int i = 0; i < cs.Players.Count; i++)
                    {
                        Player pl = cs.Players[i];
                        if (pl == null) continue;
                        bool alive = pl.Creature != null && pl.Creature.IsAlive && pl.Creature.CurrentHp > 0;
                        bool ready = true;
                        try { ready = cm.IsPlayerReadyToEndTurn(pl); } catch { ready = true; }
                        slots.Add(new LocalSquadManager5_209.BotTurnSnapshot
                        {
                            NetId = pl.NetId,
                            IsAlive = alive,
                            IsReadyToEndTurn = ready
                        });
                    }
                }
                nextSlotId = LocalSquadManager5_209.PickNextHeadlessSlot(slots);
            }
            if (nextSlotId == 0UL) return false;

            if (_headlessLastSlotRound != cs.RoundNumber || _headlessLastSlotGen != curCombatGen || _headlessLastSlotNetId != nextSlotId)
            {
                ulong prevSlotId = _headlessLastSlotNetId;
                int prevSlotRound = _headlessLastSlotRound;
                int prevSlotGen = _headlessLastSlotGen;
                _headlessLastSlotRound = cs.RoundNumber;
                _headlessLastSlotGen = curCombatGen;
                _headlessLastSlotNetId = nextSlotId;

                // Flush previous slot's pending potion outcome (if any) before resetting shared transient tracking.
                if (prevSlotRound == cs.RoundNumber && prevSlotGen == curCombatGen && prevSlotId != 0UL)
                {
                    RefreshFailedPotionBlacklistForRound(cs, cs.RoundNumber);
                    string prevSlotTag = (prevSlotId == 1UL)
                        ? "P1"
                        : string.Format(System.Globalization.CultureInfo.InvariantCulture, "P{0}", prevSlotId);
                    NativeTacticalRlEngine.ClearPlanCachesForSlotSwitch(prevSlotTag);
                }
                else
                {
                    NativeTacticalRlEngine.ClearPlanCachesForSlotSwitch(null);
                }
                _lastDispatchedPotionBotId = 0UL;
                _lastDispatchedPotion = null;
                _lastDispatchedPotionRound = -1;
                ClearAllP2PerBotCooldowns();
                _p2LastPotionRound = -1;
                _p2LastPotionTicks = 0;
                InvalidateBotCombatPlans("headless-slot-switch");
                LogInfo(string.Format("[AiTeammate][Coord] headless-slot-pick round={0} owner=P{1}", cs.RoundNumber, nextSlotId));
            }

            Player actor = null;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                if (cs.Players[i] != null && cs.Players[i].NetId == nextSlotId)
                {
                    actor = cs.Players[i];
                    break;
                }
            }
            if (actor == null) return false;

            if (!LocalSquadManager5_209.IsAiBot(actor))
            {
                if (cm.PlayerActionsDisabled)
                {
                    return TryRecoverStuckCombatTurnState(now);
                }
                return ExecuteHeadlessP1CombatStep(now, cm, cs, actor);
            }

            bool p1DeadOrReady = (p1 == null || p1.Creature == null || !p1.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(p1));
            if (cm.PlayerActionsDisabled && !p1DeadOrReady) return false;
            return ExecuteHeadlessBotCombatStep(now, cm, cs, actor);
        }

        private static double _appliedTimeScale = -1.0;

        public static double ResolveTargetTimeScale()
        {
            // #5.187: headless batches get their own (higher) band, 8.0 by default, clamped [1, 20].
            // Rendered play keeps the historical [1, 5] band and the 3.0 FAST_CLIMB default so
            // normal gameplay and remote co-op are bit-for-bit unchanged.
            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                return HeadlessClimbRuntime.ResolveHeadlessTimeScale();
            }
            string raw = System.Environment.GetEnvironmentVariable("AITEAMMATE_TIMESCALE");
            double ts;
            if (!string.IsNullOrEmpty(raw) && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ts))
            {
                if (ts < 1.0) ts = 1.0;
                if (ts > 5.0) ts = 5.0;
                return ts;
            }
            if (System.Environment.GetEnvironmentVariable("AITEAMMATE_FAST_CLIMB") == "1")
            {
                return 3.0;
            }
            return 1.0;
        }

        private static void ApplyClimbTimeScaleIfNeeded()
        {
            try
            {
                double target = ResolveTargetTimeScale();
                if (Math.Abs(Engine.TimeScale - target) > 0.01)
                {
                    Engine.TimeScale = target;
                    if (Math.Abs(_appliedTimeScale - target) > 0.01)
                    {
                        _appliedTimeScale = target;
                        LogInfo(string.Format("[AiTeammate][AutoClimb] Applied Engine.TimeScale={0:F1}", target));
                    }
                }
            }
            catch { }
        }

        private static bool HandleGameOverScreen(double now)
        {
            // #5.187: a headless batch that already spent its run budget must not go back to the
            // main menu — the quit path is already in flight.
            if (HeadlessClimbRuntime.PendingQuit) return true;
            var go = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen.NGameOverScreen>();
            if (go == null || !GodotObject.IsInstanceValid(go) || !go.Visible)
            {
                return false;
            }
            if (_autoClimbWasInCombat)
            {
                _autoClimbWasInCombat = false;
                CombatState csEnd = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                bool p1Dead = false;
                bool p2Dead = false;
                bool allDead = TurnCoordinator.AreAllPlayersDead(out p1Dead, out p2Dead);
                int endTeamHp = 0;
                List<string> p1Ids = new List<string>();
                List<string> p2Ids = new List<string>();
                RunState rsEnd = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rsEnd != null && rsEnd.Players != null)
                {
                    for (int pi = 0; pi < rsEnd.Players.Count; pi++)
                    {
                        var pl = rsEnd.Players[pi];
                        if (pl == null) continue;
                        if (pl.Creature != null) endTeamHp += Math.Max(0, pl.Creature.CurrentHp);
                        List<string> dst = (pi == 0) ? p1Ids : p2Ids;
                        if (pl.Deck != null && pl.Deck.Cards != null)
                        {
                            for (int ci = 0; ci < pl.Deck.Cards.Count; ci++)
                            {
                                var cardm = pl.Deck.Cards[ci];
                                if (cardm != null && cardm.Id != null) dst.Add(cardm.Id.ToString());
                            }
                        }
                    }
                }
                int hpLoss = Math.Max(0, _autoClimbStartTeamHp - endTeamHp);
                bool stallAborted = HeadlessClimbRuntime.IsStallAbortActive;
                string battleRes = allDead ? "lose" : (stallAborted ? "abandoned" : "win");
                BattleTraceRecorder.EndBattle(battleRes, csEnd);
                if (!stallAborted)
                {
                    LearnedValueStore.OnBattleFinished(!allDead, hpLoss, p1Ids, p2Ids);
                }
                // #5.187: count the fatal battle before the run record is written.
                int goTurns = csEnd != null ? Math.Max(0, csEnd.RoundNumber) : 0;
                try { HeadlessClimbRuntime.OnCombatEnded(endTeamHp, goTurns, !allDead && !stallAborted); } catch { }
                LogInfo("[AiTeammate][AutoClimb] GameOver detected while in combat -> settled battle result=" + (allDead ? "lose" : "win") + " p1Dead=" + p1Dead + " p2Dead=" + p2Dead + " hpLoss=" + hpLoss);
            }
            ulong goId = go.GetInstanceId();
            if (_lastGameOverInstanceId != goId)
            {
                _lastGameOverInstanceId = goId;
                _gameOverDetectedAt = now;
                // #5.187: settle the headless batch record the moment the game-over screen appears.
                try
                {
                    bool won = ReadRunHistoryWin(go);
                    int actOut, floorOut;
                    HeadlessRunPosition(out actOut, out floorOut);
                    HeadlessClimbRuntime.OnRunFinished(won ? HeadlessClimbRuntime.ResultWin : HeadlessClimbRuntime.ResultLose,
                        won ? "victory" : "defeat", actOut, floorOut);
                }
                catch { }
                return true;
            }
            if (now - _gameOverDetectedAt < ActionDelay(1.5))
            {
                return true;
            }
            if (now < _autoTestNextActionAt)
            {
                return true;
            }
            _autoTestNextActionAt = now + ActionDelay(2.0);
            TurnCoordinator.ResetState("ReturnToMainMenu");
            LogInfo("[AiTeammate][AutoClimb] GameOverScreen visible -> returning to main menu.");
            MethodInfo mRet = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen.NGameOverScreen), "ReturnToMainMenu", Type.EmptyTypes);
            if (mRet != null)
            {
                mRet.Invoke(go, null);
                return true;
            }
            if (NGame.Instance != null && GodotObject.IsInstanceValid(NGame.Instance))
            {
                MethodInfo mGameRet = AccessTools.Method(typeof(NGame), "ReturnToMainMenuAfterRun", Type.EmptyTypes);
                if (mGameRet != null)
                {
                    mGameRet.Invoke(NGame.Instance, null);
                    return true;
                }
            }
            return true;
        }

        private static double _postAct3ActionAt = 0.0;
        private static double _autoClimbBlockSince = -1.0;
        private static double _autoClimbLastBlockLogAt = -999.0;
        private static double _lastZombieCombatBypassLogAt = -999.0;
        private static double _lastP2EventTickAt = -999.0;
        private static long _lastAncientDialogueActiveTicks = 0L;

        public static bool IsAncientDialogueActivelyPlaying(double maxAgeSec)
        {
            long last = _lastAncientDialogueActiveTicks;
            if (last <= 0L) return false;
            double age = (DateTime.UtcNow.Ticks - last) / (double)TimeSpan.TicksPerSecond;
            return age >= 0.0 && age <= maxAgeSec;
        }

        public static bool ShouldAutoAdvanceAncientDialoguePure(
            int currentActIndex,
            int totalFloor,
            bool isTheArchitect,
            bool isObserverOnly,
            int partySize,
            bool isAutoClimbOrHeadless,
            bool optionsEmptyOrNotOnLastLine,
            bool isFinished)
        {
            if (isObserverOnly || partySize < 2 || !isAutoClimbOrHeadless || isFinished) return false;
            if (!optionsEmptyOrNotOnLastLine) return false;
            if (isTheArchitect) return true;
            // Strictly protect Act 1 Floor 0 Neow (and Act 1 ancients in general).
            if (currentActIndex < 1) return false;
            return true;
        }

        /// <summary>
        /// #5.259 / v1.5.0-S3: Auto-advance Act 2+ Ancient dialogue (OROBAS / TEZCATARA / DARV / PAEL etc.)
        /// and post-Act-3 Architect / credits screens so headless/auto-climb runs never stall on
        /// ancient_dialogue_line.tscn. Strictly gated away from 1P, ObserverMode, and Act 1 Floor 0 Neow.
        /// </summary>
        private static bool HandlePostAct3VictoryAndCredits(double now)
        {
            if (HeadlessClimbRuntime.PendingQuit) return true;
            try
            {
                // 1. Dismiss credits screen if reached after victory
                var credits = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Screens.Credits.NCreditsScreen>();
                if (credits != null && GodotObject.IsInstanceValid(credits) && credits.Visible)
                {
                    if (now < _postAct3ActionAt) return true;
                    _postAct3ActionAt = now + ActionDelay(0.6);
                    try { HeadlessClimbRuntime.NotifyProgress("credits"); } catch (Exception exPrg) { BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] NotifyProgress(credits) failed: " + exPrg.Message); }
                    MethodInfo mClose = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Credits.NCreditsScreen), "CloseScreenDebug", Type.EmptyTypes)
                        ?? AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.Credits.NCreditsScreen), "FadeAndExitScreen", Type.EmptyTypes);
                    if (mClose != null)
                    {
                        LogInfo("[AiTeammate][AutoClimb] NCreditsScreen visible -> exiting credits");
                        mClose.Invoke(credits, null);
                        return true;
                    }
                }

                // 2. Advance NAncientEventLayout dialogue (Act 2+ Ancients & TheArchitect)
                if (ObserverMode.IsObserverOnlyActive()) return false;
                var ancientLayout = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Events.NAncientEventLayout>();
                if (ancientLayout != null && GodotObject.IsInstanceValid(ancientLayout) && ancientLayout.Visible)
                {
                    RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    int partySize = (rs != null && rs.Players != null) ? rs.Players.Count : 0;
                    if (partySize < 2) return false;

                    FieldInfo fHitbox = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Events.NAncientEventLayout), "_dialogueHitbox");
                    object hitbox = fHitbox != null ? fHitbox.GetValue(ancientLayout) : null;
                    var hitboxCtrl = hitbox as Godot.Control;
                    bool hitboxActive = hitboxCtrl != null && GodotObject.IsInstanceValid(hitboxCtrl) && hitboxCtrl.Visible;

                    FieldInfo fEv = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Events.NAncientEventLayout), "_ancientEvent");
                    object ancientEv = fEv != null ? fEv.GetValue(ancientLayout) : null;

                    bool isTheArchitect = false;
                    bool isFinished = false;
                    int optionsCount = 0;
                    if (ancientEv != null)
                    {
                        string evTypeName = ancientEv.GetType().Name;
                        if (evTypeName.IndexOf("TheArchitect", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            isTheArchitect = true;
                        }
                        try
                        {
                            PropertyInfo pId = ancientEv.GetType().GetProperty("Id");
                            object evId = pId != null ? pId.GetValue(ancientEv, null) : null;
                            string evIdStr = evId != null ? evId.ToString() : "";
                            if (evIdStr.IndexOf("THE_ARCHITECT", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                isTheArchitect = true;
                            }
                            PropertyInfo pFin = ancientEv.GetType().GetProperty("IsFinished");
                            if (pFin != null && pFin.PropertyType == typeof(bool))
                            {
                                isFinished = (bool)pFin.GetValue(ancientEv, null);
                            }
                            PropertyInfo pOpts = ancientEv.GetType().GetProperty("CurrentOptions");
                            if (pOpts != null)
                            {
                                var optsList = pOpts.GetValue(ancientEv, null) as System.Collections.ICollection;
                                if (optsList != null) optionsCount = optsList.Count;
                            }
                        }
                        catch (Exception exEv)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] ancientEv probe failed: " + exEv.Message);
                        }
                    }

                    // sts2.dll NAncientEventLayout exposes non-public bool IsDialogueOnLastLine
                    bool onLastLine = true;
                    try
                    {
                        PropertyInfo pLast = AccessTools.Property(typeof(MegaCrit.Sts2.Core.Nodes.Events.NAncientEventLayout), "IsDialogueOnLastLine");
                        if (pLast != null && pLast.PropertyType == typeof(bool))
                        {
                            onLastLine = (bool)pLast.GetValue(ancientLayout, null);
                        }
                    }
                    catch (Exception exLast)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] IsDialogueOnLastLine probe failed: " + exLast.Message);
                    }

                    bool optionsEmptyOrNotLast = (optionsCount == 0) || !onLastLine;
                    int curActIdx = (rs != null) ? rs.CurrentActIndex : 0;
                    int curFloor = (rs != null) ? rs.TotalFloor : 0;
                    if (!ShouldAutoAdvanceAncientDialoguePure(
                        curActIdx, curFloor, isTheArchitect, false, partySize, true, optionsEmptyOrNotLast, isFinished))
                    {
                        return false;
                    }

                    if (hitboxActive || !onLastLine)
                    {
                        _lastAncientDialogueActiveTicks = DateTime.UtcNow.Ticks;
                        if (now < _postAct3ActionAt) return true;
                        _postAct3ActionAt = now + ActionDelay(0.55);
                        try { HeadlessClimbRuntime.NotifyProgress("ancient_dialogue"); } catch (Exception exPrg2) { BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] NotifyProgress(ancient_dialogue) failed: " + exPrg2.Message); }
                        MethodInfo mClick = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Events.NAncientEventLayout), "OnDialogueHitboxClicked");
                        if (mClick != null)
                        {
                            var ps = mClick.GetParameters();
                            object[] args = (ps != null && ps.Length == 1) ? new object[] { null } : new object[0];
                            mClick.Invoke(ancientLayout, args);
                            LogInfo(string.Format("[AiTeammate][AutoClimb] NAncientEventLayout dialogue advanced act={0} floor={1} onLastLine={2} opts={3} arch={4}",
                                curActIdx, curFloor, onLastLine, optionsCount, isTheArchitect));
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] HandlePostAct3VictoryAndCredits error: " + ex.Message);
            }
            return false;
        }

        private static bool TickDualAiAutoClimb(double now)
        {
            ApplyClimbTimeScaleIfNeeded();
            if (HeadlessClimbRuntime.PendingQuit) return true;
            if (HandleGameOverScreen(now))
            {
                return true;
            }
            if (HandlePostAct3VictoryAndCredits(now))
            {
                return true;
            }
            CombatManager cm = CombatManager.Instance;
            bool isChangingRooms = RunManager.Instance != null && RunManager.Instance.IsChangingRooms;
            var syncState = (RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null)
                ? RunManager.Instance.ActionQueueSynchronizer.CombatState
                : MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat;
            bool syncNotIdle = RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null &&
                syncState != MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotInCombat;
            bool cmStarting = cm != null && cm.IsStarting;
            if (isChangingRooms || syncNotIdle || cmStarting)
            {
                if (cm == null || !cm.IsInProgress)
                {
                    if (_autoClimbBlockSince < 0.0)
                    {
                        _autoClimbBlockSince = now;
                        _autoClimbLastBlockLogAt = now;
                    }
                    else if (now - _autoClimbBlockSince >= 5.0 && now - _autoClimbLastBlockLogAt >= 5.0)
                    {
                        _autoClimbLastBlockLogAt = now;
                        RunState rsBlk = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                        int blkAct = rsBlk != null ? rsBlk.CurrentActIndex : -1;
                        int blkFloor = rsBlk != null ? rsBlk.TotalFloor : -1;
                        string blkRoom = (rsBlk != null && rsBlk.CurrentRoom != null) ? rsBlk.CurrentRoom.GetType().Name : "none";
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][AutoClimb] transition-blocked elapsed={0:F1}s isChangingRooms={1} syncNotIdle={2} syncState={3} cmStarting={4} act={5} floor={6} room={7}",
                            now - _autoClimbBlockSince, isChangingRooms, syncNotIdle, syncState, cmStarting, blkAct, blkFloor, blkRoom));
                    }
                    if (_autoClimbWasInCombat)
                    {
                        bool p1DeadEarly = false;
                        bool p2DeadEarly = false;
                        if (TurnCoordinator.AreAllPlayersDead(out p1DeadEarly, out p2DeadEarly))
                        {
                            _autoClimbWasInCombat = false;
                            CombatState csEarly = cm != null ? cm.DebugOnlyGetState() : null;
                            BattleTraceRecorder.EndBattle("lose", csEarly);
                            LogInfo("[AiTeammate][AutoClimb] Combat ended in defeat during room/sync transition -> settled lose");
                        }
                    }
                    return true;
                }
            }
            _autoClimbBlockSince = -1.0;
            bool zombieCombatBypassed = false;
            if (cm != null && cm.IsInProgress)
            {
                RunState rsCheck = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rsCheck != null && rsCheck.CurrentRoom != null)
                {
                    bool isEventRoom = rsCheck.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom;
                    bool isShopRoom = rsCheck.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MerchantRoom;
                    bool isRestRoom = rsCheck.CurrentRoom is MegaCrit.Sts2.Core.Rooms.RestSiteRoom;
                    if (isEventRoom || isShopRoom || isRestRoom)
                    {
                        CombatState csCheck = cm.DebugOnlyGetState();
                        bool hasCombatState = csCheck != null;
                        bool hasLivingEnemy = HasAnyLivingEnemy(csCheck);
                        var activeCombatNode = ResolveActiveCombatRoom(
                            rsCheck.CurrentRoom,
                            MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance,
                            MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Instance);
                        bool hasValidCombatNodeInTree = activeCombatNode != null
                            && GodotObject.IsInstanceValid(activeCombatNode)
                            && activeCombatNode.IsInsideTree();
                        bool playersMatch = DoCombatPlayersMatchRun(csCheck, rsCheck);

                        if (IsZombieCombatInProgress(
                            true,
                            isEventRoom,
                            cm.IsInProgress,
                            cm.IsOverOrEnding,
                            hasCombatState,
                            hasLivingEnemy,
                            hasValidCombatNodeInTree,
                            playersMatch))
                        {
                            zombieCombatBypassed = true;
                            if (now - _lastZombieCombatBypassLogAt >= 5.0)
                            {
                                _lastZombieCombatBypassLogAt = now;
                                BattleTraceRecorder.SafePrintErr(string.Format(
                                    "[AiTeammate][AutoClimb] zombie-combat-in-progress-bypassed room={0} act={1} floor={2} hasCs={3} hasLiveEnemy={4} hasCombatNode={5} playersMatch={6} isOver={7}",
                                    rsCheck.CurrentRoom.GetType().Name,
                                    rsCheck.CurrentActIndex,
                                    rsCheck.TotalFloor,
                                    hasCombatState,
                                    hasLivingEnemy,
                                    hasValidCombatNodeInTree,
                                    playersMatch,
                                    cm.IsOverOrEnding));
                            }
                        }
                    }
                }
            }
            if (cm != null && cm.IsInProgress && !zombieCombatBypassed)
            {
                if (!_autoClimbWasInCombat)
                {
                    _autoClimbWasInCombat = true;
                    _autoClimbStartTeamHp = 0;
                    try
                    {
                        CombatState csStart = cm.DebugOnlyGetState();
                        if (csStart != null && csStart.Players != null)
                        {
                            for (int pi = 0; pi < csStart.Players.Count; pi++)
                            {
                                var pl = csStart.Players[pi];
                                if (pl != null && pl.Creature != null) _autoClimbStartTeamHp += pl.Creature.CurrentHp;
                            }
                        }
                        LearnedValueStore.ReloadRlWeightsIfPresent();
                    }
                    catch { }
                    // #5.187: headless per-run battle/hp-loss accounting.
                    try { HeadlessClimbRuntime.OnCombatStarted(_autoClimbStartTeamHp); } catch { }
                }
                if (HeadlessClimbRuntime.IsHeadlessActive)
                {
                    return TickHeadlessDeterministicCombat(now, cm);
                }
                if (TurnCoordinator.ShouldUseMultiBotSerialEngine() || TurnCoordinator.IsPureNativeMode() || (TurnCoordinator.CachedSolverController == null && AccessTools.TypeByName("CombatSolver.SolverController") == null))
                {
                    if (TickP2NativeCombat(now)) return true;
                }
                if (TryRecoverStuckCombatTurnState(now)) return true;
                return TickP1AutoCombat(now);
            }

            if (zombieCombatBypassed)
            {
                if (_autoClimbWasInCombat)
                {
                    _autoClimbWasInCombat = false;
                    ResetCombatTickStateForCombatEnd();
                }
            }
            else if (_autoClimbWasInCombat)
            {
                _autoClimbWasInCombat = false;
                ResetCombatTickStateForCombatEnd();
                bool postCombatAllDead = false;
                bool postCombatStall = false;
                int postCombatTurns = 0;
                try
                {
                    CombatState csEnd = cm != null ? cm.DebugOnlyGetState() : null;
                    postCombatTurns = csEnd != null ? Math.Max(0, csEnd.RoundNumber) : 0;
                    bool p1Dead = false, p2Dead = false;
                    bool allDead = TurnCoordinator.AreAllPlayersDead(out p1Dead, out p2Dead);
                    bool stallAborted = HeadlessClimbRuntime.IsStallAbortActive;
                    postCombatAllDead = allDead;
                    postCombatStall = stallAborted;
                    string battleRes = allDead ? "lose" : (stallAborted ? "abandoned" : "win");
                    if (BattleTraceRecorder.IsRecording)
                    {
                        BattleTraceRecorder.EndBattle(battleRes, csEnd);
                    }
                    else if (!stallAborted)
                    {
                        RunState rsEnd = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                        int endTeamHp = 0;
                        List<string> p1Ids = new List<string>();
                        List<string> p2Ids = new List<string>();
                        var players = (csEnd != null && csEnd.Players != null && csEnd.Players.Count > 0)
                            ? csEnd.Players
                            : (rsEnd != null ? rsEnd.Players : null);
                        if (players != null)
                        {
                            for (int pi = 0; pi < players.Count; pi++)
                            {
                                var pl = players[pi];
                                if (pl == null) continue;
                                if (pl.Creature != null) endTeamHp += Math.Max(0, pl.Creature.CurrentHp);
                                List<string> dst = (pi == 0) ? p1Ids : p2Ids;
                                if (pl.Deck != null && pl.Deck.Cards != null)
                                {
                                    for (int ci = 0; ci < pl.Deck.Cards.Count; ci++)
                                    {
                                        var cardm = pl.Deck.Cards[ci];
                                        if (cardm != null && cardm.Id != null) dst.Add(cardm.Id.ToString());
                                    }
                                }
                            }
                        }
                        int hpLoss = Math.Max(0, _autoClimbStartTeamHp - endTeamHp);
                        LearnedValueStore.OnBattleFinished(!allDead, hpLoss, p1Ids, p2Ids);
                    }
                }
                catch { }
                // #5.187: headless per-run battle/hp-loss accounting.
                try { HeadlessClimbRuntime.OnCombatEnded(HeadlessTeamHp(), postCombatTurns, !postCombatAllDead && !postCombatStall); } catch { }
                if (HeadlessClimbRuntime.PendingQuit) return true;
                if (HeadlessClimbRuntime.IsHeadlessActive && !HeadlessClimbRuntime.IsRunActive)
                {
                    try
                    {
                        TurnCoordinator.ResetState("MaxBattlesReturnToMenu");
                        NGame gRet = NGame.Instance;
                        if (gRet != null && GodotObject.IsInstanceValid(gRet))
                        {
                            gRet.ReturnToMainMenu();
                        }
                    }
                    catch { }
                    return true;
                }
            }

            RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            if (rs == null) return false;

            // #5.187: floor progress = watchdog heartbeat + optional --max-floors smoke-test cap.
            try
            {
                HeadlessClimbRuntime.OnFloorProgress(rs.CurrentActIndex, rs.TotalFloor);
                if (HeadlessClimbRuntime.PendingQuit) return true;
            }
            catch { }

            // #5.165: drop act-scoped event carry-over on act change / EventRoom exit / new event floor.
            SyncEventCarryOverState(rs);

            // #5.137: a pending shop purchase can never outlive the merchant room; drop it so it cannot
            // block a later shop or the proceed/leave logic of another room type.
            if (_p1PendingShopTask != null && !(rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MerchantRoom))
            {
                ClearP1ShopPurchaseState("left_merchant_room_floor_" + rs.TotalFloor);
            }

            Player p1 = (rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
            double hpRatio = (p1 != null && p1.Creature != null && p1.Creature.MaxHp > 0)
                ? ((double)p1.Creature.CurrentHp / p1.Creature.MaxHp)
                : 1.0;

            string mapGateReason;
            if (CanVoteMapNodeNow(rs, out mapGateReason))
            {
                if (VoteBestMapNode(rs, now))
                {
                    return true;
                }
            }
            else
            {
                var mapScreenLog = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                if (mapScreenLog != null && GodotObject.IsInstanceValid(mapScreenLog) && mapScreenLog.IsOpen)
                {
                    LogMapGateThrottled(mapGateReason);
                }
            }

            var activeCombatRoom = ResolveActiveCombatRoom(
                rs.CurrentRoom,
                MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom.Instance,
                MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Instance);
            if (HasVisibleProceedButton(activeCombatRoom))
            {
                MethodInfo mProc = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom), "OnProceedButtonPressed", new Type[] { typeof(NButton) });
                if (mProc != null)
                {
                    _autoTestNextActionAt = now + ActionDelay(1.2);
                    LogInfo(string.Format("[AiTeammate][AutoClimb] {0}.OnProceedButtonPressed -> opening map",
                        rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom ? "NEventRoom.EmbeddedCombatRoom" : "NCombatRoom"));
                    mProc.Invoke(activeCombatRoom, new object[] { null });
                    return true;
                }
            }

            if (TryEnsureActTransitionVotedByP2())
            {
                _autoTestNextActionAt = now + ActionDelay(1.5);
                return true;
            }

            if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom && RunManager.Instance.EventSynchronizer != null)
            {
                // v1.5.0-S3: Periodically drive P2+ event state machine from the main loop so
                // empty-options-timeout and sub-choice completions are never orphaned.
                if (!ObserverMode.IsObserverOnlyActive() && rs.Players != null && rs.Players.Count >= 2
                    && !IsAncientDialogueActivelyPlaying(1.5)
                    && now - _lastP2EventTickAt >= 0.5)
                {
                    _lastP2EventTickAt = now;
                    try
                    {
                        FlowCoordinator.ResolveAllBotsPendingEvent(RunManager.Instance.EventSynchronizer);
                    }
                    catch (Exception exP2Ev)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] ResolveAllBotsPendingEvent tick failed: " + exP2Ev.Message);
                    }
                }

                EventModel localEv = null;
                try { localEv = RunManager.Instance.EventSynchronizer.GetLocalEvent(); } catch (Exception exLocEv) { BattleTraceRecorder.SafePrintErr("[AiTeammate][AutoClimb] GetLocalEvent failed: " + exLocEv.Message); }

                // #5.188 Task 2: an event that hands control to a bespoke sub-screen (the crystal
                // sphere divination grid is the live example) keeps `CurrentOptions` populated
                // while its async chain waits on that screen. Choosing an option again is a no-op,
                // which produced 237 identical submits before the 90s watchdog fired.
                if (localEv != null && TryHandleEventSubScreen(now, localEv)) return true;

                if (localEv != null && !localEv.IsFinished && localEv.CurrentOptions != null && localEv.CurrentOptions.Count > 0)
                {
                    _eventFinishedStallKey = "";
                    _eventFinishedStallSince = 0.0;
                    _autoTestNextActionAt = now + ActionDelay(1.2);
                    int chosenIdx = ChooseMacroEventOptionIndex(localEv, rs.TotalFloor);
                    if (localEv.IsFinished)
                    {
                        return true;
                    }
                    LogInfo("[AiTeammate][AutoClimb] EventRoom choosing option " + chosenIdx + " for P1");
                    try
                    {
                        RunManager.Instance.EventSynchronizer.ChooseLocalOption(chosenIdx);
                    }
                    catch (InvalidOperationException exEvFin)
                    {
                        if (exEvFin.Message != null && exEvFin.Message.IndexOf("already finished", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            BattleTraceRecorder.SafePrint("[AiTeammate][Event] local-event-already-finished-suppressed msg=" + exEvFin.Message);
                            return true;
                        }
                        throw;
                    }
                    return true;
                }
                if (localEv != null && (localEv.IsFinished || localEv.CurrentOptions == null || localEv.CurrentOptions.Count == 0))
                {
                    var evMapScreen = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                    if (evMapScreen == null || !GodotObject.IsInstanceValid(evMapScreen) || !evMapScreen.IsOpen)
                    {
                        var evRoom = MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Instance;
                        string evKey = rs.TotalFloor + ":" + (localEv.Id != null ? (localEv.Id.Entry ?? "ev") : "ev");
                        if (_eventFinishedStallKey != evKey || _eventFinishedStallSince <= 0.0)
                        {
                            _eventFinishedStallKey = evKey;
                            _eventFinishedStallSince = now;
                        }
                        else if (now - _eventFinishedStallSince >= 2.0)
                        {
                            _eventFinishedStallSince = now;
                            _autoTestNextActionAt = now + ActionDelay(1.2);
                            LogInfo("[AiTeammate][AutoClimb] EventRoom stalled >=2s -> recovering pending RewardsSet & proceed");
                            TryEnsureLocalRewardsSetCompletedOrSkipped(RunManager.Instance.RewardsSetSynchronizer, p1, null, "event-stall-recovery");
                            if (evRoom != null && GodotObject.IsInstanceValid(evRoom))
                            {
                                var embRoom = evRoom.EmbeddedCombatRoom;
                                if (embRoom != null && GodotObject.IsInstanceValid(embRoom))
                                {
                                    MethodInfo mEmbProc = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom), "OnProceedButtonPressed", new Type[] { typeof(NButton) });
                                    if (mEmbProc != null)
                                    {
                                        try { mEmbProc.Invoke(embRoom, new object[] { null }); } catch { }
                                    }
                                }
                                try { MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Proceed(); } catch { }
                            }
                            return true;
                        }

                        if (localEv.IsFinished && evRoom != null && GodotObject.IsInstanceValid(evRoom))
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.2);
                            LogInfo("[AiTeammate][AutoClimb] EventRoom finished -> NEventRoom.Proceed()");
                            MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom.Proceed();
                            return true;
                        }
                    }
                    else
                    {
                        _eventFinishedStallKey = "";
                        _eventFinishedStallSince = 0.0;
                    }
                }
            }
            else
            {
                _eventFinishedStallKey = "";
                _eventFinishedStallSince = 0.0;
            }

            if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.RestSiteRoom)
            {
                // #5.174 Task 1.3: if a native Mend targeting session is somehow left open, the
                // campfire transition never settles and the screen stays black. Nothing in an
                // AutoClimb run can legitimately target for >2s, so cancel it and let the room settle.
                RestTargetWatchdog.Tick("LocalDuoHost.RestSite");
                var restSync = RunManager.Instance.RestSiteSynchronizer;
                if (restSync != null)
                {
                    var localOpts = restSync.GetLocalOptions();
                    if (localOpts != null && localOpts.Count > 0)
                    {
                        if (_restAttemptFloor != rs.TotalFloor)
                        {
                            _restAttemptFloor = rs.TotalFloor;
                            _blacklistedRestOptions.Clear();
                            _lastRestAttemptKey = null;
                            _lastRestAttemptCount = 0;
                        }

                        Player p2Rest = (rs.Players != null && rs.Players.Count >= 2) ? rs.Players[1] : null;
                        double p2HpRatio = (p2Rest != null && p2Rest.Creature != null && p2Rest.Creature.MaxHp > 0)
                            ? (double)p2Rest.Creature.CurrentHp / p2Rest.Creature.MaxHp
                            : 1.0;
                        double minTeamHpRatio = Math.Min(hpRatio, p2HpRatio);
                        int p1Upgradable = CountUpgradableDeckCards(p1);

                        List<string> candidateKinds = new List<string>();
                        string chosenKind = "heal";
                        string restSource = "macro_rl";
                        string restAttrExtra = null;
                        // #5.173 / #5.248: AlphaDefect ONNX or live players + run evaluator
                        double p1BestUpgrade = RestSiteDecisionEvaluator.EstimateBestUpgradeValue(p1);
                        int chosenIdx = -1;
                        if (AlphaDefectMacroEngine.IsActiveForPlayer(p1))
                        {
                            try
                            {
                                for (int ri = 0; ri < localOpts.Count; ri++)
                                {
                                    var ro = localOpts[ri];
                                    if (ro != null && ro.IsEnabled)
                                    {
                                        candidateKinds.Add(ro is MegaCrit.Sts2.Core.Entities.RestSite.HealRestSiteOption ? "heal"
                                            : (ro is MegaCrit.Sts2.Core.Entities.RestSite.SmithRestSiteOption ? "smith"
                                            : (ro.OptionId ?? "other").ToLowerInvariant()));
                                    }
                                }
                                MacroDecisionResult adRest = AlphaDefectMacroEngine.EvaluateRestSite(
                                    p1, rs, localOpts, _blacklistedRestOptions, rs.TotalFloor, false, out chosenKind);
                                if (adRest.Success && adRest.ChosenIndex >= 0)
                                {
                                    chosenIdx = adRest.ChosenIndex;
                                    restSource = "alphadefect_onnx";
                                    restAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRest, p1);
                                }
                            }
                            catch (Exception exAdRest1)
                            {
                                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-rest evaluate fallback: " + exAdRest1.GetType().Name + ": " + exAdRest1.Message);
                                chosenIdx = -1;
                            }
                        }
                        if (chosenIdx < 0)
                        {
                            chosenIdx = SelectBestRestSiteOptionIndex(
                                localOpts, p1, p2Rest, rs, hpRatio, p2HpRatio, p1Upgradable, p1BestUpgrade,
                                _blacklistedRestOptions, out chosenKind, out candidateKinds);
                        }

                        if (chosenIdx >= 0)
                        {
                            string attemptKey = rs.TotalFloor + ":" + chosenIdx + ":" + chosenKind;
                            if (attemptKey == _lastRestAttemptKey)
                            {
                                _lastRestAttemptCount++;
                                // #5.173: with MiniatureTent the game lets us take SEVERAL options, so a
                                // repeat selection is the normal way to move on - never blacklist it.
                                if (_lastRestAttemptCount >= 2 && !RestSiteDecisionEvaluator.CanPickAnotherOption(p1))
                                {
                                    _blacklistedRestOptions.Add(attemptKey);
                                    LogInfo(string.Format("[AiTeammate][AutoClimb] RestSite option blacklisted after failed retries: {0}", attemptKey));
                                    chosenIdx = -1;
                                    if (AlphaDefectMacroEngine.IsActiveForPlayer(p1))
                                    {
                                        try
                                        {
                                            MacroDecisionResult adRetry = AlphaDefectMacroEngine.EvaluateRestSite(
                                                p1, rs, localOpts, _blacklistedRestOptions, rs.TotalFloor, false, out chosenKind);
                                            if (adRetry.Success && adRetry.ChosenIndex >= 0)
                                            {
                                                chosenIdx = adRetry.ChosenIndex;
                                                restSource = "alphadefect_onnx";
                                                restAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRetry, p1);
                                            }
                                        }
                                        catch (Exception exAdRest1)
                            {
                                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-rest evaluate fallback: " + exAdRest1.GetType().Name + ": " + exAdRest1.Message);
                                chosenIdx = -1;
                            }
                                    }
                                    if (chosenIdx < 0)
                                    {
                                        restSource = "macro_rl";
                                        restAttrExtra = null;
                                        chosenIdx = SelectBestRestSiteOptionIndex(
                                            localOpts, p1, p2Rest, rs, hpRatio, p2HpRatio, p1Upgradable, p1BestUpgrade,
                                            _blacklistedRestOptions, out chosenKind, out candidateKinds);
                                    }
                                    if (chosenIdx >= 0)
                                    {
                                        attemptKey = rs.TotalFloor + ":" + chosenIdx + ":" + chosenKind;
                                        _lastRestAttemptKey = attemptKey;
                                        _lastRestAttemptCount = 1;
                                    }
                                }
                            }
                            else
                            {
                                _lastRestAttemptKey = attemptKey;
                                _lastRestAttemptCount = 1;
                            }
                        }

                        if (chosenIdx >= 0)
                        {
                            string restKey = LearnedValueStore.GetHpBucket(minTeamHpRatio) + ":" + chosenKind;
                            LearnedValueStore.RecordRunMacroDecision("rest", restKey, rs.TotalFloor);
                            MacroTraceRecorder.RecordDecision("P1", "rest_site", candidateKinds, chosenKind, restSource, restAttrExtra);
                            _autoTestNextActionAt = now + ActionDelay(1.2);
                            LogInfo(string.Format("[AiTeammate][AutoClimb] RestSite choosing option idx={0} ({1}) for P1 (p1HpRatio={2:F2}, p2HpRatio={3:F2}, minTeamHp={4:F2}, upgradable={5})",
                                chosenIdx, chosenKind, hpRatio, p2HpRatio, minTeamHpRatio, p1Upgradable));
                            restSync.ChooseLocalOption(chosenIdx);
                            return true;
                        }
                    }
                }
                var restRoom = MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom.Instance;
                if (restRoom != null && GodotObject.IsInstanceValid(restRoom) && restRoom.ProceedButton != null && restRoom.ProceedButton.Visible)
                {
                    MethodInfo mProc = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom), "OnProceedButtonReleased", new Type[] { typeof(NButton) });
                    if (mProc != null)
                    {
                        _autoTestNextActionAt = now + ActionDelay(1.2);
                        LogInfo("[AiTeammate][AutoClimb] NRestSiteRoom.OnProceedButtonReleased -> opening map");
                        mProc.Invoke(restRoom, new object[] { null });
                        return true;
                    }
                }
            }

            if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.TreasureRoom)
            {
                var treasRoom = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom>();
                if (treasRoom != null && GodotObject.IsInstanceValid(treasRoom))
                {
                    var treasSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
                    FieldInfo fIsOpen = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_isRelicCollectionOpen");
                    bool isRelicOpen = false;
                    try { if (fIsOpen != null) isRelicOpen = (bool)fIsOpen.GetValue(treasRoom); } catch { }
                    FieldInfo fRelicCol = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_relicCollection");
                    Control relicCol = fRelicCol != null ? fRelicCol.GetValue(treasRoom) as Control : null;
                    bool relicColVisible = relicCol != null && GodotObject.IsInstanceValid(relicCol) && relicCol.Visible;
                    bool hasSyncRelics = treasSync != null && treasSync.CurrentRelics != null && treasSync.CurrentRelics.Count > 0;

                    FieldInfo fProcState = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_proceedButtonState");
                    int proceedBtnState = 0;
                    try { if (fProcState != null) proceedBtnState = Convert.ToInt32(fProcState.GetValue(treasRoom)); } catch { }
                    var procBtn = treasRoom.ProceedButton;
                    bool proceedBtnValid = procBtn != null && GodotObject.IsInstanceValid(procBtn);
                    bool proceedEnabled = proceedBtnValid && procBtn.IsEnabled;
                    bool proceedIsSkip = !proceedBtnValid || procBtn.IsSkip;

                    FieldInfo fChest = AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "_chestButton");
                    object chestObj = fChest != null ? fChest.GetValue(treasRoom) : null;
                    Control chestCtrl = chestObj as Control;
                    bool chestEnabled = false;
                    if (chestObj != null && (chestCtrl == null || GodotObject.IsInstanceValid(chestCtrl)))
                    {
                        try
                        {
                            PropertyInfo pChestEn = AccessTools.Property(chestObj.GetType(), "IsEnabled");
                            chestEnabled = pChestEn != null ? (bool)pChestEn.GetValue(chestObj, null) : (chestCtrl != null && chestCtrl.Visible);
                        }
                        catch { chestEnabled = chestCtrl != null && chestCtrl.Visible; }
                    }

                    // Sync manual chest opening so manual clicks never leave _lastOpenedTreasureFloor stale.
                    // #5.135: hasSyncRelics is NOT evidence of an opened chest (CurrentRelics is filled at
                    // room entry by BeginRelicPicking). Only the room's own opened-state signals count here,
                    // otherwise a single frame of "chest button not yet enabled" would latch this floor as
                    // already opened and re-create the very deadlock this directive fixes.
                    if (_lastOpenedTreasureFloor != rs.TotalFloor &&
                        (isRelicOpen || relicColVisible || proceedBtnState >= 2))
                    {
                        _lastOpenedTreasureFloor = rs.TotalFloor;
                        _lastTreasureOpenedAt = now;
                        LogInfo(string.Format("[AiTeammate][AutoClimb] NTreasureRoom detected chest already open floor={0} proceedState={1}", rs.TotalFloor, proceedBtnState));
                    }

                    bool shouldOpenChest, canVote;
                    EvaluateTreasureRoomGate(
                        isRelicOpen,
                        relicColVisible,
                        hasSyncRelics,
                        proceedBtnState,
                        proceedEnabled,
                        chestEnabled,
                        _lastOpenedTreasureFloor,
                        rs.TotalFloor,
                        now - _lastTreasureOpenedAt,
                        ActionDelay(0.8),
                        out shouldOpenChest,
                        out canVote);

                    if (shouldOpenChest)
                    {
                        MethodInfo mChest = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "OnChestButtonReleased", new Type[] { typeof(NButton) });
                        if (mChest != null)
                        {
                            int prevOpenedFloor = _lastOpenedTreasureFloor;
                            _lastOpenedTreasureFloor = rs.TotalFloor;
                            _lastTreasureOpenedAt = now;
                            _autoTestNextActionAt = now + ActionDelay(1.5);
                            LogInfo(string.Format(
                                "[AiTeammate][AutoClimb] NTreasureRoom opening chest floor={0} hasSyncRelics={1} (CurrentRelics pre-filled by BeginRelicPicking; chest-open gate no longer depends on it)",
                                rs.TotalFloor, hasSyncRelics));
                            try
                            {
                                mChest.Invoke(treasRoom, new object[] { null });
                            }
                            catch (Exception exChest)
                            {
                                // Native call failed: roll the floor latch back so this floor is retried
                                // instead of being permanently treated as "already opened".
                                if (_lastOpenedTreasureFloor == rs.TotalFloor) _lastOpenedTreasureFloor = prevOpenedFloor;
                                LogInfo("[AiTeammate][AutoClimb] NTreasureRoom opening chest failed: " + exChest.Message);
                            }
                            return true;
                        }
                    }

                    bool canProceedNow = CanClickTreasureProceed(proceedBtnState, isRelicOpen, relicColVisible, hasSyncRelics, proceedEnabled, proceedIsSkip);
                    if (!canVote && !canProceedNow)
                    {
                        if (now - _lastTreasureGateDiagAt >= 2.0)
                        {
                            _lastTreasureGateDiagAt = now;
                            LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "[AiTeammate][AutoClimb] NTreasureRoom gate-wait floor={0} lastOpen={1} isRelicOpen={2} colVis={3} hasSync={4} chestEn={5} procState={6} procEn={7}",
                                rs.TotalFloor, _lastOpenedTreasureFloor, isRelicOpen, relicColVisible, hasSyncRelics, chestEnabled, proceedBtnState, proceedEnabled));
                        }
                        return true;
                    }

                    Player p1Treas = (rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
                    var managedBotsTreas = LocalSquadManager5_209.GetManagedBotPlayers(rs);
                    bool p1Voted = false;
                    bool allBotsVoted = true;
                    Player unvotedBotTreas = null;
                    if (treasSync != null && hasSyncRelics)
                    {
                        if (p1Treas != null)
                        {
                            try
                            {
                                var vote = treasSync.GetPlayerVote(p1Treas);
                                p1Voted = vote.voteReceived;
                            }
                            catch { }
                        }
                        for (int bi = 0; bi < managedBotsTreas.Count; bi++)
                        {
                            Player bTreas = managedBotsTreas[bi];
                            if (bTreas == null) continue;
                            bool bVoted = false;
                            try
                            {
                                var bVote = treasSync.GetPlayerVote(bTreas);
                                bVoted = bVote.voteReceived;
                            }
                            catch { }
                            if (!bVoted)
                            {
                                allBotsVoted = false;
                                if (unvotedBotTreas == null) unvotedBotTreas = bTreas;
                            }
                        }
                    }

                    if (canVote)
                    {
                        if (!p1Voted && p1Treas != null)
                        {
                            string pickId, src, coreErr, scoresStr;
                            int chosenIdx = 0;
                            var bestRelic = FlowCoordinator.EvaluateRelicSelection(p1Treas, treasSync.CurrentRelics, out pickId, out src, out chosenIdx, out coreErr, out scoresStr);
                            List<string> candIds = new List<string>();
                            for (int ri = 0; ri < treasSync.CurrentRelics.Count; ri++)
                            {
                                var rm = treasSync.CurrentRelics[ri];
                                if (rm != null && rm.Id != null) candIds.Add("relic:" + rm.Id.Entry);
                            }
                            string chosenEntry = (bestRelic != null && bestRelic.Id != null) ? bestRelic.Id.Entry : pickId;
                            _autoTestNextActionAt = now + ActionDelay(0.9);
                            LogInfo(string.Format("[AiTeammate][AutoClimb] NTreasureRoomRelicCollection P1 voting idx={0} relic={1}", chosenIdx, chosenEntry));
                            ulong? prevNetId = LocalContext.NetId;
                            try
                            {
                                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = p1Treas.NetId; }
                                treasSync.PickRelicLocally(chosenIdx);
                            }
                            finally
                            {
                                if (!ObserverMode.IsObserverOnlyActive()) { LocalContext.NetId = prevNetId; }
                            }
                            int p1TreasDeckSz = (p1Treas.Deck != null && p1Treas.Deck.Cards != null) ? p1Treas.Deck.Cards.Count : 0;
                            string relSource = (src == "alphadefect_onnx") ? "alphadefect_onnx" : "macro_rl";
                            string relAttrExtra = (src == "alphadefect_onnx")
                                ? AlphaDefectMacroEngine.GetLastAttributionJson(p1Treas)
                                : MacroTraceRecorder.BuildAttributionFieldsJson(
                                    RelicSemanticRegistry.LastStaticRelicScore,
                                    RelicSemanticRegistry.LastNnRelicScore,
                                    RelicSemanticRegistry.LastDsRelicDelta,
                                    RelicSemanticRegistry.LastCaRelicDelta,
                                    p1TreasDeckSz);
                            LearnedValueStore.RecordRunMacroDecision("relic", chosenEntry, rs.TotalFloor);
                            MacroTraceRecorder.RecordDecision("P1", "relic_choice", candIds, "relic:" + chosenEntry, relSource, relAttrExtra);
                            return true;
                        }

                        if (!allBotsVoted && unvotedBotTreas != null &&
                            (TurnCoordinator.IsPureNativeMode() || (TurnCoordinator.CachedSolverController == null && AccessTools.TypeByName("CombatSolver.SolverController") == null)))
                        {
                            if (_p2LastTreasureVoteFloor == rs.TotalFloor && (now - _p2LastTreasureVoteAt) < 0.35)
                            {
                                return true;
                            }
                            string pickId2, src2, coreErr2, scoresStr2;
                            int chosenIdx2 = 0;
                            var bestRelic2 = FlowCoordinator.EvaluateRelicSelection(unvotedBotTreas, treasSync.CurrentRelics, out pickId2, out src2, out chosenIdx2, out coreErr2, out scoresStr2);
                            string chosenEntry2 = (bestRelic2 != null && bestRelic2.Id != null) ? bestRelic2.Id.Entry : pickId2;
                            _p2LastTreasureVoteFloor = rs.TotalFloor;
                            _p2LastTreasureVoteAt = now;
                            _autoTestNextActionAt = now + ActionDelay(0.45);
                            string voteMode = EnqueueP2RelicVote(unvotedBotTreas, chosenIdx2, treasSync);
                            LogInfo(string.Format("[AiTeammate][AutoClimb] NTreasureRoomRelicCollection P{0} voting idx={1} relic={2} mode={3}", unvotedBotTreas.NetId, chosenIdx2, chosenEntry2, voteMode));
                            return true;
                        }
                    }

                    bool allVoted = !hasSyncRelics || ((p1Treas == null || p1Voted) && allBotsVoted);
                    var mapInst = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                    bool mapAlreadyReady = mapInst != null
                        && GodotObject.IsInstanceValid(mapInst)
                        && mapInst.IsOpen
                        && mapInst.IsTravelEnabled;
                    if (mapAlreadyReady && !isRelicOpen && !relicColVisible && !hasSyncRelics)
                    {
                        _lastTreasureProceedFloor = rs.TotalFloor;
                    }
                    else if (canProceedNow && !canVote && allVoted && _lastTreasureProceedFloor != rs.TotalFloor && !mapAlreadyReady &&
                        (now - _lastTreasureProceedAttemptAt) >= ActionDelay(1.0))
                    {
                        MethodInfo mProc = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NTreasureRoom), "OnProceedButtonReleased", new Type[] { typeof(NButton) });
                        if (mProc != null)
                        {
                            _lastTreasureProceedAttemptAt = now;
                            _autoTestNextActionAt = now + ActionDelay(0.9);
                            LogInfo("[AiTeammate][AutoClimb] NTreasureRoom.OnProceedButtonReleased -> opening map");
                            mProc.Invoke(treasRoom, new object[] { null });
                            var postMap = MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
                            if (postMap != null && GodotObject.IsInstanceValid(postMap) && postMap.IsOpen && postMap.IsTravelEnabled)
                            {
                                _lastTreasureProceedFloor = rs.TotalFloor;
                            }
                            return true;
                        }
                    }
                }
            }

            if (rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.MerchantRoom)
            {
                var merchRoom = MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantRoom.Instance;
                if (merchRoom != null && GodotObject.IsInstanceValid(merchRoom))
                {
                    long shopNowMs = (long)Time.GetTicksMsec();
                    if (_shopRoomSettleFloor != rs.TotalFloor)
                    {
                        _shopRoomSettleFloor = rs.TotalFloor;
                        _shopRoomSettleStartMs = shopNowMs;
                    }
                    double shopSettledSec = (shopNowMs - _shopRoomSettleStartMs) / 1000.0;

                    // #5.137 (A): settle a purchase that went async on an earlier frame. This must run
                    // before any new purchase / proceed decision so the removal flow is never re-entered
                    // while NDeckCardSelectScreen still owns the screen.
                    string settledName;
                    int settledFloor;
                    double settledScore;
                    ShopPurchasePoll shopPoll = PollP1ShopPurchase(shopNowMs, ShopPendingTimeoutSec, out settledName, out settledFloor, out settledScore);
                    if (shopPoll == ShopPurchasePoll.Completed)
                    {
                        RecordShopP1PurchaseSettled(settledName, settledFloor, settledScore, p1, true);
                        _autoTestNextActionAt = now + ActionDelay(0.45);
                        return true;
                    }
                    if (shopPoll == ShopPurchasePoll.Failed)
                    {
                        LogInfo("[AiTeammate][AutoClimb] Shop P1 async purchase failed name=" + (settledName != null ? settledName : "none")
                            + " err=" + (_lastShopPurchaseError != null ? _lastShopPurchaseError : "none") + " -> releasing shop gate");
                        if (settledFloor >= 0) _lastShopFloorVisited = settledFloor;
                        _autoTestNextActionAt = now + ActionDelay(0.6);
                        return true;
                    }
                    if (shopPoll == ShopPurchasePoll.TimedOut)
                    {
                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AutoClimb] Shop P1 async purchase TIMEOUT after {0:F1}s name={1} floor={2} -> force-clearing pending state",
                            ShopPendingTimeoutSec, settledName != null ? settledName : "none", settledFloor));
                        if (settledFloor >= 0) _lastShopFloorVisited = settledFloor;
                        _autoTestNextActionAt = now + ActionDelay(0.8);
                        return true;
                    }
                    if (shopPoll == ShopPurchasePoll.Pending)
                    {
                        _autoTestNextActionAt = now + ActionDelay(0.3);
                        return true;
                    }

                    bool overlayBusy = IsCardSelectionOverlayActive();
                    if (IsP1ShopPurchaseBusy(overlayBusy))
                    {
                        LogShopGateThrottled(overlayBusy ? "selection_overlay_active" : "purchase_pending");
                        _autoTestNextActionAt = now + ActionDelay(0.35);
                        return true;
                    }

                    var merchantInv = ResolveP1MerchantInventory(rs, merchRoom);
                    bool uiExpanded = IsMerchantInventoryExpanded(merchRoom);
                    if (merchantInv == null || !uiExpanded)
                    {
                        // #5.137 (B): the room Inventory field can be readable while NMerchantRoom has not
                        // actually expanded its merchant UI yet (black transition). Open it and wait.
                        if (merchantInv == null || !HasMerchantInventoryNode(merchRoom))
                        {
                            if ((shopNowMs - _lastShopOpenInventoryMs) >= 700)
                            {
                                _lastShopOpenInventoryMs = shopNowMs;
                                try { merchRoom.OpenInventory(); } catch { }
                                LogInfo("[AiTeammate][AutoClimb] NMerchantRoom.OpenInventory() -> waiting for merchant UI (inv="
                                    + (merchantInv != null ? "yes" : "no") + ", uiExpanded=" + (uiExpanded ? "yes" : "no") + ")");
                            }
                        }
                        else
                        {
                            LogShopGateThrottled("merchant_ui_expanding");
                        }
                        _autoTestNextActionAt = now + ActionDelay(0.5);
                        return true;
                    }

                    if (_lastShopFloorVisited != rs.TotalFloor)
                    {
                        if (!CanStartP1ShopPurchase(overlayBusy, uiExpanded, shopSettledSec, ActionDelay(0.8)))
                        {
                            LogShopGateThrottled("shop_entry_settling");
                            _autoTestNextActionAt = now + ActionDelay(0.35);
                            return true;
                        }
                        if (TryAutoShopP1Once(rs, merchRoom, merchantInv, p1))
                        {
                            _autoTestNextActionAt = now + ActionDelay(0.55);
                            return true;
                        }
                        _lastShopFloorVisited = rs.TotalFloor;
                        _shopProceedWaitStartTicks = shopNowMs;
                    }

                    if (FlowCoordinator.IsExecutingP2AutoShop)
                    {
                        long waitMs = shopNowMs - _shopProceedWaitStartTicks;
                        if (_shopProceedWaitStartTicks > 0 && waitMs < 3000)
                        {
                            _autoTestNextActionAt = now + ActionDelay(0.4);
                            return true;
                        }
                    }

                    if (merchRoom.ProceedButton != null && merchRoom.ProceedButton.Visible)
                    {
                        // #5.137: never leave the shop while a purchase / selection overlay is still in flight.
                        if (!CanProceedShopP1(overlayBusy))
                        {
                            LogShopGateThrottled("proceed_blocked_by_pending_purchase");
                            _autoTestNextActionAt = now + ActionDelay(0.35);
                            return true;
                        }
                        MethodInfo mProc = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantRoom), "OnProceedButtonReleased", new Type[] { typeof(NButton) });
                        if (mProc != null)
                        {
                            _autoTestNextActionAt = now + ActionDelay(1.2);
                            LogInfo("[AiTeammate][AutoClimb] NMerchantRoom.OnProceedButtonReleased -> opening map");
                            mProc.Invoke(merchRoom, new object[] { null });
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        // ------------------------------------------------------------------------------------
        // #5.138 Event low-HP safety model (pure logic; no Godot / no game objects -> unit testable)
        // ------------------------------------------------------------------------------------

        /// <summary>Risk class of a single event option.</summary>
        public enum EventOptionRisk
        {
            Neutral = 0,
            SafeExit = 1,
            SelfHarm = 2,
            Lethal = 3
        }

        /// <summary>Godot-free snapshot of one EventOption (built from TextKey / Title / WillKillPlayer).</summary>
        public sealed class EventOptionProbe
        {
            public string Key = "";
            public string EntryKey = "";
            public string Text = "";
            public bool Locked;
            public bool Proceed;
            public bool WillKill;
            public double LearnedScore;
            // #5.139 situational prior (semantic tag + HP bucket)
            public EventSemantic Semantic = EventSemantic.Unknown;
            public double Prior;
            public string HpBucket = "MID";
            public string OptionTag = "";
            // #5.175 unified event engine (Godot-free, shared with P2).
            public bool HasSemanticEval;
            public double SemanticScore;
            public EventRiskClass SemanticRisk = EventRiskClass.Safe;
            public string SemanticSummary = "";
            // #5.180 Task 1.2: the unified evaluator needs a PER-OPTION context. Sharing one
            // context let EventOption 1's WillKillPlayer / Relic bleed into option 0, which is how
            // SLIPPERY_BRIDGE ended up treating OVERCOME as a lethal self-harm pick.
            public EventDecisionContext SemanticCtx;
        }

        // Tokens that describe "leave / stop / refuse" style options: choosing them cannot hurt you.
        private static readonly string[] EventSafeExitTokens = new string[]
        {
            "EXIT", "LEAVE", "ABSTAIN", "DEPART", "WALK_AWAY", "BACK_OUT", "RETREAT", "FLEE",
            "REFUSE", "DECLINE", "STOP", "WITHDRAW", "PROCEED"
        };

        // Tokens that describe "keep going / take the damage" style options: repeated choice drains HP.
        private static readonly string[] EventSelfHarmTokens = new string[]
        {
            "LINGER", "IMMERSE", "BATHE", "SUBMERGE", "DIVE", "DRINK", "EAT", "DEVOUR",
            "SACRIFICE", "BLEED", "WOUND", "OFFER", "STAY", "AGAIN", "MORE", "DEEPER",
            "TOUCH", "GRAB", "REACH", "INSIST", "GAMBLE", "RISK"
        };

        // Repeat guard: this many identical consecutive picks of a self-harm option -> switch to exit.
        public const int EventSelfHarmRepeatLimit = 3;

        // ------------------------------------------------------------------------------------
        // #5.139 Event semantics: replace "default 50 / pick option 0" with a situational prior
        // ------------------------------------------------------------------------------------

        /// <summary>Primary semantic meaning of an event option (drives the EVTAG RL key).</summary>
        public enum EventSemantic
        {
            Unknown = 0,
            Leave = 1,
            Heal = 2,
            MaxHp = 3,
            Relic = 4,
            Gold = 5,
            Upgrade = 6,
            Remove = 7,
            Transform = 8,
            Card = 9,
            Potion = 10,
            HpCost = 11,
            Curse = 12,
            Fight = 13
        }

        /// <summary>Situational context used to score an event option (no Godot types -> testable).</summary>
        public sealed class EventOptionContext
        {
            public int CurrentHp = 1;
            public int MaxHp = 1;
            public int InitialMaxHp = 70;
            public double HpRatio = 1.0;
            public double MinTeamHpRatio = 1.0;
            public int Gold;
            public int CurseCount;
            public int BasicCardCount;      // Strikes / Defends still in the deck
            public int UnupgradedKeyCount;  // high-value cards not upgraded yet
            // #5.175: when set, the unified EventDecisionEvaluator is authoritative.
            public bool UseEventSemantics;
            public string EventTypeName = "";
            public EventDecisionContext SemanticContext;
        }

        private static readonly string[] EvMaxHpLossVerbTokens = { "LOSE", "COST", "PAY", "SACRIFICE", "DECIPHER", "DEDUCT", "REDUCE", "失去", "消耗", "减少", "降低", "扣", "解读" };

        public static bool IsMaxHpCostOption(string key, string text, out int estimatedMaxHpLoss)
        {
            estimatedMaxHpLoss = 0;
            string kU = (key != null ? key : "").ToUpperInvariant();
            string tU = (text != null ? text : "").ToUpperInvariant();
            string all = kU + " " + tU;

            if (kU.IndexOf("DECIPHER_4", StringComparison.Ordinal) >= 0) { estimatedMaxHpLoss = 999; return true; }
            if (kU.IndexOf("DECIPHER_3", StringComparison.Ordinal) >= 0) { estimatedMaxHpLoss = 24; return true; }
            if (kU.IndexOf("DECIPHER_2", StringComparison.Ordinal) >= 0) { estimatedMaxHpLoss = 12; return true; }
            if (kU.IndexOf("DECIPHER_1", StringComparison.Ordinal) >= 0) { estimatedMaxHpLoss = 6; return true; }

            bool hasMaxHp = ContainsAnyToken(all, EvMaxHpTokens);
            bool hasLossVerb = ContainsAnyToken(all, EvMaxHpLossVerbTokens);
            bool isDecipher = kU.IndexOf("DECIPHER", StringComparison.Ordinal) >= 0;
            if (!isDecipher && !(hasMaxHp && hasLossVerb)) return false;

            // Parse integer cost from text if available (e.g. "失去 12 点最大生命" / "Lose 24 Max HP")
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(all, @"\b(\d{1,3})\b");
                if (m.Success)
                {
                    int v;
                    if (int.TryParse(m.Groups[1].Value, out v) && v > 0)
                    {
                        estimatedMaxHpLoss = v;
                        return true;
                    }
                }
            }
            catch { }
            estimatedMaxHpLoss = isDecipher ? 24 : 10;
            return true;
        }

        private static readonly string[] EvHealTokens = { "HEAL", "REST", "RECOVER", "MEND", "CURE", "REJUVEN", "治疗", "恢复", "痊愈" };
        private static readonly string[] EvMaxHpTokens = { "MAX_HP", "MAXHP", "MAX HEALTH", "最大生命", "生命上限" };
        private static readonly string[] EvRelicTokens = { "RELIC", "ARTIFACT", "遗物" };
        private static readonly string[] EvGoldTokens = { "GOLD", "COIN", "TREASURE", "PAY", "金币", "钱" };
        private static readonly string[] EvUpgradeTokens = { "UPGRADE", "SMITH", "REFINE", "升级", "锻造" };
        private static readonly string[] EvRemoveTokens = { "REMOVE", "PURGE", "DELETE", "移除", "删除" };
        private static readonly string[] EvTransformTokens = { "TRANSFORM", "CONVERT", "转化", "变换" };
        private static readonly string[] EvCardTokens = { "CARD", "DECK", "CHOOSE_A_CARD", "卡牌", "牌" };
        private static readonly string[] EvPotionTokens = { "POTION", "药水" };
        private static readonly string[] EvCurseTokens = { "CURSE", "CURSED", "诅咒" };
        private static readonly string[] EvFightTokens = { "FIGHT", "BATTLE", "COMBAT", "ATTACK", "战斗", "作战" };
        private static readonly string[] EvHpCostTokens = { "HP_COST", "LOSE_HP", "LOSE HEALTH", "BLOOD", "SACRIFICE", "PAY_HP", "生命", "流血", "献祭" };

        /// <summary>LOW / MID / HIGH HP bucket used both in the trace key and the RL fine key.</summary>
        public static string EventHpBucket(double hpRatio)
        {
            // Kept byte-identical to scripts/rl_worker/train_from_traces.py hp_bucket() so the
            // fine key written by the mod is the same key the trainer updates.
            if (hpRatio < 0.45) return "LOW";
            if (hpRatio <= 0.75) return "MID";
            return "HIGH";
        }

        private static bool ContainsAnyToken(string upper, string[] tokens)
        {
            if (string.IsNullOrEmpty(upper) || tokens == null) return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (upper.IndexOf(tokens[i], StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>Classifies an option from its loc key + title/description text (bilingual tokens).</summary>
        public static EventSemantic ClassifyEventSemantic(string key, string text)
        {
            string all = ((key != null ? key : "") + " " + (text != null ? text : "")).ToUpperInvariant();
            if (all.Length == 0) return EventSemantic.Unknown;
            // Order matters: explicit cost/curse signals win over the reward they are bundled with.
            int dummyLoss;
            if (IsMaxHpCostOption(key, text, out dummyLoss)) return EventSemantic.HpCost;
            if (ContainsAnyToken(all, EvCurseTokens)) return EventSemantic.Curse;
            if (ContainsAnyToken(all, EvFightTokens)) return EventSemantic.Fight;
            if (ContainsAnyToken(all, EvRemoveTokens)) return EventSemantic.Remove;
            if (ContainsAnyToken(all, EvUpgradeTokens)) return EventSemantic.Upgrade;
            if (ContainsAnyToken(all, EvTransformTokens)) return EventSemantic.Transform;
            if (ContainsAnyToken(all, EvRelicTokens)) return EventSemantic.Relic;
            if (ContainsAnyToken(all, EvMaxHpTokens)) return EventSemantic.MaxHp;
            if (ContainsAnyToken(all, EvHealTokens)) return EventSemantic.Heal;
            if (ContainsAnyToken(all, EvGoldTokens)) return EventSemantic.Gold;
            if (ContainsAnyToken(all, EvPotionTokens)) return EventSemantic.Potion;
            if (ContainsAnyToken(all, EvHpCostTokens)) return EventSemantic.HpCost;
            string tok = NormalizeEventOptionToken(key);
            for (int i = 0; i < EventSafeExitTokens.Length; i++)
            {
                if (tok.IndexOf(EventSafeExitTokens[i], StringComparison.Ordinal) >= 0) return EventSemantic.Leave;
            }
            if (ContainsAnyToken(all, EvCardTokens)) return EventSemantic.Card;
            return EventSemantic.Unknown;
        }

        /// <summary>RL semantic tag string for the EVTAG key.</summary>
        public static string EventSemanticTag(EventSemantic sem)
        {
            return sem.ToString().ToUpperInvariant();
        }

        /// <summary>
        /// Situational prior for one option. Replaces the old flat "50 for everything", so the bot
        /// stops walking into 40%-HP HP-cost options just because option 0 was the default.
        /// </summary>
        public static double ScoreEventOptionPrior(string key, string text, EventOptionContext ctx)
        {
            if (ctx == null) ctx = new EventOptionContext();
            double hpRatio = ctx.MaxHp > 0 ? Math.Min(1.0, Math.Max(0.0, (double)ctx.CurrentHp / ctx.MaxHp)) : 0.5;
            string bucket = EventHpBucket(hpRatio);
            string all = ((key != null ? key : "") + " " + (text != null ? text : "")).ToUpperInvariant();
            EventSemantic sem = ClassifyEventSemantic(key, text);
            int maxHpLoss = 0;
            bool maxHpCost = IsMaxHpCostOption(key, text, out maxHpLoss);
            bool hpCost = ContainsAnyToken(all, EvHpCostTokens) || maxHpCost;
            bool curse = ContainsAnyToken(all, EvCurseTokens);
            bool heal = ContainsAnyToken(all, EvHealTokens);
            bool relic = ContainsAnyToken(all, EvRelicTokens);
            bool gold = ContainsAnyToken(all, EvGoldTokens);
            bool upgrade = ContainsAnyToken(all, EvUpgradeTokens) && !maxHpCost;
            bool remove = ContainsAnyToken(all, EvRemoveTokens);
            bool transform = ContainsAnyToken(all, EvTransformTokens);
            bool fight = ContainsAnyToken(all, EvFightTokens);
            bool maxHpUp = ContainsAnyToken(all, EvMaxHpTokens) && !maxHpCost;

            if (maxHpCost)
            {
                int initMax = ctx.InitialMaxHp > 0 ? ctx.InitialMaxHp : 70;
                int minFloor = Math.Max(35, (int)Math.Ceiling(initMax * 0.55));
                int afterMaxHp = ctx.MaxHp - maxHpLoss;
                if (afterMaxHp <= 1 || afterMaxHp < minFloor || maxHpLoss >= 20 || ctx.MaxHp < minFloor)
                {
                    return -500.0; // Absolute MaxHp survival floor: never drain MaxHp to 1 or below floor
                }
                double costPenalty = maxHpLoss * 2.5;
                if (ctx.UnupgradedKeyCount <= 1 || afterMaxHp < 48)
                {
                    if (maxHpLoss > 6) return -120.0;
                    costPenalty += 22.0;
                }
                if (hpRatio < 0.75) costPenalty += 25.0; // prefer SMASH heal when hurt
                return 8.0 - costPenalty;
            }

            double score = 0.0;
            // Leaving is always survivable; it only wins outright when HP is low or nothing good is offered.
            if (sem == EventSemantic.Leave)
            {
                score += bucket == "LOW" ? 42.0 : (bucket == "MID" ? 8.0 : -4.0);
            }
            if (heal)
            {
                score += (1.0 - hpRatio) * 62.0;
                if (bucket == "HIGH") score += 4.0;
            }
            if (maxHpUp)
            {
                score += bucket == "LOW" ? -6.0 : 16.0;
            }
            if (relic)
            {
                score += bucket == "LOW" ? 10.0 : 27.0;
                if (curse) score -= 12.0;          // cursed relic: still good, just less
            }
            if (gold)
            {
                score += bucket == "HIGH" ? 12.0 : (bucket == "MID" ? 7.0 : 2.0);
            }
            if (upgrade)
            {
                score += ctx.UnupgradedKeyCount > 0 ? 20.0 : 8.0;
                if (bucket == "LOW") score -= 6.0;
            }
            if (remove)
            {
                score += (ctx.CurseCount > 0 || ctx.BasicCardCount >= 4) ? 22.0 : 7.0;
                if (bucket == "LOW") score -= 4.0;
            }
            if (transform)
            {
                score += 13.0;
            }
            if (sem == EventSemantic.Card)
            {
                score += 8.0;
            }
            if (sem == EventSemantic.Potion)
            {
                score += 5.0;
            }
            if (fight)
            {
                score += bucket == "HIGH" ? 8.0 : (bucket == "MID" ? -10.0 : -26.0);
            }
            // Paying HP is cheap at full HP and suicide at low HP.
            if (hpCost)
            {
                if (bucket == "LOW") score -= 72.0;
                else if (bucket == "MID") score -= 24.0;
                else score += 6.0;
            }
            if (curse && !relic)
            {
                score -= bucket == "LOW" ? 34.0 : 26.0;
            }
            // Team member about to die: never trade HP for trinkets.
            if (ctx.MinTeamHpRatio > 0.0 && ctx.MinTeamHpRatio <= 0.3 && (hpCost || curse || fight))
            {
                score -= 25.0;
            }
            if (ctx.Gold <= 20 && gold && all.IndexOf("PAY", StringComparison.Ordinal) >= 0)
            {
                score -= 10.0;   // can't afford it
            }
            return score;
        }

        private static string _lastEventChoiceEvId;
        private static int _lastEventChoiceIdx = -1;
        private static int _lastEventChoiceRepeat;

        /// <summary>Extracts the short option key from a loc key like "ABYSSAL_BATHS.pages.ALL.options.EXIT_BATHS".</summary>
        public static string NormalizeEventOptionToken(string key)
        {
            // #5.180: one single normaliser for P1 (same as the unified evaluator), so a key that
            // still carries a ".title" / ".description" LocString suffix resolves to the option
            // token instead of the literal word "TITLE".
            return EventDecisionEvaluator.CanonOptionKey(key);
        }

        /// <summary>Classifies an option as safe-exit / self-harm / lethal (lethal wins over everything).</summary>
        public static EventOptionRisk ClassifyEventOption(string key, bool willKill)
        {
            return ClassifyEventOption(key, "", willKill);
        }

        public static EventOptionRisk ClassifyEventOption(string key, string text, bool willKill)
        {
            if (willKill) return EventOptionRisk.Lethal;
            int dummyLoss;
            if (IsMaxHpCostOption(key, text, out dummyLoss)) return EventOptionRisk.SelfHarm;
            string tok = NormalizeEventOptionToken(key);
            if (tok.Length == 0) return EventOptionRisk.Neutral;
            for (int i = 0; i < EventSafeExitTokens.Length; i++)
            {
                if (tok.IndexOf(EventSafeExitTokens[i], StringComparison.Ordinal) >= 0) return EventOptionRisk.SafeExit;
            }
            for (int i = 0; i < EventSelfHarmTokens.Length; i++)
            {
                if (tok.IndexOf(EventSelfHarmTokens[i], StringComparison.Ordinal) >= 0) return EventOptionRisk.SelfHarm;
            }
            return EventOptionRisk.Neutral;
        }

        /// <summary>True when HP is low enough that any extra out-of-combat self damage is unacceptable.</summary>
        public static bool IsEventHpCritical(int currentHp, int maxHp, double minTeamHpRatio)
        {
            if (currentHp <= 5) return true;
            if (currentHp <= 10) return true;
            if (maxHp > 0 && (double)currentHp / (double)maxHp <= 0.25) return true;
            if (minTeamHpRatio > 0.0 && minTeamHpRatio <= 0.25) return true;
            return false;
        }

        /// <summary>
        /// Pure event-option decision. Never lets the bot re-pick a HP-draining option while the team is
        /// low, never picks an option the game itself flags as lethal (EventOption.WillKillPlayer), and
        /// breaks the "1 HP x N LINGER" loop by switching to a safe exit option.
        /// </summary>
        public static int DecideEventOptionIndex(
            string evId,
            List<EventOptionProbe> options,
            int currentHp,
            int maxHp,
            double minTeamHpRatio,
            bool exploreRoll,
            int exploreIndex,
            int lastChosenIndex,
            int sameOptionRepeat,
            out string reason)
        {
            var ctx = new EventOptionContext();
            ctx.CurrentHp = currentHp;
            ctx.MaxHp = Math.Max(1, maxHp);
            ctx.HpRatio = Math.Max(1, maxHp) > 0 ? (double)currentHp / Math.Max(1, maxHp) : 1.0;
            ctx.MinTeamHpRatio = minTeamHpRatio;
            return DecideEventOptionIndex(evId, options, ctx, exploreRoll, exploreIndex, lastChosenIndex, sameOptionRepeat, out reason);
        }

        /// <summary>#5.139: situational overload (HP bucket + gold / deck context + semantic priors).</summary>
        public static int DecideEventOptionIndex(
            string evId,
            List<EventOptionProbe> options,
            EventOptionContext ctx,
            bool exploreRoll,
            int exploreIndex,
            int lastChosenIndex,
            int sameOptionRepeat,
            out string reason)
        {
            reason = "empty";
            if (ctx == null) ctx = new EventOptionContext();
            int currentHp = ctx.CurrentHp;
            int maxHp = Math.Max(1, ctx.MaxHp);
            double minTeamHpRatio = ctx.MinTeamHpRatio;
            if (options == null || options.Count == 0) return 0;

            List<int> valid = new List<int>();
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] != null && !options[i].Locked) valid.Add(i);
            }
            if (valid.Count == 0)
            {
                for (int i = 0; i < options.Count; i++) valid.Add(i);
                reason = "all_locked";
            }

            EventOptionRisk[] risk = new EventOptionRisk[options.Count];
            double[] prior = new double[options.Count];
            string hpBucket = EventHpBucket(ctx.MaxHp > 0 ? (double)ctx.CurrentHp / Math.Max(1, ctx.MaxHp) : 0.5);
            for (int i = 0; i < options.Count; i++)
            {
                EventOptionProbe p = options[i];
                string optKey = p != null ? (p.EntryKey.Length > 0 ? p.EntryKey : p.Key) : "";
                risk[i] = p == null ? EventOptionRisk.Neutral : ClassifyEventOption(optKey, p.Text, p.WillKill);
                if (p != null && p.Proceed && risk[i] != EventOptionRisk.Lethal) risk[i] = EventOptionRisk.SafeExit;
                if (p == null) continue;
                p.HpBucket = hpBucket;
                p.Semantic = ClassifyEventSemantic(p.EntryKey, p.Text);
                p.OptionTag = EventSemanticTag(p.Semantic);
                p.Prior = ScoreEventOptionPrior(optKey, p.Text, ctx);
                if (ctx.UseEventSemantics && ctx.SemanticContext != null && !string.IsNullOrEmpty(ctx.EventTypeName))
                {
                    // #5.180 Task 1.2: score with THIS option's own context. Falling back to the
                    // shared context is only for callers that cannot build one per option.
                    EventDecisionContext semCtx = p.SemanticCtx != null ? p.SemanticCtx : ctx.SemanticContext;
                    // Never mutate the SHARED context (that is exactly the bleed we are fixing);
                    // only the dedicated per-option instance may be upgraded with WillKill.
                    if (p.WillKill && !semCtx.WillKillPlayer && !object.ReferenceEquals(semCtx, ctx.SemanticContext))
                        semCtx.WillKillPlayer = true;
                    // #5.175: exact event+option semantics override blind keyword tokens. A free
                    // Heal/Eat/Grab option is never SelfHarm just because its TextKey says EAT.
                    p.HasSemanticEval = true;
                    p.SemanticScore = EventDecisionEvaluator.ScoreOption(ctx.EventTypeName, optKey, semCtx);
                    EventOptionOutcome sem = EventDecisionEvaluator.OutcomeFor(ctx.EventTypeName, optKey, semCtx);
                    p.SemanticRisk = sem.GetRisk(semCtx);
                    p.SemanticSummary = sem.Summary;
                    p.Prior = p.SemanticScore;
                    if (p.SemanticScore <= -9000.0) risk[i] = EventOptionRisk.Lethal;
                    else if (semCtx.WillKillPlayer || sem.IsFatalOrAbandon) risk[i] = EventOptionRisk.Lethal;
                    else if (!p.WillKill && !sem.IsFatalOrAbandon
                             && sem.HpLoss == 0 && sem.MaxHpLoss == 0 && !sem.EntersCombat &&
                             sem.CurseIds.Count == 0 && sem.DowngradeCount == 0)
                        risk[i] = EventOptionRisk.Neutral;   // kill the old EAT/DRINK/GRAB false positives
                    else if (p.SemanticRisk == EventRiskClass.SelfHarm) risk[i] = EventOptionRisk.SelfHarm;
                    // A non-lethal outcome must NEVER clear an already-true WillKillPlayer.
                    if (p.WillKill) risk[i] = EventOptionRisk.Lethal;
                }
                prior[i] = p.Prior;
                if (p.Prior <= -400.0) risk[i] = EventOptionRisk.Lethal;
            }

            // 1. Hard veto: an option the game says would kill the player is never chosen if any
            //    alternative survives (regardless of HP level or exploration roll).
            List<int> candidates = new List<int>();
            for (int i = 0; i < valid.Count; i++)
            {
                if (risk[valid[i]] != EventOptionRisk.Lethal) candidates.Add(valid[i]);
            }
            bool allLethal = candidates.Count == 0;
            if (allLethal)
            {
                candidates = new List<int>(valid);
                reason = "all_options_lethal";
            }

            bool critical = IsEventHpCritical(currentHp, maxHp, minTeamHpRatio);
            bool lowBar = currentHp <= 20
                || (maxHp > 0 && (double)currentHp / (double)maxHp <= 0.5)
                || minTeamHpRatio <= 0.5;
            // #5.180 Task 1.3: the old guard only fired when the repeated option happened to be
            // classified SelfHarm. An option that had been (wrongly) promoted to Lethal — every
            // SlipperyBridge HOLD_ON after the fake-lethal scoring bug — was therefore re-picked
            // forever (godot.log: repeat=7 .. repeat=110). ANY non-SafeExit answer repeated 3+
            // times is a loop and must be rotated away from.
            bool repeatedNonExit = sameOptionRepeat >= EventSelfHarmRepeatLimit
                && lastChosenIndex >= 0 && lastChosenIndex < risk.Length
                && risk[lastChosenIndex] != EventOptionRisk.SafeExit;
            bool repeatLoop = repeatedNonExit;
            bool repeatDrain = repeatedNonExit && lowBar;

            if (critical || repeatDrain || repeatLoop)
            {
                bool rotate = repeatLoop;
                List<int> safe = new List<int>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    int idx = candidates[i];
                    if (risk[idx] != EventOptionRisk.SafeExit) continue;
                    if (rotate && idx == lastChosenIndex && candidates.Count > 1) continue;
                    safe.Add(idx);
                }
                if (safe.Count > 0)
                {
                    reason = critical ? "critical_hp_safe_exit" : "repeat_selfharm_guard";
                    return PickBestOption(options, safe);
                }
                List<int> notSelfHarm = new List<int>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    int idx = candidates[i];
                    if (risk[idx] == EventOptionRisk.SelfHarm) continue;
                    if (rotate && idx == lastChosenIndex && candidates.Count > 1) continue;
                    notSelfHarm.Add(idx);
                }
                if (notSelfHarm.Count > 0 && (notSelfHarm.Count < candidates.Count || critical || rotate))
                {
                    reason = critical ? "critical_hp_avoid_selfharm" : "repeat_selfharm_guard_avoid_selfharm";
                    return PickBestOption(options, notSelfHarm);
                }
                if (!allLethal)
                {
                    reason = critical ? "critical_hp_forced_selfharm" : "repeat_selfharm_forced";
                }
            }

            // #5.180: when every option is flagged lethal, prefer one the game does NOT declare
            // WillKillPlayer, and after two identical picks rotate away from the loop option while
            // any other option exists. This makes "click HOLD_ON_LOOP 110 times" unreachable.
            if (allLethal)
            {
                List<int> notWillKill = new List<int>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    EventOptionProbe cp = options[candidates[i]];
                    if (cp == null || !cp.WillKill) notWillKill.Add(candidates[i]);
                }
                if (notWillKill.Count > 0 && notWillKill.Count < candidates.Count)
                {
                    candidates = notWillKill;
                    reason = "all_options_lethal_avoid_willkill";
                }
            }
            if (sameOptionRepeat >= 2 && lastChosenIndex >= 0 && lastChosenIndex < risk.Length
                && risk[lastChosenIndex] != EventOptionRisk.SafeExit && candidates.Count > 1
                && (allLethal || risk[lastChosenIndex] == EventOptionRisk.Lethal
                    || risk[lastChosenIndex] == EventOptionRisk.SelfHarm))
            {
                List<int> others = new List<int>();
                for (int i = 0; i < candidates.Count; i++)
                    if (candidates[i] != lastChosenIndex) others.Add(candidates[i]);
                if (others.Count > 0)
                {
                    candidates = others;
                    reason = (reason == "all_options_lethal" || reason == "all_options_lethal_avoid_willkill")
                        ? "all_options_lethal_rotate" : "anti_loop_rotate";
                }
            }

            // #5.139: exploration is now a small, *safe* nudge: only on a healthy HP bar, only onto
            // options that are neither lethal nor known self-harm, and never onto an option whose
            // situational prior says we clearly lose value. No more blind 15% suicide picks.
            bool exploreAllowed = exploreRoll && exploreIndex >= 0 && ctx.HpRatio >= 0.45;
            if (exploreAllowed)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i] != exploreIndex) continue;
                    int ei = exploreIndex;
                    if (risk[ei] == EventOptionRisk.Lethal || risk[ei] == EventOptionRisk.SelfHarm) break;
                    // #5.180: exploration must never be the thing that re-enters a repeat loop.
                    if (ei == lastChosenIndex && sameOptionRepeat >= 2) break;
                    if (prior[ei] < -5.0) break;
                    if (reason == "all_locked" || reason == "all_options_lethal")
                    {
                        // keep the structural reason, exploration still allowed
                    }
                    else
                    {
                        reason = hpBucket == "LOW" ? "explore_lowhp_blocked" : "explore";
                    }
                    if (reason != "explore_lowhp_blocked") return ei;
                    break;
                }
            }

            if (reason != "all_locked" && reason != "all_options_lethal"
                && reason != "all_options_lethal_rotate" && reason != "all_options_lethal_avoid_willkill"
                && reason != "anti_loop_rotate")
                reason = "situational_prior";
            return PickBestOption(options, candidates);
        }

        /// <summary>
        /// #5.139: blends the situational prior with the (fine -> mid -> semantic) learned EMA.
        /// Learned evidence can override the prior, but only after it has real samples; until then
        /// the hand-written prior drives the decision instead of the old flat "option 0".
        /// </summary>
        private static int PickBestOption(List<EventOptionProbe> options, List<int> candidates)
        {
            if (candidates == null || candidates.Count == 0) return 0;
            int best = candidates[0];
            double bestScore = double.MinValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                int idx = candidates[i];
                EventOptionProbe p = options[idx];
                double prior = p != null ? p.Prior : 0.0;
                double learned = p != null ? p.LearnedScore : 50.0;
                double bonus = (learned - 50.0) * 0.6;
                double sc = prior + bonus;
                if (sc > bestScore)
                {
                    bestScore = sc;
                    best = idx;
                }
            }
            return best;
        }

        /// <summary>Reads TextKey + Title.LocEntryKey off a live EventOption (reflection, fail-safe).</summary>
        private static string ReadEventOptionKey(object opt)
        {
            if (opt == null) return "";
            string textKey = "";
            try
            {
                PropertyInfo pText = AccessTools.Property(opt.GetType(), "TextKey");
                if (pText != null) textKey = pText.GetValue(opt, null) as string;
            }
            catch { }
            string locKey = "";
            try
            {
                PropertyInfo pTitle = AccessTools.Property(opt.GetType(), "Title");
                object title = pTitle != null ? pTitle.GetValue(opt, null) : null;
                if (title != null)
                {
                    PropertyInfo pLoc = AccessTools.Property(title.GetType(), "LocEntryKey");
                    if (pLoc != null) locKey = pLoc.GetValue(title, null) as string;
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(textKey)) return textKey;
            return locKey != null ? locKey : "";
        }

        /// <summary>Collects every readable loc key / label off an option (drives the semantic classifier).</summary>
        private static string ReadEventOptionText(object opt)
        {
            if (opt == null) return "";
            StringBuilder sb = new StringBuilder(96);
            try
            {
                PropertyInfo pText = AccessTools.Property(opt.GetType(), "TextKey");
                if (pText != null)
                {
                    string tk = pText.GetValue(opt, null) as string;
                    if (!string.IsNullOrEmpty(tk)) sb.Append(tk).Append(' ');
                }
            }
            catch { }
            for (int fi = 0; fi < 2; fi++)
            {
                try
                {
                    PropertyInfo pField = AccessTools.Property(opt.GetType(), fi == 0 ? "Title" : "Description");
                    object loc = pField != null ? pField.GetValue(opt, null) : null;
                    if (loc == null) continue;
                    PropertyInfo pLoc = AccessTools.Property(loc.GetType(), "LocEntryKey");
                    if (pLoc != null)
                    {
                        string lk = pLoc.GetValue(loc, null) as string;
                        if (!string.IsNullOrEmpty(lk)) sb.Append(lk).Append(' ');
                    }
                    sb.Append(loc.ToString()).Append(' ');
                }
                catch { }
            }
            return sb.ToString();
        }

        /// <summary>Evaluates EventOption.WillKillPlayer for every party member (true = picking it kills someone).</summary>
        private static bool EvaluateEventOptionWillKill(object opt, List<Player> party)
        {
            if (opt == null) return false;
            try
            {
                PropertyInfo pWk = AccessTools.Property(opt.GetType(), "WillKillPlayer");
                if (pWk == null) return false;
                Delegate d = pWk.GetValue(opt, null) as Delegate;
                if (d == null) return false;
                if (party == null || party.Count == 0) return false;
                for (int i = 0; i < party.Count; i++)
                {
                    Player pl = party[i];
                    if (pl == null) continue;
                    object r = d.DynamicInvoke(new object[] { pl });
                    if (r is bool && (bool)r) return true;
                }
            }
            catch { }
            return false;
        }

        // ------------------------------------------------------------------ #5.188 event guards

        private static double _eventSubScreenNextActionAt = 0.0;
        private static int _eventSubScreenCellCursor = 0;
        private static string _eventSubScreenLastNote = "";
        private static ulong _eventSubScreenInstanceId = 0;
        private static int _eventSubScreenClickCount = 0;
        // The biggest crystal sphere offers 6 divinations; 12 clicks is a hard ceiling that can
        // never legitimately be reached, and it stops a degenerate grid from being clicked forever.
        private const int MaxEventSubScreenClicks = 12;

        /// <summary>
        /// #5.188 Task 2: drives event sub-screens the AI never touches. Today that is
        /// EVENT.CRYSTAL_SPHERE: `CrystalSphere.PaymentPlan/UncoverFuture` await
        /// `CrystalSphereMinigame.PlayMinigame()`, which awaits a TaskCompletionSource that only
        /// completes when the divination budget is spent (`CellClicked`) or `ForceMinigameEnd()`
        /// runs. `ForceMinigameEnd` calls SetCanceled, which throws TaskCanceledException into the
        /// event's async chain and leaves the event unfinished forever, so the only faithful way
        /// out is to spend the divinations exactly like a player would and then press Proceed.
        /// </summary>
        private static bool TryHandleEventSubScreen(double now, EventModel localEv)
        {
            // Scene-tree access needs a live engine; the offline unit host has none.
            if (!HeadlessClimbRuntime.EngineLive) return false;
            try
            {
                var screen = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen>();
                if (screen == null || !GodotObject.IsInstanceValid(screen)) return false;

                // Any sub-screen being open means the option list we see is stale: never submit
                // another option while we are on it.
                if (now < _eventSubScreenNextActionAt) return true;
                _eventSubScreenNextActionAt = now + 0.5;

                Type screenType = typeof(MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen);
                object minigame = null;
                FieldInfo fEntity = AccessTools.Field(screenType, "_entity");
                if (fEntity != null) minigame = fEntity.GetValue(screen);
                if (minigame == null)
                {
                    NoteEventSubScreen("crystal-sphere-no-entity");
                    return true;
                }

                Type mgType = minigame.GetType();
                int remaining = 0;
                PropertyInfo pDiv = AccessTools.Property(mgType, "DivinationCount");
                if (pDiv != null)
                {
                    try { remaining = Convert.ToInt32(pDiv.GetValue(minigame, null)); } catch { }
                }
                // A finished minigame may still report divinations left (all items revealed early);
                // clicking then would SetResult on a completed source, so it counts as done.
                bool mgFinished = false;
                PropertyInfo pFin = AccessTools.Property(mgType, "IsFinished");
                if (pFin != null)
                {
                    try { mgFinished = (bool)pFin.GetValue(minigame, null); } catch { }
                }
                ulong screenId = screen.GetInstanceId();
                if (screenId != _eventSubScreenInstanceId)
                {
                    _eventSubScreenInstanceId = screenId;
                    _eventSubScreenClickCount = 0;
                }
                if (remaining > 0 && !mgFinished && _eventSubScreenClickCount < MaxEventSubScreenClicks)
                {
                    Array cells = AccessTools.Field(mgType, "cells") != null
                        ? AccessTools.Field(mgType, "cells").GetValue(minigame) as Array : null;
                    if (cells != null)
                    {
                        Type cellType = null;
                        try { cellType = cells.GetType().GetElementType(); } catch { }
                        int x0 = cells.GetLowerBound(0), x1 = cells.GetUpperBound(0);
                        int y0 = cells.GetLowerBound(1), y1 = cells.GetUpperBound(1);
                        int w = x1 - x0 + 1, h = y1 - y0 + 1;
                        int total = Math.Max(1, w * h);
                        int pick = ((_eventSubScreenCellCursor % total) + total) % total;
                        _eventSubScreenCellCursor = pick + 1;
                        object cell = cells.GetValue(x0 + (pick % w), y0 + (pick / w));
                        MethodInfo mClick = cellType != null ? AccessTools.Method(mgType, "CellClicked", new Type[] { cellType }) : null;
                        if (mClick != null && cell != null)
                        {
                            _eventSubScreenClickCount++;
                            NoteEventSubScreen("crystal-sphere-click remaining=" + remaining
                                + " n=" + _eventSubScreenClickCount);
                            object t = mClick.Invoke(minigame, new object[] { cell });
                            // Fire-and-forget: the returned Task reveals the cell and, on the last
                            // divination, completes the minigame. Throttled above, so no pile-up.
                            if (t is Task) { }
                        }
                        else
                        {
                            NoteEventSubScreen("crystal-sphere-no-cellclick");
                        }
                    }
                    return true;
                }

                // Divinations spent: PlayMinigame has completed -> CompleteMinigame grants the
                // revealed rewards and the event calls SetEventFinished. Only then may Proceed run.
                if (localEv != null && localEv.IsFinished)
                {
                    MethodInfo mProceed = AccessTools.Method(screenType, "OnProceedButtonPressed", new Type[] { typeof(NButton) });
                    if (mProceed != null)
                    {
                        NoteEventSubScreen("crystal-sphere-proceed");
                        _eventSubScreenNextActionAt = now + 1.0;
                        try { mProceed.Invoke(screen, new object[] { null }); } catch (Exception exP) { LogInfo("[AiTeammate][AutoClimb] crystal-sphere proceed failed: " + exP.Message); }
                    }
                }
                else
                {
                    NoteEventSubScreen("crystal-sphere-await-finish");
                }
                return true;
            }
            catch (Exception ex)
            {
                NoteEventSubScreen("crystal-sphere-error:" + ex.GetType().Name);
                return false;
            }
        }

        private static void NoteEventSubScreen(string note)
        {
            if (string.Equals(_eventSubScreenLastNote, note, StringComparison.Ordinal)) return;
            _eventSubScreenLastNote = note;
            LogInfo("[AiTeammate][AutoClimb] event-sub-screen " + note);
        }

        private static readonly EventLoopGuardState _eventLoopGuard = new EventLoopGuardState();

        private static string ReadEventDescriptionText(EventModel localEv)
        {
            try
            {
                if (localEv == null) return "";
                PropertyInfo pDesc = AccessTools.Property(localEv.GetType(), "Description");
                object d = pDesc != null ? pDesc.GetValue(localEv, null) : null;
                if (d == null) return "";
                MethodInfo mFmt = AccessTools.Method(d.GetType(), "GetFormattedText", Type.EmptyTypes);
                return mFmt != null ? (Convert.ToString(mFmt.Invoke(d, null)) ?? "") : (d.ToString() ?? "");
            }
            catch { return ""; }
        }

        private static int ChooseMacroEventOptionIndex(EventModel localEv, int floor)
        {
            int count = (localEv != null && localEv.CurrentOptions != null) ? localEv.CurrentOptions.Count : 0;
            if (count <= 0) return 0;
            string evId = (localEv.Id != null && !string.IsNullOrEmpty(localEv.Id.Entry)) ? localEv.Id.Entry : localEv.GetType().Name;
            List<int> validIndices = new List<int>();
            List<string> candidateList = new List<string>();
            List<Player> party = new List<Player>();
            int p1Hp = -1;
            int p1MaxHp = 1;
            double minTeamHpRatio = 1.0;
            try
            {
                RunState evRs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (evRs != null && evRs.Players != null)
                {
                    for (int pi = 0; pi < evRs.Players.Count; pi++)
                    {
                        Player pl = evRs.Players[pi];
                        if (pl == null || pl.Creature == null) continue;
                        party.Add(pl);
                        int mx = Math.Max(1, pl.Creature.MaxHp);
                        double r = (double)pl.Creature.CurrentHp / mx;
                        if (r < minTeamHpRatio) minTeamHpRatio = r;
                        if (pi == 0)
                        {
                            p1Hp = pl.Creature.CurrentHp;
                            p1MaxHp = mx;
                        }
                    }
                }
            }
            catch { }

            var evCtx = new EventOptionContext();
            evCtx.CurrentHp = p1Hp > 0 ? p1Hp : 1;
            evCtx.MaxHp = Math.Max(1, p1MaxHp);
            evCtx.HpRatio = (double)evCtx.CurrentHp / evCtx.MaxHp;
            evCtx.MinTeamHpRatio = minTeamHpRatio;
            try
            {
                RunState ctxRs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                Player ctxP1 = (ctxRs != null && ctxRs.Players != null && ctxRs.Players.Count > 0) ? ctxRs.Players[0] : null;
                if (ctxP1 != null)
                {
                    evCtx.Gold = ctxP1.Gold;
                    if (ctxP1.Deck != null && ctxP1.Deck.Cards != null)
                    {
                        for (int ci = 0; ci < ctxP1.Deck.Cards.Count; ci++)
                        {
                            var cm = ctxP1.Deck.Cards[ci];
                            if (cm == null || cm.Id == null) continue;
                            string cid = cm.Id.Entry != null ? cm.Id.Entry.ToUpperInvariant() : "";
                            if (cm.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse) evCtx.CurseCount++;
                            if (cid.Contains("STRIKE") || cid.Contains("DEFEND")) evCtx.BasicCardCount++;
                            if (cm.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack ||
                                cm.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power)
                            {
                                try
                                {
                                    if (cm.IsUpgradable && !cm.IsUpgraded) evCtx.UnupgradedKeyCount++;
                                }
                                catch { }
                            }
                        }
                    }
                }
            }
            catch { }

            RunState liveRs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            Player liveP1 = (liveRs != null && liveRs.Players != null && liveRs.Players.Count > 0)
                ? liveRs.Players[0] : null;

            if (localEv != null)
            {
                evCtx.EventTypeName = localEv.GetType().Name;
                evCtx.SemanticContext = EventRuntimeExtractor.FromLive(liveP1, liveRs, localEv, null);
                evCtx.UseEventSemantics = true;
            }

            List<EventOptionProbe> probes = new List<EventOptionProbe>();
            for (int i = 0; i < count; i++)
            {
                object opt = localEv.CurrentOptions[i];
                bool locked = false;
                bool proceed = false;
                if (opt != null)
                {
                    try
                    {
                        PropertyInfo pLock = AccessTools.Property(opt.GetType(), "IsLocked");
                        if (pLock != null && pLock.PropertyType == typeof(bool))
                        {
                            locked = (bool)pLock.GetValue(opt, null);
                        }
                    }
                    catch { }
                    try
                    {
                        PropertyInfo pProc = AccessTools.Property(opt.GetType(), "IsProceed");
                        if (pProc != null && pProc.PropertyType == typeof(bool))
                        {
                            proceed = (bool)pProc.GetValue(opt, null);
                        }
                    }
                    catch { }
                }
                var probe = new EventOptionProbe();
                probe.Key = evId + ":" + i;
                probe.EntryKey = ReadEventOptionKey(opt);
                probe.Text = ReadEventOptionText(opt);
                probe.Locked = locked;
                probe.Proceed = proceed;
                probe.WillKill = EvaluateEventOptionWillKill(opt, party);
                // #5.180 Task 1.2: build ONE context per option (FromLive re-applies ApplyOption to
                // a fresh Neutral snapshot), then force WillKill in so OVERCOME can never inherit
                // HOLD_ON_LOOP's lethality and vice-versa.
                try
                {
                    EventOption eo = opt as EventOption;
                    if (eo != null && liveP1 != null)
                    {
                        probe.SemanticCtx = EventRuntimeExtractor.FromLive(liveP1, liveRs, localEv, eo);
                        if (probe.WillKill) probe.SemanticCtx.WillKillPlayer = true;
                        if (probe.SemanticCtx != null
                            && string.IsNullOrEmpty(probe.SemanticCtx.OptionTitle)
                            && string.IsNullOrEmpty(probe.SemanticCtx.OptionDescription)
                            && !string.IsNullOrEmpty(probe.Text))
                        {
                            probe.SemanticCtx.OptionDescription = probe.Text;
                        }
                    }
                }
                catch { }
                probe.Semantic = ClassifyEventSemantic(probe.EntryKey, probe.Text);
                probe.HpBucket = EventHpBucket(evCtx.HpRatio);
                probe.OptionTag = EventSemanticTag(probe.Semantic);
                probe.LearnedScore = LearnedValueStore.GetEventOptionScore(evId, i, probe.HpBucket, probe.OptionTag);
                probes.Add(probe);
                if (!locked)
                {
                    validIndices.Add(i);
                    candidateList.Add("EV:" + evId + ":" + i);
                }
            }
            if (validIndices.Count == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    validIndices.Add(i);
                    candidateList.Add("EV:" + evId + ":" + i);
                }
            }

            // #5.139: exploration rolled only on a healthy bar and only over safe options (5%).
            bool exploreRoll = validIndices.Count > 1 && evCtx.HpRatio >= 0.45 && _duoRng.NextDouble() < 0.05;
            int exploreIdx = exploreRoll ? validIndices[_duoRng.Next(validIndices.Count)] : -1;
            int repeatCount = (string.Equals(_lastEventChoiceEvId, evId, StringComparison.Ordinal) && _lastEventChoiceIdx >= 0)
                ? _lastEventChoiceRepeat : 0;
            string decisionReason;
            int chosenIdx = -1;
            MacroDecisionResult adAncientRes = null;
            bool isAncientEv = localEv != null && (localEv is AncientEventModel || localEv.GetType().Name.Contains("Ancient"));
            bool bypassP1ToSafeModFallback = localEv != null
                && !isAncientEv
                && ModTextSemanticScorer.IsThirdPartyModEntity(localEv)
                && FlowCoordinator.UnknownModEventSafeFallback;
            if (!bypassP1ToSafeModFallback && AlphaDefectMacroEngine.IsActiveForPlayer(liveP1) && localEv != null && localEv.CurrentOptions != null
                && (isAncientEv || AlphaDefectSessionManager.IsEventCanaryEnabled()))
            {
                try
                {
                    if (isAncientEv)
                    {
                        List<int> nonLethalValid = new List<int>();
                        for (int vi = 0; vi < validIndices.Count; vi++)
                        {
                            int idxV = validIndices[vi];
                            if (idxV >= 0 && idxV < probes.Count && !probes[idxV].WillKill) nonLethalValid.Add(idxV);
                        }
                        if (nonLethalValid.Count == 0) nonLethalValid.AddRange(validIndices);
                        adAncientRes = AlphaDefectMacroEngine.EvaluateAncientEventRelic(
                            liveP1, liveRs, localEv, localEv.CurrentOptions, nonLethalValid);
                    }
                    else
                    {
                        adAncientRes = AlphaDefectMacroEngine.EvaluateEvent(
                            liveP1, liveRs, localEv, localEv.CurrentOptions);
                    }
                    if (adAncientRes != null && adAncientRes.Success && adAncientRes.ChosenIndex >= 0 && adAncientRes.ChosenIndex < count
                        && (adAncientRes.ChosenIndex >= probes.Count || !probes[adAncientRes.ChosenIndex].WillKill))
                    {
                        chosenIdx = adAncientRes.ChosenIndex;
                        decisionReason = "alphadefect_onnx";
                    }
                    else
                    {
                        if (adAncientRes != null && !adAncientRes.Success && !string.IsNullOrEmpty(adAncientRes.FallbackReason))
                        {
                            HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-event fallback reason=" + adAncientRes.FallbackReason);
                        }
                        adAncientRes = null;
                        chosenIdx = DecideEventOptionIndex(evId, probes, evCtx,
                            exploreRoll, exploreIdx, _lastEventChoiceIdx, repeatCount, out decisionReason);
                    }
                }
                catch (Exception exAdAnc1)
                {
                    HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-event evaluate fallback: " + exAdAnc1.GetType().Name + ": " + exAdAnc1.Message);
                    adAncientRes = null;
                    chosenIdx = DecideEventOptionIndex(evId, probes, evCtx,
                        exploreRoll, exploreIdx, _lastEventChoiceIdx, repeatCount, out decisionReason);
                }
            }
            else
            {
                chosenIdx = DecideEventOptionIndex(evId, probes, evCtx,
                    exploreRoll, exploreIdx, _lastEventChoiceIdx, repeatCount, out decisionReason);
            }

            // #5.188 Task 2: state-based anti-loop, delegated to the testable pure policy.
            var loopKeys = new List<string>(probes.Count);
            var loopProceed = new List<bool>(probes.Count);
            var loopLethal = new List<bool>(probes.Count);
            for (int i = 0; i < probes.Count; i++)
            {
                loopKeys.Add(probes[i].EntryKey);
                loopProceed.Add(probes[i].Proceed);
                loopLethal.Add(probes[i].WillKill);
            }
            string loopFp = EventLoopGuard.Fingerprint(floor, evId, loopKeys, ReadEventDescriptionText(localEv));
            string loopReason;
            bool loopBlacklistedNow;
            int loopFinal = EventLoopGuard.Resolve(_eventLoopGuard, loopFp, chosenIdx, validIndices,
                loopProceed, loopLethal, out loopReason, out loopBlacklistedNow);
            if (loopFinal != chosenIdx)
            {
                LogInfo(string.Format("[AiTeammate][AutoClimb] EventRoom loop-guard {0} -> {1} (ev={2} floor={3} repeats={4} blacklist=[{5}])",
                    chosenIdx, loopFinal, evId, floor, _eventLoopGuard.RepeatCount,
                    string.Join(",", new List<int>(_eventLoopGuard.Blacklist).ConvertAll(v => v.ToString()).ToArray())));
                chosenIdx = loopFinal;
                decisionReason = loopReason ?? "state_no_progress_rotate";
            }
            else if (loopBlacklistedNow)
            {
                LogInfo(string.Format("[AiTeammate][AutoClimb] EventRoom option {0} made no progress {1}x -> blacklisted (ev={2} floor={3})",
                    chosenIdx, EventLoopGuard.BlacklistAfterRepeats, evId, floor));
            }

            if (decisionReason == "critical_hp_safe_exit" || decisionReason == "critical_hp_avoid_selfharm"
                || decisionReason == "critical_hp_forced_selfharm" || decisionReason == "repeat_selfharm_guard"
                || decisionReason == "repeat_selfharm_guard_avoid_selfharm" || decisionReason == "repeat_selfharm_forced"
                || decisionReason == "all_options_lethal" || decisionReason == "all_options_lethal_rotate"
                || decisionReason == "all_options_lethal_avoid_willkill" || decisionReason == "anti_loop_rotate")
            {
                string chosenKey = (chosenIdx >= 0 && chosenIdx < probes.Count) ? probes[chosenIdx].EntryKey : "";
                string semNote = (chosenIdx >= 0 && chosenIdx < probes.Count && probes[chosenIdx].HasSemanticEval)
                    ? (" sem=" + probes[chosenIdx].SemanticScore.ToString("F1") + " (" + probes[chosenIdx].SemanticSummary + ")") : "";
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][AutoClimb] Event safety exit ev={0} chosen={1} key={2} reason={3} hp={4}/{5} teamMinRatio={6:F2} repeat={7}{8}",
                    evId, chosenIdx, chosenKey, decisionReason, p1Hp, p1MaxHp, minTeamHpRatio, repeatCount, semNote));
            }

            if (string.Equals(_lastEventChoiceEvId, evId, StringComparison.Ordinal) && _lastEventChoiceIdx == chosenIdx)
            {
                _lastEventChoiceRepeat = _lastEventChoiceRepeat + 1;
            }
            else
            {
                _lastEventChoiceRepeat = 1;
            }
            _lastEventChoiceEvId = evId;
            _lastEventChoiceIdx = chosenIdx;

            // #5.139: canonical event key = EV:{EVENT_ID}:{OPT_IDX}. The old bare "<evId>:<idx>" form is
            // kept in the trace candidates as a fallback so older trainers still resolve something,
            // but the chosen key always carries the event name + option index (+ semantic / HP bucket
            // in the extra fields) so nothing can collapse into the old "EVENT:0/1/2" junk bucket.
            string evChoiceKey = "EV:" + evId + ":" + chosenIdx;
            string chosenTag = (chosenIdx >= 0 && chosenIdx < probes.Count) ? probes[chosenIdx].OptionTag : "UNKNOWN";
            LearnedValueStore.RecordRunMacroDecision("event", evChoiceKey, floor);
            string evExtra = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "\"ev_id\":\"{0}\",\"ev_idx\":{1},\"ev_sem\":\"{2}\",\"hp_bucket\":\"{3}\",\"ev_gold\":{4},\"ev_curses\":{5}",
                evId, chosenIdx, chosenTag, EventHpBucket(evCtx.HpRatio), evCtx.Gold, evCtx.CurseCount);
            string p1EvSource = (adAncientRes != null && adAncientRes.Success) ? "alphadefect_onnx" : "situational_prior";
            if (adAncientRes != null && adAncientRes.Success)
            {
                string adEvAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAncientRes, liveP1);
                if (!string.IsNullOrEmpty(adEvAttr)) evExtra += "," + adEvAttr.Trim('{', '}');
            }
            MacroTraceRecorder.RecordDecision("P1", "event_choice", candidateList, evChoiceKey, p1EvSource, evExtra);
            try
            {
                object chosenOpt = (chosenIdx >= 0 && chosenIdx < count) ? localEv.CurrentOptions[chosenIdx] : null;
                if (chosenOpt != null)
                {
                    PropertyInfo pOptRelic = AccessTools.Property(chosenOpt.GetType(), "Relic");
                    RelicModel optRelic = pOptRelic != null ? pOptRelic.GetValue(chosenOpt, null) as RelicModel : null;
                    if (optRelic != null && optRelic.Id != null)
                    {
                        string relEntry = optRelic.Id.Entry;
                        string ancAttrExtra = null;
                        string ancRelSource = (adAncientRes != null && adAncientRes.Success) ? "alphadefect_onnx" : "ancient_event";
                        List<string> ancRelCandIds = new List<string>();
                        for (int oi = 0; oi < count; oi++)
                        {
                            object oiObj = localEv.CurrentOptions[oi];
                            RelicModel oiRel = (oiObj != null && pOptRelic != null) ? pOptRelic.GetValue(oiObj, null) as RelicModel : null;
                            if (oiRel != null && oiRel.Id != null) ancRelCandIds.Add("relic:" + oiRel.Id.Entry);
                        }
                        if (ancRelCandIds.Count == 0) ancRelCandIds.Add("relic:" + relEntry);
                        if (adAncientRes != null && adAncientRes.Success)
                        {
                            ancAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAncientRes, liveP1);
                        }
                        else
                        {
                            try
                            {
                                List<RelicModel> ancRelics = new List<RelicModel>();
                                int optRelListIdx = -1;
                                for (int oi = 0; oi < count; oi++)
                                {
                                    object oiObj = localEv.CurrentOptions[oi];
                                    RelicModel oiRel = (oiObj != null && pOptRelic != null) ? pOptRelic.GetValue(oiObj, null) as RelicModel : null;
                                    if (oiRel != null)
                                    {
                                        if (oi == chosenIdx) optRelListIdx = ancRelics.Count;
                                        ancRelics.Add(oiRel);
                                    }
                                }
                                double[] aStatic, aCentered, aDs, aCa;
                                RelicSemanticRegistry.ScoreRelicScreenCandidates(
                                    ancRelics, liveP1, liveRs, "ancient", false,
                                    out aStatic, out aCentered, out aDs, out aCa);
                                int p1EvDeckSz = (liveP1 != null && liveP1.Deck != null && liveP1.Deck.Cards != null) ? liveP1.Deck.Cards.Count : 0;
                                if (optRelListIdx >= 0 && optRelListIdx < aCentered.Length)
                                {
                                    ancAttrExtra = MacroTraceRecorder.BuildAttributionFieldsJson(
                                        aStatic[optRelListIdx], aCentered[optRelListIdx], aDs[optRelListIdx], aCa[optRelListIdx], p1EvDeckSz);
                                }
                            }
                            catch { }
                        }
                        LearnedValueStore.RecordRunMacroDecision("relic", relEntry, floor);
                        MacroTraceRecorder.RecordDecision("P1", "relic_choice", ancRelCandIds, "relic:" + relEntry, ancRelSource, ancAttrExtra);
                    }
                }
            }
            catch { }
            return chosenIdx;
        }

        public static MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory ResolveP1MerchantInventory(RunState rs, MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantRoom merchRoom)
        {
            try
            {
                if (rs != null && rs.CurrentRoom != null)
                {
                    PropertyInfo pRoomInv = AccessTools.Property(rs.CurrentRoom.GetType(), "Inventory");
                    if (pRoomInv != null)
                    {
                        var direct = pRoomInv.GetValue(rs.CurrentRoom, null) as MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory;
                        if (direct != null) return direct;
                    }
                }
                if (merchRoom != null && merchRoom.Inventory != null)
                {
                    return merchRoom.Inventory.Inventory;
                }
            }
            catch { }
            return null;
        }

        public static CardModel ExtractMerchantCardModel(object entry)
        {
            if (entry == null) return null;
            var mce = entry as MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardEntry;
            if (mce != null)
            {
                return mce.CreationResult != null ? mce.CreationResult.Card : null;
            }
            PropertyInfo pCard = AccessTools.Property(entry.GetType(), "Card") ?? AccessTools.Property(entry.GetType(), "CardModel");
            return pCard != null ? pCard.GetValue(entry, null) as CardModel : null;
        }

        private static bool PlayerOwnsRelic(Player p, string relicId)
        {
            if (p == null || string.IsNullOrEmpty(relicId) || p.Relics == null) return false;
            for (int i = 0; i < p.Relics.Count; i++)
            {
                var r = p.Relics[i];
                if (r != null && r.Id != null && string.Equals(r.Id.Entry, relicId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryAutoShopP1Once(RunState rs, object merchRoomUi, MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory inv, Player p1)
        {
            if (rs == null || p1 == null || inv == null) return false;
            try
            {
                int gold = p1.Gold;
                int strikeOrCurseCount = 0;
                bool hasCurse = false;
                if (p1.Deck != null && p1.Deck.Cards != null)
                {
                    foreach (CardModel dc in p1.Deck.Cards)
                    {
                        if (dc == null) continue;
                        if (dc.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse) { hasCurse = true; strikeOrCurseCount += 4; continue; }
                        string cid = dc.Id != null ? dc.Id.Entry : "";
                        if (cid.StartsWith("STRIKE_", StringComparison.OrdinalIgnoreCase)) strikeOrCurseCount++;
                    }
                }

                object bestEntry = null;
                string bestName = "none";
                double bestScore = -1.0;
                int candCount = 0;
                string topCandName = "none";
                double topCandScore = -1.0;
                _p1LastShopSource = "macro_rl";

                if (AlphaDefectSessionManager.IsShopCanaryEnabled() && AlphaDefectMacroEngine.IsActiveForPlayer(p1))
                {
                    try
                    {
                        List<AlphaDefectMacroObs.ShopOfferItem> adOffers = AlphaDefectMacroEngine.CollectShopOffersFromInventory(inv, p1);
                        MacroDecisionResult adShop = AlphaDefectMacroEngine.EvaluateShop(p1, rs, adOffers);
                        if (adShop.Success)
                        {
                            string adAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adShop, p1);
                            List<string> cNames = AlphaDefectMacroEngine.BuildShopCandidateLabels(adOffers, p1);
                            if (adShop.IsSkip || adShop.ChosenIndex < 0 || adShop.ChosenIndex >= adOffers.Count)
                            {
                                MacroTraceRecorder.RecordDecision("P1", "shop_purchase", cNames, "LEAVE", "alphadefect_onnx", adAttr);
                                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "[AiTeammate][AutoClimb] Shop P1 AlphaDefect LEAVE (gold={0}, logit={1:F2})",
                                    gold, adShop.ChosenLogit));
                                return false;
                            }
                            AlphaDefectMacroObs.ShopOfferItem pickedItem = adOffers[adShop.ChosenIndex];
                            var adRelicEntry = pickedItem != null ? pickedItem.EntryObject as MegaCrit.Sts2.Core.Entities.Merchant.MerchantRelicEntry : null;
                            if (adRelicEntry != null && (!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(adRelicEntry.Model) || RelicSemanticRegistry.IsVetoedForCoopActor(adRelicEntry.Model, p1, rs, "shop")))
                            {
                                BattleTraceRecorder.SafePrint("[AiTeammate][AutoClimb] Shop P1 AlphaDefect blocked unsafe/vetoed relic id=" + ((adRelicEntry.Model != null && adRelicEntry.Model.Id != null) ? adRelicEntry.Model.Id.ToString() : "null"));
                                return false;
                            }
                            bestEntry = pickedItem.EntryObject;
                            bestName = pickedItem.Label;
                            bestScore = adShop.ChosenLogit;
                            _p1LastShopSource = "alphadefect_onnx";
                            _p1LastShopAttrExtra = adAttr;
                            _p1LastShopCandidates = cNames.ToArray();
                            if (bestEntry != null)
                            {
                                Task<bool> adPurchaseTask = StartShopEntryPurchase(bestEntry, inv, p1);
                                if (adPurchaseTask != null)
                                {
                                    ShopPurchaseStart adStart = BeginP1ShopPurchase(adPurchaseTask, bestName, rs.TotalFloor, bestScore, (long)Time.GetTicksMsec());
                                    if (adStart == ShopPurchaseStart.CompletedSync)
                                    {
                                        RecordShopP1PurchaseSettled(bestName, rs.TotalFloor, bestScore, p1, false);
                                        return true;
                                    }
                                    if (adStart == ShopPurchaseStart.PendingAsync)
                                    {
                                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                            "[AiTeammate][AutoClimb] Shop P1 AlphaDefect purchase pending async name={0} logit={1:F2} floor={2}",
                                            bestName, bestScore, rs.TotalFloor));
                                        return true;
                                    }
                                    LogInfo("[AiTeammate][AutoClimb] Shop P1 AlphaDefect purchase returned false for " + bestName);
                                    return false;
                                }
                            }
                        }
                    }
                    catch (Exception exAdShopP1)
                    {
                        HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-shop evaluate fallback: " + exAdShopP1.GetType().Name + ": " + exAdShopP1.Message);
                    }
                }

                // Check CardRemovalEntry dynamically with unified DeckDietPolicy5_192 + MacroDeepSets5_198
                var remEntry = inv.CardRemovalEntry;
                if (remEntry != null && !remEntry.Used && remEntry.IsStocked && remEntry.Cost <= gold)
                {
                    candCount++;
                    int deckSz = (p1.Deck != null && p1.Deck.Cards != null) ? p1.Deck.Cards.Count : 0;
                    int basicCnt = (p1.Deck != null && p1.Deck.Cards != null) ? DeckDietPolicy5_192.CountBasicCards(p1.Deck.Cards) : 0;
                    string p1ClassName = DeckDietPolicy5_192.ClassNameOf(p1);
                    CardModel p1BestRemCard = null;
                    double p1BestRemUrg = 0.0;
                    if (p1.Deck != null && p1.Deck.Cards != null)
                    {
                        foreach (CardModel dc in p1.Deck.Cards)
                        {
                            if (dc == null) continue;
                            double urg = DeckDietPolicy5_192.RemovalUrgency(dc, p1.Deck.Cards, p1ClassName);
                            if (urg > 0.0) urg += MacroDeepSets5_198.ScoreRemovalMarginalResidual(dc, p1, rs) * 0.15;
                            if (urg > p1BestRemUrg) { p1BestRemUrg = urg; p1BestRemCard = dc; }
                        }
                    }
                    double rDs = (p1BestRemCard != null && p1BestRemUrg > 0.0) ? MacroDeepSets5_198.ScoreRemovalMarginalResidual(p1BestRemCard, p1, rs) : 0.0;
                    double removalScore = DeckDietPolicy5_192.NativeRemovalScore(deckSz, p1BestRemUrg, basicCnt)
                        + LearnedValueStore.GetShopRemovalBonus(deckSz) * 2.0
                        + rDs;
                    if (removalScore > topCandScore) { topCandScore = removalScore; topCandName = "remove_card"; }
                    if (p1BestRemCard != null && p1BestRemUrg > 0.0 && removalScore >= 58.0 && removalScore > bestScore)
                    {
                        bestScore = removalScore;
                        bestEntry = remEntry;
                        bestName = "remove_card";
                        FlowCoordinator.LastShopRemovalTargetCardId = p1BestRemCard.Id != null ? p1BestRemCard.Id.ToString() : null;
                    }
                }

                // Check CharacterCardEntries & ColorlessCardEntries (MerchantCardEntry.CreationResult.Card)
                List<MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardEntry> p1ShopCardEntries = new List<MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardEntry>();
                List<CardModel> p1ShopCardModels = new List<CardModel>();
                var cardLists = new IReadOnlyList<MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardEntry>[] { inv.CharacterCardEntries, inv.ColorlessCardEntries };
                for (int cl = 0; cl < cardLists.Length; cl++)
                {
                    var list = cardLists[cl];
                    if (list == null) continue;
                    for (int ci = 0; ci < list.Count; ci++)
                    {
                        var entry = list[ci];
                        if (entry == null || !IsShopEntryAffordableAndStocked(entry, gold)) continue;
                        CardModel cm = ExtractMerchantCardModel(entry);
                        if (cm == null || cm.Id == null) continue;
                        p1ShopCardEntries.Add(entry);
                        p1ShopCardModels.Add(cm);
                    }
                }
                double[] p1CStatic, p1CCentered, p1CDs, p1CCa;
                double[] p1CTotals = DeckSynergyEvaluator.ScoreCardScreenCandidates(
                    p1ShopCardModels, p1, rs, true,
                    out p1CStatic, out p1CCentered, out p1CDs, out p1CCa);
                string p1ChosenShopAttr = null;
                int p1DeckSzAttr = (p1.Deck != null && p1.Deck.Cards != null) ? p1.Deck.Cards.Count : 0;
                double p1ShopCardMin = DeckSynergyEvaluator.ShopCardMinThreshold();
                for (int ci = 0; ci < p1ShopCardEntries.Count; ci++)
                {
                    var entry = p1ShopCardEntries[ci];
                    CardModel cm = p1ShopCardModels[ci];
                    candCount++;
                    string itemName = "card:" + cm.Id.Entry;
                    double sc = p1CTotals[ci];
                    double dummyShopThresh;
                    bool skipShopCard = DeckSynergyEvaluator.ShouldSkipCardReward(p1, rs, sc, out dummyShopThresh);
                    if (sc > topCandScore) { topCandScore = sc; topCandName = itemName; }
                    if (!skipShopCard && sc >= p1ShopCardMin && sc > bestScore)
                    {
                        bestScore = sc;
                        bestEntry = entry;
                        bestName = itemName;
                        p1ChosenShopAttr = MacroTraceRecorder.BuildAttributionFieldsJson(
                            p1CStatic[ci], p1CCentered[ci], p1CDs[ci], p1CCa[ci], p1DeckSzAttr);
                    }
                }

                // Check RelicEntries
                if (inv.RelicEntries != null)
                {
                    List<MegaCrit.Sts2.Core.Entities.Merchant.MerchantRelicEntry> p1ShopRelEntries = new List<MegaCrit.Sts2.Core.Entities.Merchant.MerchantRelicEntry>();
                    List<RelicModel> p1ShopRelModels = new List<RelicModel>();
                    for (int ri = 0; ri < inv.RelicEntries.Count; ri++)
                    {
                        var entry = inv.RelicEntries[ri];
                        if (entry == null || !IsShopEntryAffordableAndStocked(entry, gold)) continue;
                        RelicModel rm = entry.Model;
                        if (rm == null || rm.Id == null) continue;
                        if (!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(rm))
                        {
                            LogInfo("[AiTeammate][AutoClimb] Shop P1 skip unsafe-shop-relic id=" + rm.Id);
                            continue;
                        }
                        if (RelicSemanticRegistry.IsVetoedForCoopActor(rm, p1, FlowCoordinator.GetRunState(), "shop"))
                        {
                            BattleTraceRecorder.SafePrint("[AiTeammate][AutoClimb] Shop P1 skip coop-vetoed-relic id=" + rm.Id);
                            continue;
                        }
                        string relId = rm.Id.Entry;
                        if (PlayerOwnsRelic(p1, relId)) continue;
                        p1ShopRelEntries.Add(entry);
                        p1ShopRelModels.Add(rm);
                    }
                    double[] p1RStatic, p1RCentered, p1RDs, p1RCa;
                    double[] p1RDrafts = RelicSemanticRegistry.ScoreRelicScreenCandidates(
                        p1ShopRelModels, p1, FlowCoordinator.GetRunState(), "shop", true,
                        out p1RStatic, out p1RCentered, out p1RDs, out p1RCa);
                    for (int ri = 0; ri < p1ShopRelEntries.Count; ri++)
                    {
                        var entry = p1ShopRelEntries[ri];
                        RelicModel rm = p1ShopRelModels[ri];
                        candCount++;
                        string itemName = "relic:" + rm.Id.Entry;
                        double sc = 40.0 + p1RDrafts[ri] * 0.45;
                        if (sc > topCandScore) { topCandScore = sc; topCandName = itemName; }
                        if (sc >= 60.0 && sc > bestScore)
                        {
                            bestScore = sc;
                            bestEntry = entry;
                            bestName = itemName;
                            p1ChosenShopAttr = MacroTraceRecorder.BuildAttributionFieldsJson(
                                p1RStatic[ri], p1RCentered[ri], p1RDs[ri], p1RCa[ri], p1DeckSzAttr);
                        }
                    }
                }

                // Check PotionEntries when P1 has an open potion slot
                if (p1.HasOpenPotionSlots && inv.PotionEntries != null)
                {
                    for (int pi = 0; pi < inv.PotionEntries.Count; pi++)
                    {
                        var entry = inv.PotionEntries[pi];
                        if (entry == null || !IsShopEntryAffordableAndStocked(entry, gold)) continue;
                        PotionModel pot = entry.Model;
                        if (pot == null || pot.Id == null) continue;
                        string pid = pot.Id.Entry;
                        if (pid.IndexOf("FOUL_POTION", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        candCount++;
                        string itemName = "potion:" + pid;
                        double sc = FlowCoordinator.EvaluateShopPotionScore(pot);
                        if (sc > topCandScore) { topCandScore = sc; topCandName = itemName; }
                        if (sc >= 56.0 && sc > bestScore)
                        {
                            bestScore = sc;
                            bestEntry = entry;
                            bestName = itemName;
                        }
                    }
                }

                string skipReason = bestEntry != null ? "none" : (candCount == 0 ? "no_affordable_stocked_items" : "below_threshold");
                LogInfo(string.Format("[AiTeammate][AutoClimb] Shop P1 scan gold={0} candidates={1} best={2}({3:F1}) skip={4}",
                    gold, candCount, topCandName, topCandScore, skipReason));

                if (bestEntry != null)
                {
                    _p1LastShopAttrExtra = p1ChosenShopAttr;
                    // #5.137: start the purchase but never await it inline. Removal (MerchantCardRemovalEntry)
                    // opens NDeckCardSelectScreen and only completes once the overlay tick confirms it.
                    Task<bool> purchaseTask = StartShopEntryPurchase(bestEntry, inv, p1);
                    if (purchaseTask != null)
                    {
                        ShopPurchaseStart shopStart = BeginP1ShopPurchase(purchaseTask, bestName, rs.TotalFloor, bestScore, (long)Time.GetTicksMsec());
                        if (shopStart == ShopPurchaseStart.CompletedSync)
                        {
                            RecordShopP1PurchaseSettled(bestName, rs.TotalFloor, bestScore, p1, false);
                            return true;
                        }
                        if (shopStart == ShopPurchaseStart.PendingAsync)
                        {
                            LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "[AiTeammate][AutoClimb] Shop P1 purchase pending async name={0} score={1:F1} floor={2} -> main thread released, overlay tick will settle it",
                                bestName, bestScore, rs.TotalFloor));
                            return true;
                        }
                        LogInfo("[AiTeammate][AutoClimb] Shop P1 purchase rejected name=" + bestName
                            + " (task completed false/faulted, or a purchase is already pending)");
                    }
                    else
                    {
                        LogInfo("[AiTeammate][AutoClimb] Shop P1 purchase path unavailable name=" + bestName);
                    }
                }
            }
            catch (Exception ex)
            {
                LogInfo("[AiTeammate][AutoClimb] TryAutoShopP1Once exception: " + ex.Message);
            }
            return false;
        }

        private static bool IsShopEntryAffordableAndStocked(object entry, int gold)
        {
            if (entry == null) return false;
            PropertyInfo pStock = AccessTools.Property(entry.GetType(), "IsStocked");
            if (pStock != null && pStock.PropertyType == typeof(bool) && !(bool)pStock.GetValue(entry, null)) return false;
            PropertyInfo pCost = AccessTools.Property(entry.GetType(), "Cost");
            if (pCost != null)
            {
                int cost = Convert.ToInt32(pCost.GetValue(entry, null));
                return cost <= gold;
            }
            return false;
        }

        // #5.137: returns the live purchase Task instead of blocking on it. The caller parks it in
        // _p1PendingShopTask when it has not completed yet. A synchronous buy (card/relic/potion) still
        // comes back as an already-completed Task and is settled on the same frame.
        private static Task<bool> StartShopEntryPurchase(object entry, object inv, Player p1)
        {
            if (entry == null) return null;
            try
            {
                var me = entry as MegaCrit.Sts2.Core.Entities.Merchant.MerchantEntry;
                var mi = inv as MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory;
                if (me != null && mi != null)
                {
                    Task<bool> direct = me.OnTryPurchaseUnsynchronized(mi, false);
                    return direct != null ? direct : Task.FromResult(false);
                }
                MethodInfo mUnsync = AccessTools.Method(entry.GetType(), "OnTryPurchaseUnsynchronized");
                if (mUnsync != null && inv != null)
                {
                    object res = mUnsync.Invoke(entry, new object[] { inv, false });
                    if (res is Task<bool>) return (Task<bool>)res;
                    if (res is bool) return Task.FromResult((bool)res);
                    return Task.FromResult(true);
                }
                MethodInfo mWrap = AccessTools.Method(entry.GetType(), "OnTryPurchaseWrapper");
                if (mWrap != null)
                {
                    ParameterInfo[] ps = mWrap.GetParameters();
                    object[] args = new object[ps.Length];
                    if (ps.Length >= 1 && ps[0].ParameterType.IsAssignableFrom(typeof(Player))) args[0] = p1;
                    else if (ps.Length >= 1 && inv != null && ps[0].ParameterType.IsInstanceOfType(inv)) args[0] = inv;
                    object res = mWrap.Invoke(entry, args);
                    if (res is Task<bool>) return (Task<bool>)res;
                    if (res is bool) return Task.FromResult((bool)res);
                    return Task.FromResult(true);
                }
            }
            catch (Exception ex)
            {
                LogInfo("[AiTeammate][AutoClimb] Shop P1 purchase invoke failed: " + ex.Message);
            }
            return null;
        }

        // #5.137: park / settle the async purchase state. Pure (no Godot calls) so it is offline-testable.
        public static ShopPurchaseStart BeginP1ShopPurchase(Task<bool> task, string bestName, int floor, double bestScore, long startedAtMs)
        {
            if (_p1PendingShopTask != null)
            {
                // A completed-but-unpolled purchase must be settled by the poll before a new one starts.
                return ShopPurchaseStart.Failed;
            }
            if (task == null) return ShopPurchaseStart.Failed;
            if (task.IsCompleted)
            {
                bool ok = task.Status == TaskStatus.RanToCompletion && task.Result;
                return ok ? ShopPurchaseStart.CompletedSync : ShopPurchaseStart.Failed;
            }
            var pending = new PendingShopPurchase();
            pending.Task = task;
            pending.BestName = bestName != null ? bestName : "none";
            pending.Floor = floor;
            pending.BestScore = bestScore;
            pending.StartedAtMs = startedAtMs;
            _p1PendingShopTask = pending;
            _lastShopPurchaseError = null;
            return ShopPurchaseStart.PendingAsync;
        }

        public static ShopPurchasePoll PollP1ShopPurchase(long nowMs, double timeoutSec, out string bestName, out int floor, out double bestScore)
        {
            bestName = null;
            floor = -1;
            bestScore = 0.0;
            PendingShopPurchase pending = _p1PendingShopTask;
            if (pending == null || pending.Task == null) return ShopPurchasePoll.Idle;
            bestName = pending.BestName;
            floor = pending.Floor;
            bestScore = pending.BestScore;
            Task<bool> t = pending.Task;
            if (!t.IsCompleted)
            {
                if (timeoutSec > 0 && (nowMs - pending.StartedAtMs) > (long)(timeoutSec * 1000.0))
                {
                    _p1PendingShopTask = null;
                    _lastShopPurchaseError = "timeout";
                    return ShopPurchasePoll.TimedOut;
                }
                return ShopPurchasePoll.Pending;
            }
            _p1PendingShopTask = null;
            if (t.Status == TaskStatus.RanToCompletion && t.Result)
            {
                _lastShopPurchaseError = null;
                return ShopPurchasePoll.Completed;
            }
            string err = "status=" + t.Status;
            if (t.IsFaulted && t.Exception != null)
            {
                Exception inner = t.Exception.InnerException != null ? t.Exception.InnerException : t.Exception;
                err = inner.Message;
            }
            _lastShopPurchaseError = err;
            return ShopPurchasePoll.Failed;
        }

        public static bool HasPendingP1ShopPurchase
        {
            get
            {
                PendingShopPurchase p = _p1PendingShopTask;
                return p != null && p.Task != null && !p.Task.IsCompleted;
            }
        }

        // Single gate for "may start another purchase" and "may click ProceedButton": a pending async
        // purchase or an owning selection overlay blocks both.
        public static bool IsP1ShopPurchaseBusy(bool overlayBusy)
        {
            return overlayBusy || HasPendingP1ShopPurchase;
        }

        public static bool CanStartP1ShopPurchase(bool overlayBusy, bool merchantUiExpanded, double secondsInShop, double minSettleSec)
        {
            if (IsP1ShopPurchaseBusy(overlayBusy)) return false;
            if (!merchantUiExpanded) return false;
            return secondsInShop >= minSettleSec;
        }

        public static bool CanProceedShopP1(bool overlayBusy)
        {
            return !IsP1ShopPurchaseBusy(overlayBusy);
        }

        public static void ClearP1ShopPurchaseState(string reason)
        {
            if (_p1PendingShopTask != null && !string.IsNullOrEmpty(reason))
            {
                LogInfo("[AiTeammate][AutoClimb] Clearing pending shop purchase name="
                    + (_p1PendingShopTask.BestName != null ? _p1PendingShopTask.BestName : "none") + " reason=" + reason);
            }
            _p1PendingShopTask = null;
            _lastShopPurchaseError = null;
        }

        public static void ClearPendingCombatSyncRetries()
        {
            try
            {
                if (_activeHost != null) _activeHost.ClearPendingCombatSyncRetriesForReload();
            }
            catch { }
        }

        public static void ResetTransientStateForReload(string reason)
        {
            try
            {
                ClearPendingCombatSyncRetries();
                _lastOpenedTreasureFloor = -1;
                _lastTreasureProceedFloor = -1;
                _p2LastTreasureVoteFloor = -1;
                _p2LastTreasureVoteAt = 0.0;
                _lastRenderedTreasurePollAt = 0.0;
                _lastShopFloorVisited = -1;
                _shopRoomSettleFloor = -1;
                _restAttemptFloor = -1;
                _p1PendingShopTask = null;
                _handledRewardsSetIds.Clear();
                _resolvedChoiceKeys.Clear();
                _resolvedChoiceIds.Clear();
                _lastVulnYieldHoldRound = -1;
                _cachedEnemyTurnAction = null;
                _cachedEnemyTurnRound = -1;
                _p2BlockedCardInstance = null;
                _p2BlockedCardRound = -1;
                _p2BlockedCardCount = 0;
                lock (P2EndTurnBackoffLock)
                {
                    foreach (var kv in _p2EndTurnGuardByBot) kv.Value.Reset();
                    _p2EndTurnGuardByBot.Clear();
                    _p2EndTurnBackoffUntilByBot.Clear();
                    _p2EndTurnBackoffReportedAtByBot.Clear();
                }
                InvalidateBotCombatPlans(reason ?? "fast-sl-reload");
                ManualBotPotionCommand5_330.ClearPendingUndoThrowSequence(reason ?? "fast-sl-reload");
            }
            catch { }
        }

        public static void RebindBotProxiesForReload(RunState rs)
        {
            if (rs == null || rs.Players == null) return;
            try
            {
                if (_activeHost == null || !_activeHost.IsConnected) return;
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    Player pl = rs.Players[i];
                    if (pl == null || pl.NetId < 2UL) continue;
                    try
                    {
                        if (pl.Character != null)
                        {
                            _activeHost.SetBotCharacter(pl.NetId, pl.Character);
                            SetSelectedBotCharacter(pl.NetId, pl.Character);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // #5.137: per-run reset of auto-test shop state (new run / return to main menu).
        public static void ResetAutoTestState(string reason)
        {
            ClearP1ShopPurchaseState(reason);
            _p1LastShopCandidates = null;
            _p1RecordedCardSelectScreens.Clear();
            _skippedCardRewardKeys.Clear();
            _recordedCardRewardSkipKeys.Clear();
            _lastClickedCardRewardBtnHash = 0;
            _lastClickedCardRewardFloor = -1;
            _pendingSkipScreenHash = 0;
            _pendingSkipScreenAtSec = 0.0;
            _confirmedGridScreenHash = 0;
            _confirmedGridScreenAtSec = 0.0;
            _lastShopFloorVisited = -1;
            _shopProceedWaitStartTicks = 0;
            _shopRoomSettleFloor = -1;
            _shopRoomSettleStartMs = 0;
            _lastShopOpenInventoryMs = 0;
            _lastOpenedTreasureFloor = -1;
            _lastTreasureProceedFloor = -1;
            // #5.138: event repeat guard must not leak across runs / floors
            _lastEventChoiceEvId = null;
            _lastEventChoiceIdx = -1;
            _lastEventChoiceRepeat = 0;
            // #5.165: act/floor event bookkeeping resets with the run as well
            _lastEventActIndex = -1;
            _lastEventRoomFloor = -1;
            _eventFinishedStallKey = "";
            _eventFinishedStallSince = 0.0;
        }

        private static void RecordShopP1PurchaseSettled(string bestName, int floor, double bestScore, Player p1, bool async)
        {
            try
            {
                string name = bestName != null ? bestName : "none";
                string extra = _p1LastShopAttrExtra;
                string src = !string.IsNullOrEmpty(_p1LastShopSource) ? _p1LastShopSource : "macro_rl";
                string[] cands = (_p1LastShopCandidates != null && _p1LastShopCandidates.Length > 0) ? _p1LastShopCandidates : new string[] { name };
                _p1LastShopAttrExtra = null;
                _p1LastShopSource = null;
                _p1LastShopCandidates = null;
                MacroTraceRecorder.RecordDecision("P1", "shop_purchase", cands, name, src, extra);
                LearnedValueStore.RecordRunMacroDecision("shop", name, floor);
                int goldAfter = p1 != null ? p1.Gold : -1;
                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][AutoClimb] Shop P1 purchased {0} (score={1:F1}, goldAfter={2}, async={3})",
                    name, bestScore, goldAfter, async ? 1 : 0));
            }
            catch (Exception ex)
            {
                LogInfo("[AiTeammate][AutoClimb] Shop P1 settle record failed: " + ex.Message);
            }
        }

        // #5.137 (B): true only when NMerchantRoom really has its merchant UI on screen. Reading the room's
        // Inventory field alone is not proof the shop finished expanding after the room transition.
        private static bool IsMerchantInventoryExpanded(object merchRoomUi)
        {
            if (merchRoomUi == null) return false;
            try
            {
                PropertyInfo pInv = AccessTools.Property(merchRoomUi.GetType(), "Inventory");
                if (pInv == null) return true; // API not present -> fail open, never wedge the shop
                object invNode = pInv.GetValue(merchRoomUi, null);
                if (invNode == null) return false;
                CanvasItem canvas = invNode as CanvasItem;
                if (canvas == null) return true;
                GodotObject go = canvas as GodotObject;
                if (go == null || !GodotObject.IsInstanceValid(go)) return false;
                if (!canvas.Visible) return false;
                return canvas.IsVisibleInTree();
            }
            catch { return true; }
        }

        private static bool HasMerchantInventoryNode(object merchRoomUi)
        {
            if (merchRoomUi == null) return false;
            try
            {
                PropertyInfo pInv = AccessTools.Property(merchRoomUi.GetType(), "Inventory");
                if (pInv == null) return true;
                return pInv.GetValue(merchRoomUi, null) != null;
            }
            catch { return true; }
        }

        private static bool IsCardSelectionOverlayActive()
        {
            try
            {
                var stack = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance;
                if (stack == null || !GodotObject.IsInstanceValid(stack) || stack.ScreenCount <= 0) return false;
                object top = stack.Peek();
                if (top == null) return false;
                Type t = top.GetType();
                if (typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NCardGridSelectionScreen).IsAssignableFrom(t)) return true;
                string n = t.Name;
                return string.Equals(n, "NChooseACardSelectionScreen", StringComparison.Ordinal)
                    || string.Equals(n, "NChooseARelicSelection", StringComparison.Ordinal)
                    || string.Equals(n, "NCardRewardSelectionScreen", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static void LogShopGateThrottled(string reason)
        {
            long nowTicks = (long)Time.GetTicksMsec();
            if (!string.Equals(_lastShopGateLogReason, reason, StringComparison.Ordinal) || (nowTicks - _lastShopGateLogTicks) >= 2000)
            {
                _lastShopGateLogReason = reason;
                _lastShopGateLogTicks = nowTicks;
                LogInfo(string.Format("[AiTeammate][AutoClimb] Shop P1 gated reason={0}", reason != null ? reason : "unknown"));
            }
        }

        public static T FindLiveNodeByType<T>() where T : Node
        {
            try
            {
                var tree = Engine.GetMainLoop() as SceneTree;
                if (tree == null || tree.Root == null) return null;
                return FindLiveNodeRecursive<T>(tree.Root);
            }
            catch { return null; }
        }

        private static T FindLiveNodeRecursive<T>(Node node) where T : Node
        {
            if (node == null || !GodotObject.IsInstanceValid(node)) return null;
            if (node is T) return (T)node;
            int count = node.GetChildCount();
            for (int i = 0; i < count; i++)
            {
                T found = FindLiveNodeRecursive<T>(node.GetChild(i));
                if (found != null) return found;
            }
            return null;
        }

        private static int _lastRewardsScreenHash = 0;
        private static readonly Dictionary<int, int> _rewardBtnClickCounts = new Dictionary<int, int>();
        private static int _lastClickedCardRewardBtnHash = 0;
        private static int _lastClickedCardRewardFloor = -1;
        private static readonly HashSet<string> _skippedCardRewardKeys = new HashSet<string>();
        private static readonly HashSet<string> _recordedCardRewardSkipKeys = new HashSet<string>();
        private static int _pendingSkipScreenHash = 0;
        private static double _pendingSkipScreenAtSec = 0.0;
        private static int _confirmedGridScreenHash = 0;
        private static double _confirmedGridScreenAtSec = 0.0;
        private static string _eventFinishedStallKey = "";
        private static double _eventFinishedStallSince = 0.0;
        // #5.165: act/floor bookkeeping so stale Act 0/1 completed event state cannot leak into Act 2/3.
        private static int _lastEventActIndex = -1;
        private static int _lastEventRoomFloor = -1;

        /// <summary>
        /// #5.165: true when act-scoped event carry-over must be dropped: act changed, we are no longer in
        /// an EventRoom, or the event floor changed.
        /// </summary>
        public static bool ShouldClearStaleEventState(
            int lastActIndex,
            int currentActIndex,
            bool inEventRoom,
            int lastEventFloor,
            int currentFloor)
        {
            if (lastActIndex != currentActIndex) return true;
            if (!inEventRoom) return true;
            if (lastEventFloor != currentFloor) return true;
            return false;
        }

        /// <summary>
        /// #5.165: clears P1-side event carry-over (repeat guard + finished-stall key) when the act changes,
        /// the EventRoom is left, or a new event floor starts. Without this, an Act 1 event such as
        /// DoorsOfLightAndDark could keep stale "already finished / already answered" state that interferes
        /// with the Act 2/3 AncientEventModel options.
        /// </summary>
        public static void SyncEventCarryOverState(RunState rs)
        {
            if (rs == null) return;
            bool inEventRoom = rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom;
            bool clear = ShouldClearStaleEventState(
                _lastEventActIndex, rs.CurrentActIndex, inEventRoom, _lastEventRoomFloor, rs.TotalFloor);
            if (_lastEventActIndex != rs.CurrentActIndex && _lastEventActIndex >= 0)
            {
                LogInfo("[AiTeammate][AutoClimb] Act change " + _lastEventActIndex + "->" + rs.CurrentActIndex
                    + " floor=" + rs.TotalFloor + " -> cleared stale event carry-over state");
            }
            _lastEventActIndex = rs.CurrentActIndex;
            if (inEventRoom) _lastEventRoomFloor = rs.TotalFloor;
            if (!clear) return;
            _lastEventChoiceEvId = null;
            _lastEventChoiceIdx = -1;
            _lastEventChoiceRepeat = 0;
            if (!inEventRoom)
            {
                _eventFinishedStallKey = "";
                _eventFinishedStallSince = 0.0;
            }
        }

        public static MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom ResolveActiveCombatRoom(
            MegaCrit.Sts2.Core.Rooms.AbstractRoom currentRoom,
            MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom mainCombatRoom,
            MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom eventRoom)
        {
            if (currentRoom is MegaCrit.Sts2.Core.Rooms.CombatRoom)
            {
                return (mainCombatRoom != null && GodotObject.IsInstanceValid(mainCombatRoom)) ? mainCombatRoom : null;
            }
            if (currentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom)
            {
                if (eventRoom != null && GodotObject.IsInstanceValid(eventRoom))
                {
                    var emb = eventRoom.EmbeddedCombatRoom;
                    if (emb != null && GodotObject.IsInstanceValid(emb)) return emb;
                }
            }
            return null;
        }

        public static bool IsZombieCombatInProgress(
            bool isNonCombatRoom,
            bool isEventRoom,
            bool cmIsInProgress,
            bool cmIsOverOrEnding,
            bool hasCombatState,
            bool hasLivingEnemy,
            bool hasValidActiveCombatRoomInTree,
            bool combatPlayersMatchRunPlayers)
        {
            if (!cmIsInProgress || !isNonCombatRoom) return false;
            if (cmIsOverOrEnding) return true;
            if (!hasCombatState) return true;
            if (!combatPlayersMatchRunPlayers) return true;
            if (isEventRoom)
            {
                // Preserve real embedded event combats (e.g., Colosseum/bandits with Combat layout or active enemy encounter).
                if (hasValidActiveCombatRoomInTree || hasLivingEnemy) return false;
                return true;
            }
            // MerchantRoom / RestSiteRoom: real combat never runs here unless an active combat room node AND living enemy exist.
            if (hasValidActiveCombatRoomInTree && hasLivingEnemy) return false;
            return true;
        }

        private static bool HasAnyLivingEnemy(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                var enemy = cs.Enemies[i];
                if (enemy != null && enemy.IsAlive) return true;
            }
            return false;
        }

        private static bool DoCombatPlayersMatchRun(CombatState cs, RunState rs)
        {
            if (cs == null || rs == null || cs.Players == null || rs.Players == null) return false;
            if (cs.Players.Count == 0 || rs.Players.Count == 0) return false;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player cp = cs.Players[i];
                if (cp == null) continue;
                bool found = false;
                for (int j = 0; j < rs.Players.Count; j++)
                {
                    if (object.ReferenceEquals(cp, rs.Players[j]))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) return false;
            }
            return true;
        }

        public static bool HasVisibleProceedButton(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom combatRoom)
        {
            if (combatRoom == null || !GodotObject.IsInstanceValid(combatRoom)) return false;
            var pBtn = combatRoom.ProceedButton;
            return pBtn != null && GodotObject.IsInstanceValid(pBtn) && pBtn.Visible;
        }

        public static bool IsRewardsSetComplete(object rewardsSync, object rewardsSetObj, Player p1)
        {
            if (rewardsSync == null) return true;
            try
            {
                if (rewardsSetObj != null)
                {
                    MethodInfo mComp = AccessTools.Method(rewardsSync.GetType(), "IsRewardsSetCompleted", new Type[] { rewardsSetObj.GetType() });
                    if (mComp != null)
                    {
                        return (bool)mComp.Invoke(rewardsSync, new object[] { rewardsSetObj });
                    }
                }
                if (p1 != null)
                {
                    FieldInfo fStates = AccessTools.Field(rewardsSync.GetType(), "_rewardStates");
                    System.Collections.IList states = fStates != null ? fStates.GetValue(rewardsSync) as System.Collections.IList : null;
                    if (states != null)
                    {
                        for (int i = 0; i < states.Count; i++)
                        {
                            object st = states[i];
                            if (st == null) continue;
                            FieldInfo fSet = AccessTools.Field(st.GetType(), "set");
                            object stSet = fSet != null ? fSet.GetValue(st) : null;
                            if (stSet == null) continue;
                            PropertyInfo pPl = AccessTools.Property(stSet.GetType(), "Player");
                            Player stPl = pPl != null ? pPl.GetValue(stSet, null) as Player : null;
                            if (stPl != null && stPl.NetId == p1.NetId)
                            {
                                MethodInfo mComp = AccessTools.Method(rewardsSync.GetType(), "IsRewardsSetCompleted", new Type[] { stSet.GetType() });
                                if (mComp != null && !(bool)mComp.Invoke(rewardsSync, new object[] { stSet }))
                                    return false;
                            }
                        }
                    }
                }
            }
            catch { }
            return true;
        }

        public static bool TryEnsureLocalRewardsSetCompletedOrSkipped(object rewardsSync, Player p1, object rewardsSetObj, string source)
        {
            TurnCoordinator.EnforceLocalPlayer1Identity(source, p1 != null ? p1.NetId : 0);
            if (rewardsSync == null) return false;
            try
            {
                if (IsRewardsSetComplete(rewardsSync, rewardsSetObj, p1))
                {
                    return false;
                }
                MethodInfo mSkip = AccessTools.Method(rewardsSync.GetType(), "SkipLocalRewardsSet");
                if (mSkip != null)
                {
                    mSkip.Invoke(rewardsSync, null);
                    LogInfo(string.Format("[AiTeammate][AutoClimb] SkipLocalRewardsSet invoked source={0}", source ?? "unknown"));
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogInfo("[AiTeammate][AutoClimb] SkipLocalRewardsSet failed source=" + (source ?? "unknown") + ": " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
                try
                {
                    if (p1 != null)
                    {
                        MethodInfo mSkipPlayer = AccessTools.Method(rewardsSync.GetType(), "SkipRewardsSetOnStackTopForPlayer", new Type[] { typeof(Player) });
                        if (mSkipPlayer != null)
                        {
                            mSkipPlayer.Invoke(rewardsSync, new object[] { p1 });
                            LogInfo(string.Format("[AiTeammate][AutoClimb] SkipRewardsSetOnStackTopForPlayer fallback invoked source={0}", source ?? "unknown"));
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// #5.162 Task2: P2 may vote to advance the act ONLY when P1 is genuinely ready
        /// (present in ActChangeSynchronizer._readyPlayers) and P2 is not. IsWaitingForOtherPlayers()
        /// is TRUE even on ordinary early floors with p1Ready=false, so it must NOT be a trigger —
        /// using it caused premature act=0 votes on normal Act 1 rooms. Strictly AND on p1Ready.
        /// </summary>
        public static bool ShouldVoteActTransition(bool p1Ready, bool p2Ready)
        {
            return p1Ready && !p2Ready;
        }

        /// <summary>
        /// M2.13 D4: pure slot selector for the act-transition vote. `readyPlayers` is
        /// ActChangeSynchronizer._readyPlayers (List&lt;bool&gt;) indexed by
        /// RunState.GetPlayerSlotIndex(player); `botSlots` are the slots of every managed bot
        /// (P2, P3, P4). Returns the slots that must vote: P1 ready AND that bot not ready.
        /// A 4-player squad therefore votes for P2/P3/P4, while p1Ready == false votes for nobody.
        /// </summary>
        public static int[] SelectActTransitionVoterSlots(System.Collections.IList readyPlayers, int[] botSlots, bool p1Ready)
        {
            if (!p1Ready || readyPlayers == null || botSlots == null || botSlots.Length == 0)
            {
                return new int[0];
            }
            List<int> picked = new List<int>();
            for (int i = 0; i < botSlots.Length; i++)
            {
                int slot = botSlots[i];
                if (slot < 0 || slot >= readyPlayers.Count) continue;
                bool ready = false;
                object raw = readyPlayers[slot];
                if (raw is bool) ready = (bool)raw;
                if (ShouldVoteActTransition(p1Ready, ready)) picked.Add(slot);
            }
            return picked.ToArray();
        }

        private static bool ReadActReadyFlag(System.Collections.IList readyPlayers, int slot)
        {
            try
            {
                if (readyPlayers == null || slot < 0 || slot >= readyPlayers.Count) return false;
                object raw = readyPlayers[slot];
                return (raw is bool) && (bool)raw;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryEnsureActTransitionVotedByP2()
        {
            try
            {
                if (RunManager.Instance == null || RunManager.Instance.ActChangeSynchronizer == null) return false;
                var sync = RunManager.Instance.ActChangeSynchronizer;
                var rs = RunManager.Instance.DebugOnlyGetState();
                if (rs == null) return false;
                Player p1 = (rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
                Player p2 = (rs.Players != null && rs.Players.Count >= 2) ? rs.Players[1] : null;
                if (p2 == null) return false;

                System.Collections.IList readyPlayers = null;
                try
                {
                    var fReady = AccessTools.Field(sync.GetType(), "_readyPlayers");
                    if (fReady != null) readyPlayers = fReady.GetValue(sync) as System.Collections.IList;
                }
                catch { }
                if (readyPlayers == null || readyPlayers.Count < 2) return false;

                int p1Slot = p1 != null ? rs.GetPlayerSlotIndex(p1) : 0;
                bool p1Ready = ReadActReadyFlag(readyPlayers, p1Slot);
                bool p2Ready = ReadActReadyFlag(readyPlayers, rs.GetPlayerSlotIndex(p2));

                int actIdx = rs.CurrentActIndex;

                // M2.13 D4: hybrid rooms keep the M2.1 host-bridge vote for ALL virtual bots.
                if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                {
                    if (!ShouldVoteActTransition(p1Ready, p2Ready)) return false;
                    LogInfo(string.Format("[AiTeammate][Hybrid] Act transition pending (p1Ready={0}, p2Ready={1}) -> voting act={2} for all hybrid bots", p1Ready, p2Ready, actIdx));
                    HybridMultiplayerHostBridge.TryVoteActChangeForAllHybridBots(actIdx);
                    return true;
                }

                // M2.13 D4: loopback rooms vote for EVERY managed bot (P2 / P3 / P4), not just P2.
                // #5.162 semantics are preserved: strictly `p1Ready && !botReady`, never
                // IsWaitingForOtherPlayers() alone.
                List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(rs);
                if (bots.Count == 0 && p2 != null) bots.Add(p2);   // legacy P2 fallback
                int[] botSlots = new int[bots.Count];
                for (int i = 0; i < bots.Count; i++) botSlots[i] = rs.GetPlayerSlotIndex(bots[i]);
                int[] voterSlots = SelectActTransitionVoterSlots(readyPlayers, botSlots, p1Ready);
                if (voterSlots.Length == 0) return false;

                string slotList = "";
                for (int i = 0; i < voterSlots.Length; i++)
                {
                    if (i > 0) slotList += ",";
                    slotList += voterSlots[i].ToString();
                }
                LogInfo(string.Format("[AiTeammate][LocalDuo] Act transition pending (p1Ready={0}) -> voting act={1} for {2} bot(s) slots=[{3}]",
                    p1Ready, actIdx, voterSlots.Length, slotList));
                if (_activeHost != null)
                {
                    _activeHost.TryVoteActChange(actIdx);
                }
                for (int i = 0; i < voterSlots.Length; i++)
                {
                    Player bot = null;
                    for (int j = 0; j < botSlots.Length; j++)
                    {
                        if (botSlots[j] == voterSlots[i]) { bot = bots[j]; break; }
                    }
                    if (bot == null) continue;
                    try
                    {
                        sync.OnPlayerReady(bot, actIdx);
                        LogInfo("[AiTeammate][LocalDuo] sync.OnPlayerReady(P" + bot.NetId + ", " + actIdx + ") invoked directly");
                    }
                    catch (Exception ex)
                    {
                        LogInfo("[AiTeammate][LocalDuo] sync.OnPlayerReady(P" + bot.NetId + ") error: " + ex.Message);
                    }
                }
                return true;
            }
            catch { }
            return false;
        }

        private static CardModel ExtractCardModelFromHolder(Node holder)
        {
            if (holder == null) return null;
            Type ht = holder.GetType();
            PropertyInfo pCard = AccessTools.Property(ht, "CardModel") ?? AccessTools.Property(ht, "Card");
            if (pCard != null)
            {
                try { CardModel cm = pCard.GetValue(holder, null) as CardModel; if (cm != null) return cm; } catch { }
            }
            FieldInfo fCard = AccessTools.Field(ht, "_cardModel") ?? AccessTools.Field(ht, "_card");
            if (fCard != null)
            {
                try { CardModel cm = fCard.GetValue(holder) as CardModel; if (cm != null) return cm; } catch { }
            }
            return null;
        }

        private static Node PickBestCardHolder(Control row, out CardModel bestCard, out double bestScore, out int totalCount)
        {
            bestCard = null;
            bestScore = double.MinValue;
            totalCount = 0;
            Node bestHolder = null;
            if (row == null) return null;
            RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            Player p1 = (rs != null && rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
            List<Node> holders = new List<Node>();
            List<CardModel> cards = new List<CardModel>();
            foreach (Node ch in row.GetChildren())
            {
                if (ch == null || !GodotObject.IsInstanceValid(ch)) continue;
                if (ch.GetType().Name.IndexOf("CardHolder", StringComparison.OrdinalIgnoreCase) < 0) continue;
                totalCount++;
                holders.Add(ch);
                cards.Add(ExtractCardModelFromHolder(ch));
            }
            if (holders.Count == 0) return null;
            double[] statics, centered, ds, ca;
            double[] scores = DeckSynergyEvaluator.ScoreCardScreenCandidates(
                cards, p1, rs, true, out statics, out centered, out ds, out ca);
            int bestIdx = 0;
            for (int i = 0; i < holders.Count; i++)
            {
                double sc = (cards[i] != null && i < scores.Length) ? scores[i] : 50.0;
                if (bestHolder == null || sc > bestScore)
                {
                    bestHolder = holders[i];
                    bestCard = cards[i];
                    bestScore = sc;
                    bestIdx = i;
                }
            }
            if (bestCard != null && bestIdx < statics.Length)
            {
                DeckSynergyEvaluator.SetLastDraftAttribution(
                    statics[bestIdx], centered[bestIdx], ds[bestIdx], ca[bestIdx], bestScore);
            }
            return bestHolder;
        }

        private static Node PickBestCardHolderWithBackend(
            Control row,
            bool allowSkip,
            out CardModel bestCard,
            out double bestScore,
            out int totalCount,
            out bool adDecidedSkip,
            out string pickSource,
            out string attrExtra)
        {
            bestCard = null;
            bestScore = double.MinValue;
            totalCount = 0;
            adDecidedSkip = false;
            pickSource = "macro_rl";
            attrExtra = null;
            if (row == null) return null;

            RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
            Player p1 = (rs != null && rs.Players != null && rs.Players.Count >= 1) ? rs.Players[0] : null;
            if (AlphaDefectMacroEngine.IsActiveForPlayer(p1))
            {
                List<Node> holders = new List<Node>();
                List<CardModel> cards = new List<CardModel>();
                foreach (Node ch in row.GetChildren())
                {
                    if (ch == null || !GodotObject.IsInstanceValid(ch)) continue;
                    if (ch.GetType().Name.IndexOf("CardHolder", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    totalCount++;
                    holders.Add(ch);
                    cards.Add(ExtractCardModelFromHolder(ch));
                }
                if (holders.Count > 0)
                {
                    try
                    {
                        MacroDecisionResult adRes = AlphaDefectMacroEngine.EvaluateCardReward(p1, rs, cards, allowSkip);
                        if (adRes.Success)
                        {
                            pickSource = "alphadefect_onnx";
                            attrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRes, p1);
                            bestScore = adRes.ChosenLogit;
                            if (adRes.IsSkip)
                            {
                                adDecidedSkip = true;
                                bestCard = cards[0];
                                return holders[0];
                            }
                            if (adRes.ChosenIndex >= 0 && adRes.ChosenIndex < holders.Count)
                            {
                                bestCard = cards[adRes.ChosenIndex];
                                return holders[adRes.ChosenIndex];
                            }
                        }
                    }
                    catch (Exception exAdCard1)
                    {
                        HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-card-reward evaluate fallback: " + exAdCard1.GetType().Name + ": " + exAdCard1.Message);
                    }
                }
            }
            Node fallbackHolder = PickBestCardHolder(row, out bestCard, out bestScore, out totalCount);
            attrExtra = DeckSynergyEvaluator.GetLastDraftAttributionJson(p1);
            return fallbackHolder;
        }

        private static List<string> CollectCardHolderIds(Control row)
        {
            List<string> ids = new List<string>();
            if (row == null) return ids;
            foreach (Node ch in row.GetChildren())
            {
                if (ch == null || !GodotObject.IsInstanceValid(ch)) continue;
                if (ch.GetType().Name.IndexOf("CardHolder", StringComparison.OrdinalIgnoreCase) < 0) continue;
                CardModel cm = ExtractCardModelFromHolder(ch);
                if (cm != null && cm.Id != null && !string.IsNullOrEmpty(cm.Id.Entry))
                {
                    ids.Add(cm.Id.Entry);
                }
            }
            return ids;
        }

        public static bool IsCardReferenceInSet(CardModel card, IEnumerable<CardModel> selected)
        {
            if (card == null || selected == null) return false;
            foreach (CardModel s in selected)
            {
                if (object.ReferenceEquals(s, card)) return true;
            }
            return false;
        }

        public static List<CardModel> FilterUnselectedCards(
            IReadOnlyList<CardModel> cards,
            IEnumerable<CardModel> selected,
            out List<int> selectedIndices)
        {
            selectedIndices = new List<int>();
            List<CardModel> result = new List<CardModel>();
            if (cards == null) return result;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                if (c == null) continue;
                if (IsCardReferenceInSet(c, selected))
                {
                    selectedIndices.Add(i);
                    continue;
                }
                result.Add(c);
            }
            return result;
        }

        public static List<CardModel> ExtractGridSelectionCards(object screen)
        {
            List<CardModel> result = new List<CardModel>();
            if (screen == null) return result;
            Type t = screen.GetType();

            // 1. Base NCardGridSelectionScreen._cards
            FieldInfo fCards = AccessTools.Field(t, "_cards")
                ?? AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NCardGridSelectionScreen), "_cards");
            IEnumerable<CardModel> cardsEnum = (fCards != null && fCards.DeclaringType != null && fCards.DeclaringType.IsAssignableFrom(t))
                ? fCards.GetValue(screen) as IEnumerable<CardModel> : null;
            if (cardsEnum != null)
            {
                foreach (CardModel c in cardsEnum)
                {
                    if (c != null) result.Add(c);
                }
            }
            if (result.Count > 0) return result;

            // 2. NCombatPileCardSelectScreen / NSimpleCardSelectScreen populate _grid.SetCards(...) -> _grid.CurrentlyDisplayedCards
            FieldInfo fGrid = AccessTools.Field(t, "_grid")
                ?? AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NCardGridSelectionScreen), "_grid");
            object gridObj = (fGrid != null && fGrid.DeclaringType != null && fGrid.DeclaringType.IsAssignableFrom(t))
                ? fGrid.GetValue(screen) : null;
            if (gridObj != null)
            {
                PropertyInfo pDisplayed = AccessTools.Property(gridObj.GetType(), "CurrentlyDisplayedCards")
                    ?? AccessTools.Property(gridObj.GetType(), "SortedCards");
                IEnumerable<CardModel> dispEnum = pDisplayed != null ? pDisplayed.GetValue(gridObj, null) as IEnumerable<CardModel> : null;
                if (dispEnum != null)
                {
                    foreach (CardModel c in dispEnum)
                    {
                        if (c != null) result.Add(c);
                    }
                }
            }
            if (result.Count > 0) return result;

            // 3. Fallback: _cardResults or _pile.Cards (+ _filter)
            FieldInfo fResults = AccessTools.Field(t, "_cardResults");
            IEnumerable<CardModel> resEnum = fResults != null ? fResults.GetValue(screen) as IEnumerable<CardModel> : null;
            if (resEnum != null)
            {
                foreach (CardModel c in resEnum)
                {
                    if (c != null) result.Add(c);
                }
            }
            if (result.Count > 0) return result;

            FieldInfo fPile = AccessTools.Field(t, "_pile");
            CardPile pile = fPile != null ? fPile.GetValue(screen) as CardPile : null;
            if (pile != null && pile.Cards != null)
            {
                FieldInfo fFilter = AccessTools.Field(t, "_filter");
                Func<CardModel, bool> filter = fFilter != null ? fFilter.GetValue(screen) as Func<CardModel, bool> : null;
                for (int i = 0; i < pile.Cards.Count; i++)
                {
                    CardModel c = pile.Cards[i];
                    if (c == null) continue;
                    bool ok = true;
                    if (filter != null)
                    {
                        try { ok = filter(c); } catch { ok = false; }
                    }
                    if (ok) result.Add(c);
                }
            }
            return result;
        }

        public static bool TryConfirmGridSelection(object screen)
        {
            if (screen == null) return false;
            Type t = screen.GetType();

            string[] confirmFields = new string[] { "_upgradeSinglePreviewContainer", "_upgradeMultiPreviewContainer", "_previewContainer", "_enchantSinglePreviewContainer", "_enchantMultiPreviewContainer" };
            for (int i = 0; i < confirmFields.Length; i++)
            {
                FieldInfo fCont = AccessTools.Field(t, confirmFields[i]);
                Control cont = fCont != null ? fCont.GetValue(screen) as Control : null;
                if (cont != null && cont.Visible)
                {
                    MethodInfo mConfirm = AccessTools.Method(t, "CompleteSelection", new Type[] { typeof(NButton) })
                        ?? AccessTools.Method(t, "ConfirmSelection", new Type[] { typeof(NButton) });
                    if (mConfirm != null)
                    {
                        mConfirm.Invoke(screen, new object[] { null });
                        return true;
                    }
                }
            }

            // NCombatPileCardSelectScreen / NSimpleCardSelectScreen use _confirmButton (NConfirmButton) + 0-arg CompleteSelection()
            FieldInfo fConfirmBtn = AccessTools.Field(t, "_confirmButton");
            object confirmBtnObj = fConfirmBtn != null ? fConfirmBtn.GetValue(screen) : null;
            NButton confirmBtn = confirmBtnObj as NButton;
            bool confirmEnabled = false;
            if (confirmBtn != null)
            {
                try
                {
                    GodotObject go = confirmBtn as GodotObject;
                    if (go == null || GodotObject.IsInstanceValid(go))
                    {
                        confirmEnabled = confirmBtn.IsEnabled;
                    }
                }
                catch { confirmEnabled = confirmBtn.IsEnabled; }
            }
            else if (confirmBtnObj != null)
            {
                try
                {
                    PropertyInfo pEn = AccessTools.Property(confirmBtnObj.GetType(), "IsEnabled");
                    if (pEn != null) confirmEnabled = Convert.ToBoolean(pEn.GetValue(confirmBtnObj, null));
                }
                catch { }
            }

            if (confirmEnabled)
            {
                int selectedCount = 0;
                int minSelect = 0;
                try
                {
                    FieldInfo fSel = AccessTools.Field(t, "_selectedCards");
                    object selObj = fSel != null ? fSel.GetValue(screen) : null;
                    if (selObj != null)
                    {
                        PropertyInfo pCount = AccessTools.Property(selObj.GetType(), "Count");
                        if (pCount != null) selectedCount = Convert.ToInt32(pCount.GetValue(selObj, null));
                    }
                    FieldInfo fPrefs = AccessTools.Field(t, "_prefs");
                    object prefsObj = fPrefs != null ? fPrefs.GetValue(screen) : null;
                    if (prefsObj != null)
                    {
                        PropertyInfo pMin = AccessTools.Property(prefsObj.GetType(), "MinSelect");
                        if (pMin != null) minSelect = Convert.ToInt32(pMin.GetValue(prefsObj, null));
                    }
                }
                catch { }

                if (selectedCount >= minSelect && (selectedCount > 0 || (minSelect == 0 && t.Name != "NDeckTransformSelectScreen")))
                {
                    MethodInfo mConfirm0 = AccessTools.Method(t, "CompleteSelection", Type.EmptyTypes)
                        ?? AccessTools.Method(t, "ConfirmSelection", Type.EmptyTypes);
                    if (mConfirm0 != null)
                    {
                        mConfirm0.Invoke(screen, null);
                        return true;
                    }
                    MethodInfo mConfirm1 = AccessTools.Method(t, "CompleteSelection", new Type[] { typeof(NButton) })
                        ?? AccessTools.Method(t, "ConfirmSelection", new Type[] { typeof(NButton) });
                    if (mConfirm1 != null)
                    {
                        mConfirm1.Invoke(screen, new object[] { confirmBtn });
                        return true;
                    }
                    MethodInfo mRelease = AccessTools.Method(confirmBtn.GetType(), "OnRelease", Type.EmptyTypes);
                    if (mRelease != null)
                    {
                        mRelease.Invoke(confirmBtn, null);
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool TryCancelGridSelection(object screen, bool cancelable)
        {
            if (screen == null) return false;
            try
            {
                Type t = screen.GetType();
                string[] cancelFieldNames = new string[] { "_closeButton", "_cancelButton", "_backButton" };
                NButton foundBtn = null;
                bool btnUsable = false;
                for (int i = 0; i < cancelFieldNames.Length; i++)
                {
                    FieldInfo fBtn = AccessTools.Field(t, cancelFieldNames[i]);
                    if (fBtn == null) continue;
                    object btnObj = fBtn.GetValue(screen);
                    NButton nb = btnObj as NButton;
                    if (nb != null)
                    {
                        bool valid = true;
                        try
                        {
                            GodotObject go = nb as GodotObject;
                            if (go != null) valid = GodotObject.IsInstanceValid(go);
                        }
                        catch { }
                        if (valid && nb.Visible && nb.IsEnabled)
                        {
                            foundBtn = nb;
                            btnUsable = true;
                            break;
                        }
                    }
                }
                if (!cancelable && !btnUsable)
                {
                    return false;
                }
                MethodInfo mClose = AccessTools.Method(t, "CloseSelection", new Type[] { typeof(NButton) })
                    ?? AccessTools.Method(t, "CancelSelection", new Type[] { typeof(NButton) });
                if (mClose != null)
                {
                    mClose.Invoke(screen, new object[] { foundBtn });
                    return true;
                }
                MethodInfo mClose0 = AccessTools.Method(t, "CloseSelection", Type.EmptyTypes)
                    ?? AccessTools.Method(t, "CancelSelection", Type.EmptyTypes);
                if (mClose0 != null)
                {
                    mClose0.Invoke(screen, null);
                    return true;
                }
                if (foundBtn != null)
                {
                    MethodInfo mRel = AccessTools.Method(foundBtn.GetType(), "OnRelease", Type.EmptyTypes);
                    if (mRel != null)
                    {
                        mRel.Invoke(foundBtn, null);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // #5.137: named overlay tick (directive terminology). This is the frame-driven owner of
        // NDeckCardSelectScreen selection + confirm; a pending async shop purchase relies on it to finish
        // on later frames instead of being awaited inline on the Godot main thread.
        private static bool TickTopOverlayScreen(double now)
        {
            return TryAutoAdvanceOverlayForTest(ref _autoTestNextActionAt, now);
        }

        private static bool TryAutoAdvanceOverlayForTest(ref double nextActionAt, double now)
        {
            if (HandleGameOverScreen(now)) return true;
            var stack = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance;
            if (stack == null || !GodotObject.IsInstanceValid(stack) || stack.ScreenCount <= 0) return false;
            object top = stack.Peek();
            if (top == null) return false;
            Type t = top.GetType();
            if (t.Name == "NTimelineScreen")
            {
                if (now >= nextActionAt)
                {
                    nextActionAt = now + ActionDelay(1.5);
                    MethodInfo mBack = AccessTools.Method(t, "OnBackButtonPressed", new Type[] { typeof(NButton) });
                    if (mBack != null)
                    {
                        LogInfo("[AiTeammate][AutoClimb] Dismissing NTimelineScreen via OnBackButtonPressed");
                        mBack.Invoke(top, new object[] { null });
                        return true;
                    }
                }
                return true;
            }

            // 1. NCardGridSelectionScreen variants (NDeckUpgradeSelectScreen, NDeckCardSelectScreen, NDeckTransformSelectScreen, NDeckEnchantSelectScreen, NCombatPileCardSelectScreen, NSimpleCardSelectScreen)
            if (typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NCardGridSelectionScreen).IsAssignableFrom(t))
            {
                int gridScreenHash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(top);
                if (_confirmedGridScreenHash == gridScreenHash)
                {
                    if ((now - _confirmedGridScreenAtSec) < 5.0)
                    {
                        nextActionAt = now + ActionDelay(0.5);
                        return true;
                    }
                    _confirmedGridScreenHash = 0;
                }

                if (TryConfirmGridSelection(top))
                {
                    _confirmedGridScreenHash = gridScreenHash;
                    _confirmedGridScreenAtSec = now;
                    nextActionAt = now + ActionDelay(0.5);
                    LogInfo("[AiTeammate][AutoClimb] Confirming grid selection on " + t.Name);
                    try { HeadlessClimbRuntime.NotifyProgress("grid_confirm:" + t.Name); } catch { }
                    return true;
                }

                List<CardModel> cards = ExtractGridSelectionCards(top);
                if (cards != null && cards.Count > 0)
                {
                    string locKey = null;
                    int minSel = 1;
                    int maxSel = 1;
                    bool selCancelable = false;
                    try
                    {
                        FieldInfo fPrefs = AccessTools.Field(t, "_prefs")
                            ?? AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NDeckCardSelectScreen), "_prefs");
                        object prefsObj = fPrefs != null ? fPrefs.GetValue(top) : null;
                        if (prefsObj != null)
                        {
                            PropertyInfo pPrompt = AccessTools.Property(prefsObj.GetType(), "Prompt");
                            object promptObj = pPrompt != null ? pPrompt.GetValue(prefsObj, null) : null;
                            if (promptObj != null)
                            {
                                PropertyInfo pLocKey = AccessTools.Property(promptObj.GetType(), "LocEntryKey");
                                locKey = pLocKey != null ? pLocKey.GetValue(promptObj, null) as string : null;
                            }
                            PropertyInfo pMin = AccessTools.Property(prefsObj.GetType(), "MinSelect");
                            if (pMin != null) minSel = Math.Max(1, Convert.ToInt32(pMin.GetValue(prefsObj, null)));
                            PropertyInfo pMax = AccessTools.Property(prefsObj.GetType(), "MaxSelect");
                            if (pMax != null) maxSel = Math.Max(minSel, Convert.ToInt32(pMax.GetValue(prefsObj, null)));
                            PropertyInfo pCan = AccessTools.Property(prefsObj.GetType(), "Cancelable");
                            if (pCan != null) selCancelable = Convert.ToBoolean(pCan.GetValue(prefsObj, null));
                        }
                    }
                    catch { }

                    bool isRemoval = string.Equals(locKey, "TO_REMOVE", StringComparison.OrdinalIgnoreCase)
                        || t.Name.IndexOf("Remove", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isTransform = string.Equals(locKey, "TO_TRANSFORM", StringComparison.OrdinalIgnoreCase)
                        || t.Name.IndexOf("Transform", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isUpgrade = string.Equals(locKey, "TO_UPGRADE", StringComparison.OrdinalIgnoreCase)
                        || t.Name.IndexOf("Upgrade", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isEnchant = string.Equals(locKey, "TO_ENCHANT", StringComparison.OrdinalIgnoreCase)
                        || t.Name.IndexOf("Enchant", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isExhaust = string.Equals(locKey, "TO_EXHAUST", StringComparison.OrdinalIgnoreCase)
                        || t.Name.IndexOf("Exhaust", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isDiscard = !string.IsNullOrEmpty(locKey) && locKey.IndexOf("DISCARD", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isRemovalOrTransform = isRemoval || isTransform;

                    CombatManager cmGrid = CombatManager.Instance;
                    CombatState csGrid = (cmGrid != null && cmGrid.IsInProgress) ? cmGrid.DebugOnlyGetState() : null;
                    bool isInCombatGrid = csGrid != null || t.Name == "NCombatPileCardSelectScreen" || t.Name == "NSimpleCardSelectScreen";

                    RunState rsGrid = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    Player p1Grid = (rsGrid != null && rsGrid.Players != null && rsGrid.Players.Count >= 1) ? rsGrid.Players[0] : null;
                    if (isInCombatGrid && csGrid != null && csGrid.Players != null && csGrid.Players.Count >= 1)
                    {
                        p1Grid = csGrid.Players[0];
                    }

                    HashSet<CardModel> alreadySelected = null;
                    try
                    {
                        FieldInfo fSel = AccessTools.Field(t, "_selectedCards")
                            ?? AccessTools.Field(typeof(MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NDeckCardSelectScreen), "_selectedCards");
                        IEnumerable<CardModel> selEnum = fSel != null ? fSel.GetValue(top) as IEnumerable<CardModel> : null;
                        if (selEnum == null)
                        {
                            PropertyInfo pSel = AccessTools.Property(t, "SelectedCards");
                            selEnum = pSel != null ? pSel.GetValue(top, null) as IEnumerable<CardModel> : null;
                        }
                        if (selEnum != null)
                        {
                            alreadySelected = new HashSet<CardModel>();
                            foreach (CardModel sc in selEnum)
                            {
                                if (sc != null) alreadySelected.Add(sc);
                            }
                        }
                    }
                    catch { }

                    List<int> selectedIndices;
                    List<CardModel> unselectedCards = FilterUnselectedCards(cards, alreadySelected, out selectedIndices);
                    if (alreadySelected != null && alreadySelected.Count >= minSel && TryConfirmGridSelection(top))
                    {
                        _confirmedGridScreenHash = gridScreenHash;
                        _confirmedGridScreenAtSec = now;
                        nextActionAt = now + ActionDelay(0.5);
                        LogInfo("[AiTeammate][AutoClimb] Confirming multi-select grid on " + t.Name + " selected=" + alreadySelected.Count);
                        try { HeadlessClimbRuntime.NotifyProgress("grid_confirm:" + t.Name); } catch { }
                        return true;
                    }

                    EnchantmentModel screenEnch = null;
                    int screenEnchAmount = 0;
                    if (isEnchant)
                    {
                        try
                        {
                            FieldInfo fEnch = AccessTools.Field(t, "_enchantment") ?? AccessTools.Field(t, "enchantment");
                            if (fEnch != null) screenEnch = fEnch.GetValue(top) as EnchantmentModel;
                            FieldInfo fAmt = AccessTools.Field(t, "_enchantmentAmount") ?? AccessTools.Field(t, "enchantmentAmount");
                            if (fAmt != null) screenEnchAmount = Convert.ToInt32(fAmt.GetValue(top));
                        }
                        catch { }
                    }

                    string combatPurpose = isExhaust ? "exhaust" : (isDiscard ? "discard" : (isUpgrade ? "upgrade" : "add_to_hand"));
                    int remEnergy = (p1Grid != null && p1Grid.PlayerCombatState != null) ? p1Grid.PlayerCombatState.Energy : 0;
                    int unblockedIncoming = isInCombatGrid ? LearnedValueStore.EstimateUnblockedIncoming(csGrid, p1Grid) : 0;

                    CardModel chosen = null;
                    double bestVal = (isRemovalOrTransform && !isInCombatGrid) ? double.MaxValue : double.MinValue;
                    List<string> gridCands = new List<string>();
                    List<CardModel> adUpgradePool = new List<CardModel>();
                    for (int ci = 0; ci < cards.Count; ci++)
                    {
                        CardModel cm = cards[ci];
                        if (cm == null) continue;
                        if (IsCardReferenceInSet(cm, alreadySelected)) continue;
                        string cid = cm.Id != null ? cm.Id.Entry : "";
                        if (!string.IsNullOrEmpty(cid)) gridCands.Add(cid);
                        double sc;
                        if (isInCombatGrid && !isRemovalOrTransform && !isEnchant)
                        {
                            sc = LearnedValueStore.ScoreInCombatCardChoice(csGrid, p1Grid, cm, combatPurpose, remEnergy);
                            if (chosen == null || sc > bestVal) { bestVal = sc; chosen = cm; }
                        }
                        else if (isRemovalOrTransform)
                        {
                            sc = DeckSynergyEvaluator.ScoreCardForRemoval(cm, p1Grid, rsGrid, cards);
                            bool preferThis = false;
                            if (chosen == null) preferThis = true;
                            else if (sc < bestVal - 1e-4) preferThis = true;
                            else if (Math.Abs(sc - bestVal) <= 1e-4)
                            {
                                // Directive #5.161: Deterministic tie-breakers against enchanted and upgraded cards
                                bool curEnch = chosen.Enchantment != null;
                                bool newEnch = cm.Enchantment != null;
                                if (curEnch && !newEnch) preferThis = true;
                                else if (curEnch == newEnch)
                                {
                                    bool curUp = chosen.IsUpgraded;
                                    bool newUp = cm.IsUpgraded;
                                    if (curUp && !newUp) preferThis = true;
                                }
                            }
                            if (preferThis) { bestVal = sc; chosen = cm; }
                        }
                        else if (isEnchant)
                        {
                            if (screenEnch == null) continue;
                            sc = DeckSynergyEvaluator.ScoreCardForEnchantment(cm, screenEnch, p1Grid, rsGrid);
                            if (sc <= -9998.0) continue;
                            if (chosen == null || sc > bestVal) { bestVal = sc; chosen = cm; }
                        }
                        else
                        {
                            if (isUpgrade) adUpgradePool.Add(cm);
                            sc = isUpgrade
                                ? DeckSynergyEvaluator.ScoreCardUpgrade(cm, p1Grid, rsGrid)
                                : DeckSynergyEvaluator.ScoreCardDraft(cm, p1Grid, rsGrid);
                            if (chosen == null || sc > bestVal) { bestVal = sc; chosen = cm; }
                        }
                    }

                    string p1UpgradeSource = "macro_rl";
                    string p1UpgradeAttr = null;
                    if (!isInCombatGrid && !isRemovalOrTransform && !isEnchant && isUpgrade && adUpgradePool.Count > 0 && AlphaDefectMacroEngine.IsActiveForPlayer(p1Grid))
                    {
                        try
                        {
                            MacroDecisionResult adUpg = AlphaDefectMacroEngine.EvaluateSmithUpgrade(p1Grid, rsGrid, adUpgradePool);
                            if (adUpg.Success && adUpg.ChosenIndex >= 0 && adUpg.ChosenIndex < adUpgradePool.Count)
                            {
                                chosen = adUpgradePool[adUpg.ChosenIndex];
                                bestVal = adUpg.ChosenLogit;
                                p1UpgradeSource = "alphadefect_onnx";
                                p1UpgradeAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adUpg, p1Grid);
                            }
                        }
                        catch (Exception exAdUpgP1)
                        {
                            HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-upgrade evaluate fallback: " + exAdUpgP1.GetType().Name + ": " + exAdUpgP1.Message);
                        }
                    }

                    if (isRemovalOrTransform && cards != null && cards.Count > 0)
                    {
                        var candList = new List<Tuple<CardModel, double>>();
                        for (int ci = 0; ci < cards.Count; ci++)
                        {
                            var c = cards[ci];
                            if (c == null) continue;
                            candList.Add(Tuple.Create(c, DeckSynergyEvaluator.ScoreCardForRemoval(c, p1Grid, rsGrid, cards)));
                        }
                        candList.Sort((a, b) => {
                            int cmp = a.Item2.CompareTo(b.Item2);
                            if (cmp != 0) return cmp;
                            bool aEnch = a.Item1.Enchantment != null;
                            bool bEnch = b.Item1.Enchantment != null;
                            if (!aEnch && bEnch) return -1;
                            if (aEnch && !bEnch) return 1;
                            bool aUp = a.Item1.IsUpgraded;
                            bool bUp = b.Item1.IsUpgraded;
                            if (!aUp && bUp) return -1;
                            if (aUp && !bUp) return 1;
                            return 0;
                        });
                        var top3 = new List<string>();
                        for (int ti = 0; ti < Math.Min(3, candList.Count); ti++)
                        {
                            var cmCand = candList[ti].Item1;
                            string idStr = cmCand.Id != null ? cmCand.Id.Entry : "unknown";
                            top3.Add(string.Format("{0}{1}{2}:{3:F1}",
                                idStr,
                                cmCand.IsUpgraded ? "+" : "",
                                cmCand.Enchantment != null ? " [Ench:" + cmCand.Enchantment.GetType().Name + "]" : "",
                                candList[ti].Item2));
                        }
                        LogInfo("[AiTeammate][AutoClimb] Removal/Transform ranked candidates: " + string.Join(", ", top3));
                    }

                    string p1RemSource = "macro_rl";
                    string p1RemAttr = null;
                    if (isRemoval && !isInCombatGrid && unselectedCards.Count > 0 && AlphaDefectSessionManager.IsShopCanaryEnabled() && AlphaDefectMacroEngine.IsActiveForPlayer(p1Grid))
                    {
                        try
                        {
                            MacroDecisionResult adRem = AlphaDefectMacroEngine.EvaluateDeckCardSelect(
                                p1Grid, rsGrid, cards, 2 /* TO_REMOVE */, minSel, maxSel, selCancelable, selectedIndices);
                            if (adRem.Success && adRem.ChosenIndex >= 0 && adRem.ChosenIndex < cards.Count && cards[adRem.ChosenIndex] != null
                                && !IsCardReferenceInSet(cards[adRem.ChosenIndex], alreadySelected))
                            {
                                chosen = cards[adRem.ChosenIndex];
                                bestVal = adRem.ChosenLogit;
                                p1RemSource = "alphadefect_onnx";
                                p1RemAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRem, p1Grid);
                            }
                        }
                        catch (Exception exAdRem)
                        {
                            HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p1-removal evaluate fallback: " + exAdRem.GetType().Name + ": " + exAdRem.Message);
                        }
                    }

                    if (isEnchant && chosen == null)
                    {
                        bool canceled = TryCancelGridSelection(top, selCancelable);
                        nextActionAt = now + ActionDelay(0.8);
                        LogInfo(string.Format(
                            "[AiTeammate][AutoClimb] Grid enchant screen ({0}) has no legal target (screenEnch={1}, cancelable={2}, canceled={3}) -> refusing to force-click",
                            t.Name,
                            screenEnch != null ? screenEnch.GetType().Name : "null",
                            selCancelable,
                            canceled));
                        return true;
                    }

                    MethodInfo mClick = AccessTools.Method(t, "OnCardClicked", new Type[] { typeof(CardModel) });
                    if (mClick != null && chosen != null)
                    {
                        nextActionAt = now + ActionDelay(isInCombatGrid ? 0.35 : 0.8);
                        string chosenCid = chosen.Id != null ? chosen.Id.Entry : "unknown";
                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AutoClimb] Grid selection ({0}, prompt={1}, mode={2}, inCombat={3}) picked card={4} score={5:F1} ds_delta={6:F2}",
                            t.Name,
                            locKey ?? "none",
                            isInCombatGrid ? combatPurpose : (isRemoval ? "remove" : (isTransform ? "transform" : (isUpgrade ? "upgrade" : (isEnchant ? "enchant" : "select")))),
                            isInCombatGrid,
                            chosenCid,
                            bestVal,
                            isUpgrade ? MacroDeepSets5_198.LastUpgradeDelta : (isRemovalOrTransform ? MacroDeepSets5_198.LastRemovalDelta : 0.0)));
                        if (isInCombatGrid && !isRemovalOrTransform && !isEnchant)
                        {
                            int turnNum = csGrid != null ? csGrid.RoundNumber : 0;
                            BattleTraceRecorder.OnInCombatCardSelect("P1", turnNum, combatPurpose, remEnergy, unblockedIncoming, gridCands, chosenCid);
                        }
                        else
                        {
                            string domArch = DeckSynergyEvaluator.GetDominantArchetype(p1Grid);
                            int flr = rsGrid != null ? rsGrid.TotalFloor : 0;
                            string scrKey = flr + "|" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(top);
                            if (isUpgrade)
                            {
                                if (_p1RecordedCardSelectScreens.Add("upg|" + scrKey))
                                {
                                    LearnedValueStore.RecordRunMacroDecision("upgrade", domArch + ":" + chosenCid, flr);
                                    MacroTraceRecorder.RecordDecision("P1", "rest_upgrade", gridCands, chosenCid, p1UpgradeSource, p1UpgradeAttr);
                                }
                            }
                            else if (isRemoval || isTransform)
                            {
                                string kind = isRemoval ? "card_removal" : "card_transform";
                                if (_p1RecordedCardSelectScreens.Add(kind + "|" + scrKey))
                                {
                                    LearnedValueStore.RecordRunMacroDecision(kind, domArch + ":" + chosenCid, flr);
                                    MacroTraceRecorder.RecordDecision("P1", kind, gridCands, chosenCid, isRemoval ? p1RemSource : "macro_rl", isRemoval ? p1RemAttr : null);
                                }
                            }
                        }
                        mClick.Invoke(top, new object[] { chosen });
                        // If single-select auto-enabled _confirmButton immediately, confirm right away without waiting an extra stall cycle
                        if (TryConfirmGridSelection(top))
                        {
                            _confirmedGridScreenHash = gridScreenHash;
                            _confirmedGridScreenAtSec = now;
                            try { HeadlessClimbRuntime.NotifyProgress("grid_confirm:" + t.Name); } catch { }
                        }
                        return true;
                    }
                }
            }

            // 2b. NChooseARelicSelection
            if (t.Name == "NChooseARelicSelection")
            {
                FieldInfo fRelics = AccessTools.Field(t, "_relics");
                FieldInfo fRelicRow = AccessTools.Field(t, "_relicRow");
                var relics = fRelics != null ? fRelics.GetValue(top) as IReadOnlyList<RelicModel> : null;
                Control relicRow = fRelicRow != null ? fRelicRow.GetValue(top) as Control : null;
                if (relics != null && relics.Count > 0 && relicRow != null && GodotObject.IsInstanceValid(relicRow))
                {
                    RunState rsRel = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    Player p1Rel = (rsRel != null && rsRel.Players != null && rsRel.Players.Count >= 1) ? rsRel.Players[0] : null;
                    string pickId, src, coreErr, scoresStr;
                    int chosenIdx = 0;
                    RelicModel bestRelic = FlowCoordinator.EvaluateRelicSelection(p1Rel, relics, out pickId, out src, out chosenIdx, out coreErr, out scoresStr);
                    Node bestHolder = null;
                    int idxCounter = 0;
                    foreach (Node ch in relicRow.GetChildren())
                    {
                        if (ch == null || !GodotObject.IsInstanceValid(ch)) continue;
                        if (bestHolder == null && idxCounter == chosenIdx) bestHolder = ch;
                        try
                        {
                            PropertyInfo pRel = AccessTools.Property(ch.GetType(), "Relic");
                            object nRel = pRel != null ? pRel.GetValue(ch, null) : null;
                            PropertyInfo pMod = nRel != null ? AccessTools.Property(nRel.GetType(), "Model") : null;
                            RelicModel rm = pMod != null ? pMod.GetValue(nRel, null) as RelicModel : null;
                            if (rm != null && rm == bestRelic)
                            {
                                bestHolder = ch;
                                break;
                            }
                        }
                        catch { }
                        idxCounter++;
                    }
                    if (bestHolder != null)
                    {
                        MethodInfo mSel = AccessTools.Method(t, "SelectHolder", new Type[] { bestHolder.GetType() });
                        if (mSel != null)
                        {
                            nextActionAt = now + 1.0;
                            string chosenEntry = (bestRelic != null && bestRelic.Id != null) ? bestRelic.Id.Entry : pickId;
                            int flr = rsRel != null ? rsRel.TotalFloor : 0;
                            LearnedValueStore.RecordRunMacroDecision("relic", chosenEntry, flr);
                            List<string> candIds = new List<string>();
                            for (int ri = 0; ri < relics.Count; ri++)
                            {
                                if (relics[ri] != null && relics[ri].Id != null) candIds.Add("relic:" + relics[ri].Id.Entry);
                            }
                            int p1RelDeckSz = (p1Rel != null && p1Rel.Deck != null && p1Rel.Deck.Cards != null) ? p1Rel.Deck.Cards.Count : 0;
                            string selRelSource = (src == "alphadefect_onnx") ? "alphadefect_onnx" : "macro_rl";
                            string selRelAttr = (src == "alphadefect_onnx")
                                ? AlphaDefectMacroEngine.GetLastAttributionJson(p1Rel)
                                : MacroTraceRecorder.BuildAttributionFieldsJson(
                                    RelicSemanticRegistry.LastStaticRelicScore,
                                    RelicSemanticRegistry.LastNnRelicScore,
                                    RelicSemanticRegistry.LastDsRelicDelta,
                                    RelicSemanticRegistry.LastCaRelicDelta,
                                    p1RelDeckSz);
                            MacroTraceRecorder.RecordDecision("P1", "relic_choice", candIds, "relic:" + chosenEntry, selRelSource, selRelAttr);
                            LogInfo(string.Format("[AiTeammate][AutoClimb] NChooseARelicSelection P1 picked relic={0} from {1} candidates", chosenEntry, relics.Count));
                            mSel.Invoke(top, new object[] { bestHolder });
                            return true;
                        }
                    }
                }
            }

            // 2. NChooseACardSelectionScreen
            if (t.Name == "NChooseACardSelectionScreen")
            {
                FieldInfo fRow = AccessTools.Field(t, "_cardRow");
                Control row = fRow != null ? fRow.GetValue(top) as Control : null;
                CombatManager cmCh = CombatManager.Instance;
                CombatState csCh = (cmCh != null && cmCh.IsInProgress) ? cmCh.DebugOnlyGetState() : null;
                CardModel bestCard = null;
                double bestScore = double.MinValue;
                int totalCount = 0;
                Node bestHolder = null;
                string chooseCardSource = "macro_rl";
                string chooseCardAttr = null;
                if (csCh != null && row != null)
                {
                    Player p1Ch = (csCh.Players != null && csCh.Players.Count >= 1) ? csCh.Players[0] : null;
                    int remEn = (p1Ch != null && p1Ch.PlayerCombatState != null) ? p1Ch.PlayerCombatState.Energy : 0;
                    foreach (Node ch in row.GetChildren())
                    {
                        if (ch == null || !GodotObject.IsInstanceValid(ch)) continue;
                        if (ch.GetType().Name.IndexOf("CardHolder", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        totalCount++;
                        CardModel cm = ExtractCardModelFromHolder(ch);
                        double sc = cm != null ? LearnedValueStore.ScoreInCombatCardChoice(csCh, p1Ch, cm, "add_to_hand", remEn) : -9999.0;
                        if (bestHolder == null || sc > bestScore)
                        {
                            bestHolder = ch;
                            bestCard = cm;
                            bestScore = sc;
                        }
                    }
                }
                else
                {
                    bool adUnusedSkip;
                    bestHolder = PickBestCardHolderWithBackend(row, false, out bestCard, out bestScore, out totalCount, out adUnusedSkip, out chooseCardSource, out chooseCardAttr);
                }
                if (bestHolder != null)
                {
                    MethodInfo mSel = AccessTools.Method(t, "SelectHolder", new Type[] { bestHolder.GetType() });
                    if (mSel != null)
                    {
                        nextActionAt = now + (csCh != null ? ActionDelay(0.4) : 1.0);
                        string chosenId = (bestCard != null && bestCard.Id != null && !string.IsNullOrEmpty(bestCard.Id.Entry)) ? bestCard.Id.Entry : "unknown";
                        List<string> candIds = CollectCardHolderIds(row);
                        if (csCh != null)
                        {
                            GodotObject topGo = top as GodotObject;
                            ulong screenInstId = (topGo != null)
                                ? topGo.GetInstanceId()
                                : (top != null ? (ulong)(uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(top) : 0UL);
                            if (ShouldLogInCombatChooseCardScreenPure(_p1RecordedCardSelectScreens, screenInstId, csCh.RoundNumber, chosenId))
                            {
                                Player p1Ch = (csCh.Players != null && csCh.Players.Count >= 1) ? csCh.Players[0] : null;
                                int remEn = (p1Ch != null && p1Ch.PlayerCombatState != null) ? p1Ch.PlayerCombatState.Energy : 0;
                                int unblk = LearnedValueStore.EstimateUnblockedIncoming(csCh, p1Ch);
                                BattleTraceRecorder.OnInCombatCardSelect("P1", csCh.RoundNumber, "add_to_hand", remEn, unblk, candIds, chosenId);
                                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "[AiTeammate][AutoClimb] In-combat NChooseACardSelectionScreen P1 picked card={0} combatScore={1:F1} from {2} candidates",
                                    chosenId, bestScore, totalCount));
                            }
                        }
                        else
                        {
                            RunState rsDraft = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                            int floor = rsDraft != null ? rsDraft.TotalFloor : 0;
                            Player p1Draft = (rsDraft != null && rsDraft.Players != null && rsDraft.Players.Count >= 1) ? rsDraft.Players[0] : null;
                            string attrExtra = (chooseCardSource == "alphadefect_onnx")
                                ? (chooseCardAttr ?? AlphaDefectMacroEngine.GetLastAttributionJson(p1Draft))
                                : DeckSynergyEvaluator.GetLastDraftAttributionJson(p1Draft);
                            MacroTraceRecorder.RecordDecision("P1", "card_reward", candIds, chosenId, chooseCardSource, attrExtra);
                            LearnedValueStore.RecordRunMacroDecision("card", chosenId, floor);
                            LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                "[AiTeammate][AutoClimb] P1 picked best card={0} score={1:F1} from {2} candidates",
                                chosenId, bestScore, totalCount));
                        }
                        mSel.Invoke(top, new object[] { bestHolder });
                        return true;
                    }
                }
            }

            // 3. NCardRewardSelectionScreen
            if (t.Name == "NCardRewardSelectionScreen")
            {
                FieldInfo fRow = AccessTools.Field(t, "_cardRow");
                Control row = fRow != null ? fRow.GetValue(top) as Control : null;
                CardModel bestCard;
                double bestScore;
                int totalCount;
                bool adDecidedSkip;
                string p1CardSource;
                string p1CardAttr;
                Node bestHolder = PickBestCardHolderWithBackend(row, true, out bestCard, out bestScore, out totalCount, out adDecidedSkip, out p1CardSource, out p1CardAttr);
                if (bestHolder != null)
                {
                    RunState rsDraft = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    Player p1Draft = (rsDraft != null && rsDraft.Players != null && rsDraft.Players.Count >= 1) ? rsDraft.Players[0] : null;
                    int p1DeckSize = (p1Draft != null && p1Draft.Deck != null && p1Draft.Deck.Cards != null) ? p1Draft.Deck.Cards.Count : 0;
                    int floor = rsDraft != null ? rsDraft.TotalFloor : 0;
                    List<string> candIds = CollectCardHolderIds(row);
                    // #5.136 / #5.248: AlphaDefect handles its own SKIP via ALT:SKIP logit; otherwise shared skip rule.
                    double skipThreshold = 0.0;
                    bool shouldSkipP1 = (p1CardSource == "alphadefect_onnx")
                        ? adDecidedSkip
                        : DeckSynergyEvaluator.ShouldSkipCardReward(p1Draft, rsDraft, bestScore, out skipThreshold);
                    if (shouldSkipP1)
                    {
                        int screenHash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(top);
                        if (_pendingSkipScreenHash == screenHash && (now - _pendingSkipScreenAtSec) < 2.0)
                        {
                            nextActionAt = now + ActionDelay(0.4);
                            return true;
                        }
                        int skipKeyId = (_lastClickedCardRewardFloor == floor && _lastClickedCardRewardBtnHash != 0)
                            ? _lastClickedCardRewardBtnHash
                            : screenHash;
                        string skipDedupKey = floor + "|" + skipKeyId;
                        int skipStage = P1CardRewardSkipGuard5_202.NextStage(screenHash);
                        if (skipStage == 1)
                        {
                            bool invoked = false;
                            try
                            {
                                FieldInfo fAltCont = AccessTools.Field(t, "_rewardAlternativesContainer");
                                Node altCont = fAltCont != null ? fAltCont.GetValue(top) as Node : null;
                                if (altCont != null)
                                {
                                    foreach (Node ch in altCont.GetChildren())
                                    {
                                        if (ch == null) continue;
                                        string nm = ch.Name.ToString();
                                        if (nm.IndexOf("Skip", StringComparison.OrdinalIgnoreCase) >= 0 || altCont.GetChildCount() == 1
                                            || ch.GetType().Name.IndexOf("NCardRewardAlternativeButton", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            MethodInfo mClick = AccessTools.Method(ch.GetType(), "ForceClick");
                                            if (mClick != null)
                                            {
                                                mClick.Invoke(ch, null);
                                                invoked = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                                if (!invoked)
                                {
                                    MethodInfo mAlt = AccessTools.Method(t, "OnAlternateRewardSelected", new Type[] { typeof(int) });
                                    if (mAlt != null)
                                    {
                                        mAlt.Invoke(top, new object[] { 0 });
                                        invoked = true;
                                    }
                                }
                            }
                            catch { }
                            if (invoked)
                            {
                                _pendingSkipScreenHash = screenHash;
                                _pendingSkipScreenAtSec = now;
                                if (_lastClickedCardRewardFloor == floor && _lastClickedCardRewardBtnHash != 0)
                                {
                                    _skippedCardRewardKeys.Add(floor + "|" + _lastClickedCardRewardBtnHash);
                                }
                                nextActionAt = now + 1.0;
                                if (_recordedCardRewardSkipKeys.Add(skipDedupKey))
                                {
                                    string skipAttrExtra = (p1CardSource == "alphadefect_onnx")
                                        ? (p1CardAttr ?? AlphaDefectMacroEngine.GetLastAttributionJson(p1Draft))
                                        : DeckSynergyEvaluator.GetLastDraftAttributionJson(p1Draft);
                                    MacroTraceRecorder.RecordDecision("P1", "card_reward", candIds, "SKIP", p1CardSource, skipAttrExtra);
                                    LearnedValueStore.RecordRunMacroDecision("card", "SKIP", floor);
                                }
                                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "[AiTeammate][AutoClimb] P1 skipping low-score card reward stage=1 (bestScore={0:F1} skipThreshold={1:F1} deckSize={2} source={3})", bestScore, skipThreshold, p1DeckSize, p1CardSource));
                                return true;
                            }
                            skipStage = 2;
                        }
                        if (skipStage == 2)
                        {
                            bool closed = false;
                            try
                            {
                                FieldInfo fComp = AccessTools.Field(t, "_completionSource");
                                object compObj = fComp != null ? fComp.GetValue(top) : null;
                                if (compObj != null)
                                {
                                    MethodInfo mTrySet = AccessTools.Method(compObj.GetType(), "TrySetResult");
                                    if (mTrySet != null) mTrySet.Invoke(compObj, new object[] { null });
                                }
                                var topOverlay = top as MegaCrit.Sts2.Core.Nodes.Screens.Overlays.IOverlayScreen;
                                if (topOverlay != null && MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance != null)
                                {
                                    MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance.Remove(topOverlay);
                                    closed = true;
                                }
                            }
                            catch { }
                            if (closed)
                            {
                                _pendingSkipScreenHash = screenHash;
                                _pendingSkipScreenAtSec = now;
                                if (_lastClickedCardRewardFloor == floor && _lastClickedCardRewardBtnHash != 0)
                                {
                                    _skippedCardRewardKeys.Add(floor + "|" + _lastClickedCardRewardBtnHash);
                                }
                                if (_recordedCardRewardSkipKeys.Add(skipDedupKey))
                                {
                                    string skipAttrExtra = (p1CardSource == "alphadefect_onnx")
                                        ? (p1CardAttr ?? AlphaDefectMacroEngine.GetLastAttributionJson(p1Draft))
                                        : DeckSynergyEvaluator.GetLastDraftAttributionJson(p1Draft);
                                    MacroTraceRecorder.RecordDecision("P1", "card_reward", candIds, "SKIP", p1CardSource, skipAttrExtra);
                                    LearnedValueStore.RecordRunMacroDecision("card", "SKIP", floor);
                                }
                                nextActionAt = now + 1.0;
                                LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                    "[AiTeammate][AutoClimb] P1 skipping low-score card reward stage=2-force-close (bestScore={0:F1} skipThreshold={1:F1} deckSize={2})", bestScore, skipThreshold, p1DeckSize));
                                return true;
                            }
                        }
                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AutoClimb] P1 skip stage=3 fallback -> SelectCard(best) to prevent stall (deckSize={0})", p1DeckSize));
                    }
                    MethodInfo mSel = AccessTools.Method(t, "SelectCard", new Type[] { bestHolder.GetType() });
                    if (mSel != null)
                    {
                        nextActionAt = now + 1.0;
                        string chosenId = (bestCard != null && bestCard.Id != null && !string.IsNullOrEmpty(bestCard.Id.Entry)) ? bestCard.Id.Entry : "unknown";
                        string pickAttrExtra = (p1CardSource == "alphadefect_onnx")
                            ? (p1CardAttr ?? AlphaDefectMacroEngine.GetLastAttributionJson(p1Draft))
                            : DeckSynergyEvaluator.GetLastDraftAttributionJson(p1Draft);
                        MacroTraceRecorder.RecordDecision("P1", "card_reward", candIds, chosenId, p1CardSource, pickAttrExtra);
                        LearnedValueStore.RecordRunMacroDecision("card", chosenId, floor);
                        LogInfo(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AutoClimb] P1 picked best card={0} score={1:F1} from {2} candidates",
                            chosenId, bestScore, totalCount));
                        mSel.Invoke(top, new object[] { bestHolder });
                        return true;
                    }
                }
            }

            // 4. NRewardsScreen: claim all Gold/Relic/Card/(open-slot Potion) rewards BEFORE clicking Proceed
            if (t.Name == "NRewardsScreen")
            {
                int screenHash = top.GetHashCode();
                if (_lastRewardsScreenHash != screenHash)
                {
                    _lastRewardsScreenHash = screenHash;
                    _rewardBtnClickCounts.Clear();
                    _skippedCardRewardKeys.Clear();
                    _lastClickedCardRewardBtnHash = 0;
                    _lastClickedCardRewardFloor = -1;
                }

                FieldInfo fBtns = AccessTools.Field(t, "_rewardButtons");
                System.Collections.IList rewardButtons = fBtns != null ? fBtns.GetValue(top) as System.Collections.IList : null;
                Player p1 = null;
                int rewardsFloor = 0;
                try
                {
                    RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    if (rs != null)
                    {
                        rewardsFloor = rs.TotalFloor;
                        if (rs.Players != null && rs.Players.Count >= 1) p1 = rs.Players[0];
                    }
                }
                catch { }
                TurnCoordinator.EnforceLocalPlayer1Identity("TryAutoAdvanceOverlayForTest.NRewardsScreen", p1 != null ? p1.NetId : 0);

                bool sawWrongOwnerReward = false;
                bool sawRewardClickError = false;
                if (rewardButtons != null)
                {
                    for (int i = 0; i < rewardButtons.Count; i++)
                    {
                        object btnObj = rewardButtons[i];
                        if (btnObj == null) continue;
                        GodotObject go = btnObj as GodotObject;
                        if (go != null && !GodotObject.IsInstanceValid(go)) continue;
                        Control ctrl = btnObj as Control;
                        if (ctrl != null && !ctrl.Visible) continue;

                        int btnHash = btnObj.GetHashCode();
                        int clicks;
                        if (_rewardBtnClickCounts.TryGetValue(btnHash, out clicks) && clicks >= 2) continue;

                        object rewardObj = null;
                        PropertyInfo pRew = AccessTools.Property(btnObj.GetType(), "Reward");
                        if (pRew != null) { try { rewardObj = pRew.GetValue(btnObj, null); } catch { } }
                        if (rewardObj == null)
                        {
                            FieldInfo fRew = AccessTools.Field(btnObj.GetType(), "_reward");
                            if (fRew != null) { try { rewardObj = fRew.GetValue(btnObj); } catch { } }
                        }

                        if (rewardObj != null && p1 != null)
                        {
                            PropertyInfo pRewPl = AccessTools.Property(rewardObj.GetType(), "Player");
                            Player rewPl = pRewPl != null ? pRewPl.GetValue(rewardObj, null) as Player : null;
                            if (rewPl != null && rewPl.NetId != p1.NetId)
                            {
                                sawWrongOwnerReward = true;
                                continue;
                            }
                        }

                        string rType = rewardObj != null ? rewardObj.GetType().Name : "Unknown";
                        bool isCardReward = rType.IndexOf("CardReward", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (isCardReward && _skippedCardRewardKeys.Contains(rewardsFloor + "|" + btnHash))
                        {
                            continue;
                        }
                        bool isPotion = rType.IndexOf("PotionReward", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool canClaim = !isPotion || (p1 != null && p1.HasOpenPotionSlots);
                        if (isPotion && !canClaim && p1 != null && p1.PotionSlots != null && rewardObj != null)
                        {
                            PropertyInfo pPot = AccessTools.Property(rewardObj.GetType(), "Potion");
                            PotionModel rewPot = pPot != null ? pPot.GetValue(rewardObj, null) as PotionModel : null;
                            if (rewPot != null && rewPot.Id != null)
                            {
                                string rewId = rewPot.Id.Entry;
                                if (rewId.IndexOf("FOUL_POTION", StringComparison.OrdinalIgnoreCase) < 0)
                                {
                                    double newScore = FlowCoordinator.EvaluateShopPotionScore(rewPot);
                                    PotionModel weakestPot = null;
                                    double weakestScore = double.MaxValue;
                                    for (int si = 0; si < p1.PotionSlots.Count; si++)
                                    {
                                        PotionModel held = p1.PotionSlots[si];
                                        if (held == null) continue;
                                        double hScore = FlowCoordinator.EvaluateShopPotionScore(held);
                                        if (hScore < weakestScore)
                                        {
                                            weakestScore = hScore;
                                            weakestPot = held;
                                        }
                                    }
                                    if (weakestPot != null && newScore >= weakestScore + 12.0)
                                    {
                                        try
                                        {
                                            p1.DiscardPotionInternal(weakestPot);
                                            canClaim = p1.HasOpenPotionSlots;
                                            LogInfo(string.Format("[AiTeammate][Potion] P1 swapped weak potion={0} ({1:F1}) for reward={2} ({3:F1})",
                                                weakestPot.Id != null ? weakestPot.Id.Entry : "unknown", weakestScore, rewId, newScore));
                                        }
                                        catch (Exception exSwap)
                                        {
                                            LogInfo("[AiTeammate][Potion] P1 reward swap deferred: " + exSwap.Message);
                                        }
                                    }
                                }
                            }
                        }
                        if (!canClaim) continue;

                        MethodInfo mClick = AccessTools.Method(btnObj.GetType(), "OnRelease")
                            ?? AccessTools.Method(btnObj.GetType(), "ForceClick");
                        if (mClick != null)
                        {
                            _rewardBtnClickCounts[btnHash] = clicks + 1;
                            if (isCardReward)
                            {
                                _lastClickedCardRewardBtnHash = btnHash;
                                _lastClickedCardRewardFloor = rewardsFloor;
                            }
                            nextActionAt = now + 1.0;
                            LogInfo("[AiTeammate][AutoClimb] Claiming reward type=" + rType + " btnHash=" + btnHash);
                            try
                            {
                                mClick.Invoke(btnObj, null);
                                return true;
                            }
                            catch (Exception exClick)
                            {
                                Exception rootEx = exClick.InnerException ?? exClick;
                                string msg = rootEx != null ? rootEx.Message : "";
                                if (rootEx is InvalidOperationException || msg.IndexOf("No native reward set state", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    sawRewardClickError = true;
                                    LogInfo("[AiTeammate][AutoClimb] NRewardsScreen click state error: " + msg);
                                    break;
                                }
                            }
                        }
                    }
                }

                FieldInfo fRewSet = AccessTools.Field(t, "_rewardsSet");
                object rewSetObj = fRewSet != null ? fRewSet.GetValue(top) : null;
                object rewSync = RunManager.Instance != null ? RunManager.Instance.RewardsSetSynchronizer : null;
                if (sawWrongOwnerReward || sawRewardClickError)
                {
                    TryEnsureLocalRewardsSetCompletedOrSkipped(rewSync, p1, rewSetObj, "rewards-owner-drift");
                }

                MethodInfo mProceed = AccessTools.Method(t, "OnProceedButtonPressed", new Type[] { typeof(NButton) });
                if (mProceed != null)
                {
                    nextActionAt = now + 1.2;
                    LogInfo("[AiTeammate][AutoClimb] NRewardsScreen all rewards claimed -> clicking Proceed");
                    try { mProceed.Invoke(top, new object[] { null }); } catch { }
                    TryEnsureLocalRewardsSetCompletedOrSkipped(rewSync, p1, rewSetObj, "rewards-proceed-cleanup");
                    if (stack.ScreenCount > 0 && stack.Peek() == top && top is MegaCrit.Sts2.Core.Nodes.Screens.Overlays.IOverlayScreen)
                    {
                        if (IsRewardsSetComplete(rewSync, rewSetObj, p1))
                        {
                            try
                            {
                                stack.Remove((MegaCrit.Sts2.Core.Nodes.Screens.Overlays.IOverlayScreen)top);
                                LogInfo("[AiTeammate][AutoClimb] Removed completed NRewardsScreen from NOverlayStack");
                            }
                            catch { }
                        }
                    }
                    TryEnsureActTransitionVotedByP2();
                    return true;
                }
            }

            // 5. NChooseABundleSelectionScreen (e.g. Scroll Boxes)
            if (t.Name == "NChooseABundleSelectionScreen")
            {
                FieldInfo fPrev = AccessTools.Field(t, "_bundlePreviewContainer");
                Control prev = fPrev != null ? fPrev.GetValue(top) as Control : null;
                if (prev != null && prev.Visible)
                {
                    MethodInfo mConf = AccessTools.Method(t, "ConfirmSelection", new Type[] { typeof(NButton) });
                    if (mConf != null)
                    {
                        nextActionAt = now + ActionDelay(1.0);
                        LogInfo("[AiTeammate][AutoTest] Confirming bundle on NChooseABundleSelectionScreen");
                        mConf.Invoke(top, new object[] { null });
                        return true;
                    }
                }
                FieldInfo fRow = AccessTools.Field(t, "_bundleRow");
                Control row = fRow != null ? fRow.GetValue(top) as Control : null;
                if (row != null)
                {
                    foreach (Node ch in row.GetChildren())
                    {
                        if (ch != null && ch.GetType().Name.Contains("CardBundle"))
                        {
                            MethodInfo mClick = AccessTools.Method(t, "OnBundleClicked", new Type[] { ch.GetType() });
                            if (mClick != null)
                            {
                                nextActionAt = now + ActionDelay(0.8);
                                LogInfo("[AiTeammate][AutoTest] Clicking bundle on NChooseABundleSelectionScreen");
                                mClick.Invoke(top, new object[] { ch });
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private static T FindNodeOfType<T>(Node root) where T : Node
        {
            if (root == null || !GodotObject.IsInstanceValid(root)) return null;
            if (root is T) return (T)root;
            foreach (Node child in root.GetChildren())
            {
                T found = FindNodeOfType<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        private static int _thirdPartyMultiControlLoadedCache = -1;
        private static int _thirdPartyMultiControlDormantLogged = 0;

        public static bool IsThirdPartyMultiControlLoaded()
        {
            int cached = System.Threading.Volatile.Read(ref _thirdPartyMultiControlLoadedCache);
            if (cached >= 0)
            {
                if (cached == 1 && System.Threading.Interlocked.CompareExchange(ref _thirdPartyMultiControlDormantLogged, 1, 0) == 0)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Detected third-party LocalMultiControl mod; local multi-control & multiplayer submenu buttons dormant.");
                }
                return cached == 1;
            }
            bool detected = false;
            try
            {
                var ctxType = AccessTools.TypeByName("LocalMultiControl.Scripts.Runtime.LocalSelfCoopContext");
                if (ctxType != null)
                {
                    var svcType = AccessTools.TypeByName("LocalMultiControl.Scripts.Runtime.LocalLoopbackHostGameService");
                    detected = svcType != null && svcType.GetMethod("get_ConnectedPeers") != null;
                }
            }
            catch
            {
                detected = false;
            }
            System.Threading.Volatile.Write(ref _thirdPartyMultiControlLoadedCache, detected ? 1 : 0);
            if (detected && System.Threading.Interlocked.CompareExchange(ref _thirdPartyMultiControlDormantLogged, 1, 0) == 0)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Detected third-party LocalMultiControl mod; local multi-control & multiplayer submenu buttons dormant.");
            }
            return detected;
        }

        /// <summary>
        /// Directive #5.177 Task 1: TRUE only while THIS mod itself is driving a LOCAL loopback duo
        /// host (P1 + AI P2 in the same process). This is the authoritative "not a real remote room"
        /// signal for ObserverMode: the loopback host uses the REAL NetHostGameService, so
        /// RunManager.IsSingleplayerOrFakeMultiplayer is false and the old detection mistook our own
        /// local human-vs-AI duo for a remote Steam lobby and dropped every AI/AutoClimb path.
        /// Also true for the env-driven auto-test / dual-AI climb runs while a loopback host is live
        /// (it may not have flipped IsConnected yet on the very first lobby frame).
        /// </summary>
        public static bool IsLocalDuoHostActive
        {
            get
            {
                try
                {
                    if (_activeHost != null && _activeHost.IsConnected) return true;
                    if (_activeHost != null && IsDualAiTestEnv()) return true;
                    // Double insurance: the run's net service IS our loopback host service even when
                    // the static field was reset (save/load, act transition, scene reload).
                    try
                    {
                        if (RunManager.Instance != null) return IsLocalLoopbackNetService(RunManager.Instance.NetService);
                    }
                    catch { }
                    return false;
                }
                catch { return false; }
            }
        }

        private static readonly long DualAiEnvCacheTtlTicks = Math.Max(1L, (long)(System.Diagnostics.Stopwatch.Frequency * 1.0));
        private static long _dualAiEnvCacheTicks = 0L;
        private static volatile bool _hasDualAiEnvCache = false;
        private static volatile bool _dualAiEnvCachedVal = false;
        public static int DualAiEnvReadCount = 0;

        public static void InvalidateDualAiTestEnvCache()
        {
            _hasDualAiEnvCache = false;
            _dualAiEnvCacheTicks = 0L;
        }

        /// <summary>#5.177: env flags that mark an automated local-duo (AI P2) test run (1.0s TTL cached).</summary>
        public static bool IsDualAiTestEnv()
        {
            long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_hasDualAiEnvCache && nowTicks >= _dualAiEnvCacheTicks && (nowTicks - _dualAiEnvCacheTicks) < DualAiEnvCacheTtlTicks)
            {
                return _dualAiEnvCachedVal;
            }
            bool val = false;
            try
            {
                System.Threading.Interlocked.Increment(ref DualAiEnvReadCount);
                val = System.Environment.GetEnvironmentVariable("AITEAMMATE_AUTO_TEST_DUO") == "1"
                    || System.Environment.GetEnvironmentVariable("AITEAMMATE_DUAL_AI_AUTOCLIMB") == "1"
                    || System.Environment.GetEnvironmentVariable("AITEAMMATE_DUAL_AI_CLIMB") == "1";
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Env] IsDualAiTestEnv read failed: " + ex.Message);
                val = false;
            }
            _dualAiEnvCachedVal = val;
            _dualAiEnvCacheTicks = nowTicks;
            _hasDualAiEnvCache = true;
            return val;
        }

        /// <summary>
        /// #5.177: TRUE when the given INetGameService is the loopback host service this mod created
        /// (LocalLoopbackTestNetHost), i.e. a local human + AI duo rather than a real remote lobby.
        /// </summary>
        public static bool IsLocalLoopbackNetService(object netService)
        {
            try
            {
                NetHostGameService svc = netService as NetHostGameService;
                if (svc == null) return false;
                return svc.NetHost is LocalLoopbackTestNetHost;
            }
            catch { return false; }
        }

        public static bool IsActive
        {
            get
            {
                if (IsThirdPartyMultiControlLoaded()) return false;
                if (IsLocalDuoHostActive) return true;
                if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return true;
                return false;
            }
        }

        public static ulong HostNetId
        {
            get { return _activeHost != null ? _activeHost.HostNetId : DefaultHostNetId; }
        }

        public static ulong BotNetId
        {
            get { return _activeHost != null ? _activeHost.BotNetId : DefaultBotNetId; }
        }

        public static ulong CurrentSenderId
        {
            get { return _currentSenderId; }
            set { _currentSenderId = value; }
        }

        public static CharacterModel SelectedBotCharacter
        {
            get
            {
                if (_selectedBotCharacter == null)
                {
                    try { _selectedBotCharacter = ModelDb.Character<Silent>(); } catch { }
                }
                return _selectedBotCharacter;
            }
            set
            {
                _selectedBotCharacter = value;
                if (_activeHost != null)
                {
                    _activeHost.BotCharacter = value;
                }
            }
        }

        private static void TryInstallPatch(string tag, Action patchAction)
        {
            if (patchAction == null) return;
            try
            {
                patchAction();
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] Patch failed (" + tag + "): " + ex.Message);
            }
        }

        public static void Init(Harmony harmony)
        {
            if (_hooksInstalled) return;
            _hooksInstalled = true;

            if (harmony == null)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] Init called with null Harmony instance; attaching ticker only.");
                try { EnsureTickerAttached(); }
                catch (Exception exTicker)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] EnsureTickerAttached failed: " + exTicker.Message);
                }
                return;
            }

            bool thirdPartyMultiControl = IsThirdPartyMultiControlLoaded();
            if (thirdPartyMultiControl)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Third-party LocalMultiControl detected; sleeping local multi-control submenu only (keeping real multiplayer lobby host bridge active).");
            }

            TryInstallPatch("CharacterSelect.InitializeMultiplayerAsHost", delegate
            {
                MethodInfo mCharInitHost = AccessTools.Method(
                    typeof(NCharacterSelectScreen),
                    "InitializeMultiplayerAsHost",
                    new Type[] { typeof(INetGameService), typeof(int) });
                if (mCharInitHost == null)
                {
                    mCharInitHost = AccessTools.Method(typeof(NCharacterSelectScreen), "InitializeMultiplayerAsHost");
                    if (mCharInitHost != null)
                    {
                        BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] InitializeMultiplayerAsHost matched via fallback overload lookup: " + mCharInitHost.ToString());
                    }
                    else
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] Failed to resolve NCharacterSelectScreen.InitializeMultiplayerAsHost for patching!");
                    }
                }
                if (mCharInitHost != null)
                {
                    harmony.Patch(mCharInitHost, null, new HarmonyMethod(typeof(LocalDuoHost), "CharacterSelectInitHostPostfix"));
                }
            });

            if (thirdPartyMultiControl)
            {
                try { EnsureTickerAttached(); }
                catch (Exception exTicker)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] EnsureTickerAttached failed: " + exTicker.Message);
                }
                try { HybridMultiplayerHostBridge.InstallPatches(harmony); }
                catch (Exception exHybrid)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] HybridMultiplayerHostBridge.InstallPatches failed: " + exHybrid.Message);
                }
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Real multiplayer HybridMultiplayerHostBridge initialized alongside LocalMultiControl.");
                return;
            }

            TryInstallPatch("NGame._Ready", delegate
            {
                MethodInfo mGameReady = AccessTools.Method(typeof(NGame), "_Ready");
                if (mGameReady != null)
                {
                    harmony.Patch(mGameReady, null, new HarmonyMethod(typeof(LocalDuoHost), "MainMenuOrGameReadyPostfix"));
                }
            });

            TryInstallPatch("NMainMenu._Ready", delegate
            {
                MethodInfo mMainMenuReady = AccessTools.Method(typeof(NMainMenu), "_Ready");
                if (mMainMenuReady != null)
                {
                    harmony.Patch(mMainMenuReady, null, new HarmonyMethod(typeof(LocalDuoHost), "MainMenuOrGameReadyPostfix"));
                }
            });

            TryInstallPatch("NMultiplayerSubmenu._Ready", delegate
            {
                MethodInfo mReady = AccessTools.Method(typeof(NMultiplayerSubmenu), "_Ready");
                if (mReady != null)
                {
                    harmony.Patch(mReady, null, new HarmonyMethod(typeof(LocalDuoHost), "MultiplayerSubmenuReadyPostfix"));
                }
            });

            TryInstallPatch("NMultiplayerSubmenu.UpdateButtons", delegate
            {
                MethodInfo mUpdateBtns = AccessTools.Method(typeof(NMultiplayerSubmenu), "UpdateButtons");
                if (mUpdateBtns != null)
                {
                    harmony.Patch(mUpdateBtns, null, new HarmonyMethod(typeof(LocalDuoHost), "MultiplayerSubmenuUpdateButtonsPostfix"));
                }
            });

            TryInstallPatch("NCharacterSelectScreen._Ready", delegate
            {
                MethodInfo mCharReady = AccessTools.Method(typeof(NCharacterSelectScreen), "_Ready");
                if (mCharReady != null)
                {
                    harmony.Patch(mCharReady, null, new HarmonyMethod(typeof(LocalDuoHost), "CharacterSelectReadyPostfix"));
                }
            });

            TryInstallPatch("RewardsSetSynchronizer.BeginRewardsSet", delegate
            {
                MethodInfo mRewardsBegin = AccessTools.Method(typeof(RewardsSetSynchronizer), "BeginRewardsSet");
                if (mRewardsBegin != null)
                {
                    harmony.Patch(mRewardsBegin, null, new HarmonyMethod(typeof(LocalDuoHost), "BeginRewardsSetPostfix"));
                }
            });

            TryInstallPatch("PlayerChoiceSynchronizer.WaitForRemoteChoice", delegate
            {
                MethodInfo mWaitRemote = AccessTools.Method(typeof(PlayerChoiceSynchronizer), "WaitForRemoteChoice");
                if (mWaitRemote != null)
                {
                    harmony.Patch(mWaitRemote, new HarmonyMethod(typeof(LocalDuoHost), "WaitForRemoteChoicePrefix"), null);
                }
            });

            TryInstallPatch("EventSynchronizer.PlayerVotedForSharedOptionIndex", delegate
            {
                MethodInfo mSharedVote = AccessTools.Method(typeof(EventSynchronizer), "PlayerVotedForSharedOptionIndex");
                if (mSharedVote != null)
                {
                    harmony.Patch(mSharedVote, null, new HarmonyMethod(typeof(LocalDuoHost), "SharedEventVotedPostfix"));
                }
            });

            // Directive #5.163: clamp again on the RECEIVING side. During a DenseVegetation page
            // transition P1 can still be on a 2-option page while P2's active page exposes only
            // option 0; the mirrored vote must never reach vanilla with index 1.
            TryInstallPatch("EventSynchronizer.HandleVotedForSharedEventOptionMessage", delegate
            {
                MethodInfo mHandleSharedVote = AccessTools.Method(typeof(EventSynchronizer), "HandleVotedForSharedEventOptionMessage");
                if (mHandleSharedVote != null)
                {
                    harmony.Patch(mHandleSharedVote, new HarmonyMethod(typeof(LocalDuoHost), "HandleVotedForSharedEventOptionPrefix"), null);
                }
            });

            TryInstallPatch("EventSynchronizer.BeginEvent", delegate
            {
                MethodInfo mEventBegin = AccessTools.Method(typeof(EventSynchronizer), "BeginEvent");
                if (mEventBegin != null)
                {
                    harmony.Patch(mEventBegin, null, new HarmonyMethod(typeof(LocalDuoHost), "BeginEventPostfix"));
                }
            });

            TryInstallPatch("RunManager.CleanUp", delegate
            {
                MethodInfo mCleanUp = AccessTools.Method(typeof(RunManager), "CleanUp", new Type[] { typeof(bool) });
                if (mCleanUp != null)
                {
                    harmony.Patch(mCleanUp, null, new HarmonyMethod(typeof(LocalDuoHost), "RunCleanUpPostfix"));
                }
            });

            TryInstallPatch("RunManager.AbandonInternal", delegate
            {
                MethodInfo mAbandon = AccessTools.Method(typeof(RunManager), "AbandonInternal");
                if (mAbandon != null)
                {
                    harmony.Patch(mAbandon, null, new HarmonyMethod(typeof(LocalDuoHost), "RunAbandonInternalPostfix"));
                }
            });

            TryInstallPatch("NGameOverScreen.ReturnToMainMenu", delegate
            {
                MethodInfo mGameOverRet = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen.NGameOverScreen), "ReturnToMainMenu", Type.EmptyTypes);
                if (mGameOverRet != null)
                {
                    harmony.Patch(mGameOverRet, new HarmonyMethod(typeof(LocalDuoHost), "GameOverReturnToMainMenuPrefix"), null);
                }
            });

            TryInstallPatch("CombatManager.SetReadyToBeginEnemyTurn", delegate
            {
                MethodInfo mReadyEnemyTurn = AccessTools.Method(typeof(CombatManager), "SetReadyToBeginEnemyTurn", new Type[] { typeof(Player), typeof(Func<Task>) });
                if (mReadyEnemyTurn != null)
                {
                    harmony.Patch(mReadyEnemyTurn, new HarmonyMethod(typeof(LocalDuoHost), "SetReadyToBeginEnemyTurnPrefix"), null);
                }
            });

            TryInstallPatch("RunManager.CanonicalizeSave", delegate
            {
                MethodInfo mCanonicalize = AccessTools.Method(typeof(RunManager), "CanonicalizeSave", new Type[] { typeof(SerializableRun), typeof(ulong) });
                if (mCanonicalize != null)
                {
                    harmony.Patch(mCanonicalize, new HarmonyMethod(typeof(LocalDuoHost), "CanonicalizeSavePrefix"), null);
                }
            });

            TryInstallPatch("NMultiplayerSubmenu.StartHost", delegate
            {
                MethodInfo mStartHost = AccessTools.Method(typeof(NMultiplayerSubmenu), "StartHost", new Type[] { typeof(SerializableRun) });
                if (mStartHost != null)
                {
                    harmony.Patch(mStartHost, new HarmonyMethod(typeof(LocalDuoHost), "MultiplayerSubmenuStartHostPrefix"), null);
                }
            });

            TryInstallPatch("LocManager.SmartFormat", delegate
            {
                int sfPatched = 0;
                MethodInfo mGetFormattedText = AccessTools.Method(typeof(MegaCrit.Sts2.Core.Localization.LocString), "GetFormattedText");
                if (mGetFormattedText != null)
                {
                    LocManagerSmartFormatThreadSafePatch.SetOriginalGetFormattedText(mGetFormattedText);
                    harmony.Patch(
                        mGetFormattedText,
                        new HarmonyMethod(typeof(LocManagerSmartFormatThreadSafePatch), "PrefixGetFormattedText"));
                    sfPatched++;
                }
                Type sfType = AccessTools.TypeByName("SmartFormat.SmartFormatter");
                if (sfType != null)
                {
                    MethodInfo[] sfMethods = sfType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < sfMethods.Length; i++)
                    {
                        if (sfMethods[i].Name == "Format" && sfMethods[i].ReturnType == typeof(string))
                        {
                            ParameterInfo[] ps = sfMethods[i].GetParameters();
                            if (ps.Length == 2 && ps[0].ParameterType == typeof(string))
                            {
                                LocManagerSmartFormatThreadSafePatch.SetOriginalSmartFormatterFormat(sfMethods[i]);
                                harmony.Patch(
                                    sfMethods[i],
                                    new HarmonyMethod(typeof(LocManagerSmartFormatThreadSafePatch), "PrefixSmartFormatterFormat"));
                                sfPatched++;
                                break;
                            }
                        }
                    }
                }
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Hooked LocManager.SmartFormat thread-safety lock (" + sfPatched + " target(s)).");
            });

            TryInstallPatch("PeerInputSynchronizer.SyncLocalMousePos", delegate
            {
                Type peerSyncType = typeof(MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput.PeerInputSynchronizer);
                MethodInfo mSyncMouse = AccessTools.Method(peerSyncType, "SyncLocalMousePos");
                if (mSyncMouse != null)
                {
                    harmony.Patch(mSyncMouse,
                        new HarmonyMethod(typeof(LocalDuoHost), "SyncLocalMousePosPrefix"),
                        null, null,
                        new HarmonyMethod(typeof(LocalDuoHost), "SyncLocalMousePosFinalizer"));
                }
            });

            try { EnsureTickerAttached(); }
            catch (Exception exTicker)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] EnsureTickerAttached failed: " + exTicker.Message);
            }
            try { HybridMultiplayerHostBridge.InstallPatches(harmony); }
            catch (Exception exHybrid)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] HybridMultiplayerHostBridge.InstallPatches failed: " + exHybrid.Message);
            }
            BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Clean-Room LocalDuoHost Phase 1 initialized.");
        }

        public static void MainMenuOrGameReadyPostfix()
        {
            // Directive v1.6.1-PR3-LocalDuoStateReset:
            // Clean up any lingering LocalDuo loopback host state when returning to the main menu
            // (zero intrusion when _activeHost is null, i.e. 1P / pure multiplayer / observer mode).
            if (_activeHost != null && (RunManager.Instance == null || !RunManager.Instance.IsInProgress))
            {
                DeactivateForRealMultiplayerOrMenu("MainMenuOrGameReady");
            }

            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            if (_tickerAttached) return;
            try
            {
                Callable.From(delegate { EnsureTickerAttached(); }).CallDeferred();
            }
            catch
            {
                EnsureTickerAttached();
            }
        }

        public static void EnsureTickerAttached()
        {
            if (_tickerAttached) return;
            try
            {
                SceneTree tree = Engine.GetMainLoop() as SceneTree;
                if (tree == null) return;
                Callable cb = Callable.From(TickDelegate);
                if (!tree.IsConnected(SceneTree.SignalName.ProcessFrame, cb))
                {
                    tree.Connect(SceneTree.SignalName.ProcessFrame, cb);
                }
                _tickerAttached = true;
                GD.Print("[AiTeammate][LocalDuo] Connected SceneTree.ProcessFrame ticker.");
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] EnsureTickerAttached warning: " + ex.Message);
            }
        }

        internal static bool IsActiveLocalDuoLobby(StartRunLobby lobby)
        {
            if (lobby == null) return false;
            lock (_stateResetLock)
            {
                return _activeLobby != null && object.ReferenceEquals(_activeLobby, lobby);
            }
        }

        internal static bool HasLingeringHostWithoutRun()
        {
            lock (_stateResetLock)
            {
                if (_activeHost == null) return false;
            }
            return RunManager.Instance == null || !RunManager.Instance.IsInProgress;
        }

        /// <summary>
        /// Directive v1.6.1-PR3-LocalDuoStateReset:
        /// Idempotent, thread-safe cleanup of LocalDuo loopback host state when leaving a LocalDuo
        /// lobby/run back to the main menu or entering a real Steam/ENet NetHostGameService.
        /// Never touches an active LocalDuo run unless the caller confirms exit or real-MP entry.
        /// </summary>
        public static void DeactivateForRealMultiplayerOrMenu(string reason)
        {
            LocalLoopbackTestNetHost hostToStop = null;
            bool hadState = false;
            lock (_stateResetLock)
            {
                if (_activeHost != null)
                {
                    hostToStop = _activeHost;
                    hadState = true;
                }
                if (_activeService != null || _activeLobby != null || _currentSenderId != DefaultHostNetId)
                {
                    hadState = true;
                }
                _activeHost = null;
                _activeService = null;
                _activeLobby = null;
                _currentSenderId = DefaultHostNetId;
                _resolvedChoiceIds.Clear();
                _resolvedChoiceKeys.Clear();
                _handledRewardsSetIds.Clear();
                _resolvedChoiceKeys.Clear();
                _resolvedChoiceIds.Clear();
                _lastVulnYieldHoldRound = -1;
                _cachedEnemyTurnAction = null;
                _cachedEnemyTurnRound = -1;
            }

            if (!hadState)
            {
                return;
            }

            if (hostToStop != null)
            {
                try
                {
                    hostToStop.StopHost(NetError.Quit, true);
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] DeactivateForRealMultiplayerOrMenu StopHost error (" + (reason ?? "unknown") + "): " + ex.Message);
                }
            }

            try
            {
                ClearP2PendingChoices("DeactivateForRealMultiplayerOrMenu:" + (reason ?? "unknown"));
            }
            catch (Exception exClear)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] DeactivateForRealMultiplayerOrMenu ClearP2PendingChoices error: " + exClear.Message);
            }

            try
            {
                LocalSquadManager5_209.ResetCombatTurnPipeline();
            }
            catch (Exception exSquad)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] DeactivateForRealMultiplayerOrMenu ResetCombatTurnPipeline error: " + exSquad.Message);
            }

            ObserverMode.InvalidateCache();

            BattleTraceRecorder.SafePrint("[AiTeammate][LocalDuo] Deactivated LocalDuo host state reason=" + (reason ?? "unknown") + " stoppedHost=" + (hostToStop != null));
        }

        internal static void NotifyHostStopped(LocalLoopbackTestNetHost host)
        {
            lock (_stateResetLock)
            {
                if (object.ReferenceEquals(_activeHost, host))
                {
                    _activeHost = null;
                    _activeService = null;
                    _activeLobby = null;
                    _currentSenderId = DefaultHostNetId;
                }
            }
        }

        public static string GetPlayerDisplayName(ulong netId)
        {
            if (netId == HostNetId) return "P1 (You)";
            if (netId == BotNetId) return "P2 (AI)";
            return "Player " + netId;
        }

        internal static bool IsGodotNativeLoaded()
        {
            try
            {
                Assembly entry = Assembly.GetEntryAssembly();
                if (entry != null)
                {
                    string name = entry.GetName().Name ?? "";
                    if (name.StartsWith("test", StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
            catch { }
            return true;
        }

        internal static void LogInfo(string msg)
        {
            if (IsGodotNativeLoaded()) GD.Print(msg);
            else Console.WriteLine(msg);
        }

        public static PeerVersionInfo GetSafeLocalVersion()
        {
            if (IsGodotNativeLoaded())
            {
                try { return PeerVersionInfo.LocalDefault(); } catch { }
            }
            return new PeerVersionInfo
            {
                version = "0.113.0",
                gameplayAffectingMods = new List<string>(),
                otherMods = new List<string>()
            };
        }

        /// <summary>
        /// Creates a fresh NetHostGameService backed by LocalLoopbackTestNetHost (zero external transport).
        /// Useful both for live menu launch and headless offline unit tests.
        /// </summary>
        public static NetHostGameService CreateLoopbackHostService(out LocalLoopbackTestNetHost host, int maxPlayers)
        {
            NetHostGameService service = new NetHostGameService(GetSafeLocalVersion());
            int clamped = LocalSquadManager5_209.ClampSquadSize(maxPlayers);
            host = new LocalLoopbackTestNetHost(service, DefaultHostNetId, LocalSquadManager5_209.GetBotNetIds(clamped));
            if (_selectedBotCharacter != null)
            {
                host.BotCharacter = _selectedBotCharacter;
            }
            foreach (var kv in _selectedBotCharacters)
            {
                if (kv.Value != null)
                {
                    host.SetBotCharacter(kv.Key, kv.Value);
                }
            }
            Task<NetErrorInfo?> startTask = service.StartTestHost(host, clamped);
            if (startTask != null && startTask.IsFaulted && startTask.Exception != null)
            {
                throw startTask.Exception.InnerException ?? startTask.Exception;
            }
            return service;
        }

        public static bool StartLocalDuoLobby(NSubmenuStack stack)
        {
            try
            {
                if (IsThirdPartyMultiControlLoaded())
                {
                    GD.Print("[AiTeammate][LocalDuo] Ignored StartLocalDuoLobby because LocalMultiControl is loaded.");
                    return false;
                }
                if (stack == null)
                {
                    GD.PrintErr("[AiTeammate][LocalDuo] StartLocalDuoLobby failed: NSubmenuStack is null");
                    return false;
                }

                EnsureTickerAttached();
                HextechCompatBridge.EnsureHooksInstalledIfLoaded();

                // Directive #5.109: Never delete a valid LocalDuo multiplayer save on button click; resume it instead!
                try
                {
                    if (SaveManager.Instance != null && SaveManager.Instance.HasMultiplayerRunSave)
                    {
                        var loadRes = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1UL);
                        if (loadRes != null && loadRes.Success && loadRes.SaveData != null && IsLocalDuoSave(loadRes.SaveData))
                        {
                            GD.Print("[AiTeammate][LocalDuo] Existing LocalDuo save detected -> resuming via StartLoadedLocalDuoRunWithStack.");
                            return StartLoadedLocalDuoRunWithStack(stack, loadRes.SaveData);
                        }
                    }
                }
                catch (Exception exSave)
                {
                    GD.PrintErr("[AiTeammate][LocalDuo] Save check warning in StartLocalDuoLobby: " + exSave.Message);
                }

                int squadSize = LocalSquadManager5_209.ResolveSquadSize();
                LocalLoopbackTestNetHost host;
                NetHostGameService service = CreateLoopbackHostService(out host, squadSize);
                _activeHost = host;
                _activeService = service;
                ObserverMode.InvalidateCache();
                _currentSenderId = host.HostNetId;
                _resolvedChoiceIds.Clear(); _resolvedChoiceKeys.Clear();
                _handledRewardsSetIds.Clear();
                LocalSquadManager5_209.ResetCombatTurnPipeline();

                NCharacterSelectScreen charScreen = stack.GetSubmenuType<NCharacterSelectScreen>();
                if (charScreen == null)
                {
                    GD.PrintErr("[AiTeammate][LocalDuo] Failed to obtain NCharacterSelectScreen from NSubmenuStack.");
                    return false;
                }

                charScreen.InitializeMultiplayerAsHost(service, squadSize);
                stack.Push(charScreen);

                _activeLobby = charScreen.Lobby;
                host.SimulateBotConnected();
                host.DrainBotOutbound();

                GD.Print(string.Format("[AiTeammate][LocalDuo] Lobby ready ({0}P)! HostNetId={1} BotNetIds={2} BotChar={3}",
                    squadSize, host.HostNetId, string.Join(",", host.BotNetIds), host.BotCharacter != null ? host.BotCharacter.Id.Entry : "none"));
                return true;
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] StartLocalDuoLobby error: " + ex);
                return false;
            }
        }

        // --- Harmony UI & Lobby Postfixes ---

        public static float ComputeMultiplayerSubmenuButtonTargetWidth(
            float viewportWidth,
            int visibleButtonCount,
            float defaultButtonWidth,
            float minButtonWidth,
            float hSeparation,
            float horizontalMargin)
        {
            if (visibleButtonCount <= 0) return defaultButtonWidth;
            if (viewportWidth <= 0f) return defaultButtonWidth;
            float totalGap = (visibleButtonCount > 1) ? ((float)(visibleButtonCount - 1) * Math.Max(0f, hSeparation)) : 0f;
            float usableWidth = viewportWidth - Math.Max(0f, horizontalMargin) - totalGap;
            if (usableWidth <= 0f) return minButtonWidth;
            float perButton = usableWidth / (float)visibleButtonCount;
            if (perButton >= defaultButtonWidth) return defaultButtonWidth;
            if (perButton < minButtonWidth) return minButtonWidth;
            return (float)Math.Floor(perButton);
        }

        private static void AdjustMultiplayerSubmenuButtonWidths(NMultiplayerSubmenu submenu, Control container)
        {
            if (container == null || !GodotObject.IsInstanceValid(container)) return;
            try
            {
                List<Control> visibleButtons = new List<Control>();
                float defaultButtonWidth = 362f;
                int childCount = container.GetChildCount();
                for (int i = 0; i < childCount; i++)
                {
                    Control btn = container.GetChild(i) as Control;
                    if (btn == null || !GodotObject.IsInstanceValid(btn) || !btn.Visible) continue;
                    visibleButtons.Add(btn);
                    float origW;
                    if (btn.HasMeta("_ai_orig_min_w"))
                    {
                        origW = (float)btn.GetMeta("_ai_orig_min_w").AsDouble();
                    }
                    else
                    {
                        origW = btn.CustomMinimumSize.X > 1f ? btn.CustomMinimumSize.X : (btn.Size.X > 1f ? btn.Size.X : 362f);
                        btn.SetMeta("_ai_orig_min_w", (double)origW);
                    }
                    if (origW > defaultButtonWidth) defaultButtonWidth = origW;
                }
                if (visibleButtons.Count == 0) return;

                float viewportWidth = 1920f;
                try
                {
                    Vector2 vpSize = container.GetViewportRect().Size;
                    if (vpSize.X <= 1f && submenu != null && GodotObject.IsInstanceValid(submenu))
                    {
                        vpSize = submenu.GetViewportRect().Size;
                    }
                    if (vpSize.X > 1f) viewportWidth = vpSize.X;
                }
                catch { }

                float sep = 16f;
                try
                {
                    if (container.HasThemeConstant("separation"))
                    {
                        int themeSep = container.GetThemeConstant("separation");
                        if (themeSep >= 0) sep = (float)themeSep;
                    }
                }
                catch { }

                float targetWidth = ComputeMultiplayerSubmenuButtonTargetWidth(viewportWidth, visibleButtons.Count, defaultButtonWidth, 240f, sep, 120f);
                for (int i = 0; i < visibleButtons.Count; i++)
                {
                    Control btn = visibleButtons[i];
                    float origW = btn.HasMeta("_ai_orig_min_w") ? (float)btn.GetMeta("_ai_orig_min_w").AsDouble() : defaultButtonWidth;
                    float appliedW = Math.Min(origW, targetWidth);
                    Vector2 minSz = btn.CustomMinimumSize;
                    if (Math.Abs(minSz.X - appliedW) > 0.5f)
                    {
                        btn.CustomMinimumSize = new Vector2(appliedW, minSz.Y);
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] AdjustMultiplayerSubmenuButtonWidths error: " + ex.Message);
            }
        }

        private static NSubmenuButton EnsureLocalSquadSizeButton(Control container, NSubmenuButton templateBtn, NSubmenuButton duoBtn)
        {
            if (container == null || !GodotObject.IsInstanceValid(container)) return null;
            NSubmenuButton sizeBtn = container.GetNodeOrNull<NSubmenuButton>("LocalSquadSizeButton");
            if (sizeBtn != null && GodotObject.IsInstanceValid(sizeBtn))
            {
                sizeBtn.Visible = true;
                ApplySquadSizeButtonText(sizeBtn);
                return sizeBtn;
            }
            NSubmenuButton srcBtn = (templateBtn != null && GodotObject.IsInstanceValid(templateBtn)) ? templateBtn : duoBtn;
            if (srcBtn == null || !GodotObject.IsInstanceValid(srcBtn)) return null;

            sizeBtn = srcBtn.Duplicate((int)(Node.DuplicateFlags.Groups | Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation)) as NSubmenuButton;
            if (sizeBtn == null) return null;

            sizeBtn.Name = "LocalSquadSizeButton";
            sizeBtn.Visible = true;
            container.AddChild(sizeBtn);
            int targetIdx = 1;
            if (duoBtn != null && GodotObject.IsInstanceValid(duoBtn) && duoBtn.GetParent() == container)
            {
                targetIdx = duoBtn.GetIndex() + 1;
            }
            if (targetIdx < container.GetChildCount())
            {
                container.MoveChild(sizeBtn, targetIdx);
            }
            ApplySquadSizeButtonText(sizeBtn);
            NSubmenuButton sizeRef = sizeBtn;
            NSubmenuButton duoRef = duoBtn;
            sizeBtn.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(delegate(NButton _)
            {
                LocalSquadManager5_209.CycleConfiguredSquadSize();
                ApplySquadSizeButtonText(sizeRef);
                if (duoRef != null && GodotObject.IsInstanceValid(duoRef))
                {
                    ApplyDuoButtonText(duoRef);
                }
            }));
            return sizeBtn;
        }

        public static void MultiplayerSubmenuReadyPostfix(NMultiplayerSubmenu __instance)
        {            if (ObserverMode.ObserverOnlyModeRaw) return;  // #5.184 P0 zero-intrusion (manual observer only)

            try
            {
                if (__instance == null || IsThirdPartyMultiControlLoaded()) return;
                EnsureTickerAttached();

                Control container = __instance.GetNodeOrNull<Control>("ButtonContainer");
                NSubmenuButton hostBtn = __instance.GetNodeOrNull<NSubmenuButton>("ButtonContainer/HostButton");
                if (container == null || hostBtn == null)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] NMultiplayerSubmenu missing ButtonContainer or HostButton.");
                    return;
                }

                NSubmenuButton duoBtn = container.GetNodeOrNull<NSubmenuButton>("LocalDuoButton");
                if (duoBtn == null)
                {
                    // Duplicate without DuplicateFlags.Signals (1) so HostButton's OnHostPressed signal is NOT copied!
                    duoBtn = hostBtn.Duplicate((int)(Node.DuplicateFlags.Groups | Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation)) as NSubmenuButton;
                    if (duoBtn == null)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] Failed to duplicate HostButton.");
                        return;
                    }

                    duoBtn.Name = "LocalDuoButton";
                    duoBtn.Visible = true;

                    // Place right before HostButton or at index 0 for immediate visibility
                    container.AddChild(duoBtn);
                    container.MoveChild(duoBtn, 0);

                    // Override label text cleanly
                    ApplyDuoButtonText(duoBtn);

                    // Wire press handler (resolve _stack at click time since SetStack runs after _Ready)
                    NMultiplayerSubmenu submenuRef = __instance;
                    duoBtn.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(delegate(NButton _)
                    {
                        GD.Print("[AiTeammate][LocalDuo] LocalDuoButton clicked!");
                        NSubmenuStack stack = null;
                        if (submenuRef != null && GodotObject.IsInstanceValid(submenuRef))
                        {
                            FieldInfo fStack = AccessTools.Field(typeof(NSubmenu), "_stack");
                            if (fStack != null) stack = fStack.GetValue(submenuRef) as NSubmenuStack;
                            if (stack == null) stack = submenuRef.GetParent() as NSubmenuStack;
                        }
                        if (stack == null && NGame.Instance != null && NGame.Instance.MainMenu != null)
                        {
                            stack = NGame.Instance.MainMenu.SubmenuStack;
                        }
                        StartLocalDuoLobby(stack);
                    }));

                    _localDuoButton = duoBtn;
                }
                else
                {
                    duoBtn.Visible = true;
                    ApplyDuoButtonText(duoBtn);
                    _localDuoButton = duoBtn;
                }

                // #5.209 / #5.301: Ensure 2P / 3P / 4P squad size cycle button right after LocalDuoButton
                EnsureLocalSquadSizeButton(container, hostBtn, duoBtn);
                AdjustMultiplayerSubmenuButtonWidths(__instance, container);

                GD.Print("[AiTeammate][LocalDuo] Injected LocalDuoButton + LocalSquadSizeButton on NMultiplayerSubmenu.");
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] MultiplayerSubmenuReadyPostfix error: " + ex);
            }
        }

        public static void MultiplayerSubmenuUpdateButtonsPostfix(NMultiplayerSubmenu __instance)
        {            if (ObserverMode.ObserverOnlyModeRaw) return;  // #5.184 P0 zero-intrusion (manual observer only)

            try
            {
                if (__instance == null || IsThirdPartyMultiControlLoaded()) return;
                Control container = __instance.GetNodeOrNull<Control>("ButtonContainer");
                if (container == null) return;
                NSubmenuButton hostBtn = __instance.GetNodeOrNull<NSubmenuButton>("ButtonContainer/HostButton");
                NSubmenuButton duoBtn = container.GetNodeOrNull<NSubmenuButton>("LocalDuoButton");
                if (duoBtn != null && GodotObject.IsInstanceValid(duoBtn))
                {
                    duoBtn.Visible = true;
                    ApplyDuoButtonText(duoBtn);
                    EnsureLocalSquadSizeButton(container, hostBtn, duoBtn);
                }
                else
                {
                    NSubmenuButton sizeBtn = container.GetNodeOrNull<NSubmenuButton>("LocalSquadSizeButton");
                    if (sizeBtn != null && GodotObject.IsInstanceValid(sizeBtn))
                    {
                        sizeBtn.Visible = true;
                        ApplySquadSizeButtonText(sizeBtn);
                    }
                }
                AdjustMultiplayerSubmenuButtonWidths(__instance, container);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] MultiplayerSubmenuUpdateButtonsPostfix error: " + ex);
            }
        }

        public static bool IsLocalDuoSave(SerializableRun save)
        {
            if (save == null || save.Players == null || save.Players.Count < 2 || save.Players.Count > 4) return false;
            bool hasHost = false;
            int botCount = 0;
            for (int i = 0; i < save.Players.Count; i++)
            {
                SerializablePlayer sp = save.Players[i];
                if (sp == null) return false;
                if (sp.NetId == 1UL) hasHost = true;
                else if (sp.NetId >= 2UL && sp.NetId <= (ulong)save.Players.Count) botCount++;
                else return false;
            }
            return hasHost && botCount == (save.Players.Count - 1);
        }

        public static void CanonicalizeSavePrefix(SerializableRun __0, ref ulong __1)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            if (IsLocalDuoSave(__0) && __1 != 1UL)
            {
                __1 = 1UL;
            }
        }

        public static bool MultiplayerSubmenuStartHostPrefix(NMultiplayerSubmenu __instance, SerializableRun __0)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            if (IsThirdPartyMultiControlLoaded()) return true;
            if (!IsLocalDuoSave(__0)) return true;
            StartLoadedLocalDuoRun(__instance, __0);
            return false;
        }

        public static bool StartLoadedLocalDuoRun(NMultiplayerSubmenu submenu, SerializableRun run)
        {
            if (submenu == null || run == null) return false;
            NSubmenuStack stack = null;
            try
            {
                FieldInfo fStack = typeof(NSubmenu).GetField("_stack", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (fStack != null) stack = fStack.GetValue(submenu) as NSubmenuStack;
            }
            catch { }
            return StartLoadedLocalDuoRunWithStack(stack, run);
        }

        // ================================================================
        // Directive #5.266 Task 2.3: Built-in Local "Restart Room (SL)" Pipeline
        // ================================================================
        private static volatile bool _pendingLocalSlReload = false;
        private static int _pendingLocalSlPhase = 0; // 0=idle, 1=wait MainMenu, 2=wait LoadLobby ready->Embark, 3=wait Run in progress
        private static double _pendingLocalSlStartedAtSec = 0.0;
        private static double _pendingLocalSlNextPollAtSec = 0.0;

        public static bool CanShowLocalRoomRestartUi()
        {
            try
            {
                if (HeadlessClimbRuntime.IsHeadlessActive) return false;
                if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return false;
                if (IsThirdPartyMultiControlLoaded()) return false;
                if (HybridRoomRoster.HasHybridRealMultiplayerBots()) return false;
                if (!IsLocalDuoHostActive) return false;
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                bool inProgress = rs != null && RunManager.Instance.IsInProgress && !RunManager.Instance.IsGameOver;
                return LocalRoomRestartSlController.CanShowOrTrigger(
                    true,
                    false,
                    false,
                    false,
                    inProgress);
            }
            catch
            {
                return false;
            }
        }

        public static bool HasValidLocalSlSave()
        {
            try
            {
                if (SaveManager.Instance == null || !SaveManager.Instance.HasMultiplayerRunSave) return false;
                var loadRes = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1UL);
                return loadRes != null && loadRes.Success && loadRes.SaveData != null && IsLocalDuoSave(loadRes.SaveData);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryTriggerLocalRoomRestartSL(out string failReason)
        {
            failReason = null;
            if (!CanShowLocalRoomRestartUi())
            {
                failReason = "mode-not-allowed";
                return false;
            }
            if (!HasValidLocalSlSave())
            {
                failReason = "no-valid-save";
                return false;
            }
            try
            {
                NGame game = NGame.Instance;
                if (game == null)
                {
                    failReason = "ngame-null";
                    return false;
                }

                // Purge all transient/async combat/room state BEFORE leaving the active run.
                // NEVER call SaveManager.SaveRun(...) here so current_run_mp.save stays intact at room entry.
                try { ReloadGenerationWatchdog5_262.ForceBumpForLocalReload("LocalDuoRoomRestartSL", true); } catch { }
                try { HumanFirstTurnGate.ResetAll("LocalDuoRoomRestartSL"); } catch { }
                try { CombatCardBlacklistAndWatchdog.ResetAll("LocalDuoRoomRestartSL"); } catch { }
                try { TurnCoordinator.ResetState("LocalDuoRoomRestartSL"); } catch { }
                try { if (_activeHost != null) _activeHost.ClearPendingCombatSyncRetriesForReload(); } catch { }
                try { LocalSquadManager5_209.ResetCombatTurnPipeline(); } catch { }

                double nowSec = LocalRoomRestartSlController.NowSeconds();
                _pendingLocalSlReload = true;
                _pendingLocalSlPhase = 1;
                _pendingLocalSlStartedAtSec = nowSec;
                _pendingLocalSlNextPollAtSec = nowSec + 0.15;

                BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Triggering ReturnToMainMenu for local room restart (save preserved)");
                game.ReturnToMainMenu();
                return true;
            }
            catch (Exception ex)
            {
                _pendingLocalSlReload = false;
                _pendingLocalSlPhase = 0;
                failReason = ex.GetType().Name + ": " + ex.Message;
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] TryTriggerLocalRoomRestartSL error: " + failReason);
                LocalRoomRestartSlController.NotifyReloadFailed(failReason);
                return false;
            }
        }

        private static void TickLocalRoomRestartSl()
        {
            if (!_pendingLocalSlReload) return;
            try
            {
                if (HeadlessClimbRuntime.IsHeadlessActive
                    || ObserverMode.IsObserverOnlyActive()
                    || ObserverMode.IsVanillaSingleplayerSilent()
                    || IsThirdPartyMultiControlLoaded())
                {
                    _pendingLocalSlReload = false;
                    _pendingLocalSlPhase = 0;
                    LocalRoomRestartSlController.NotifyReloadFailed("mode-changed");
                    return;
                }

                double nowSec = LocalRoomRestartSlController.NowSeconds();
                if ((nowSec - _pendingLocalSlStartedAtSec) > LocalRoomRestartSlController.ReloadTimeoutSec)
                {
                    _pendingLocalSlReload = false;
                    _pendingLocalSlPhase = 0;
                    BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Pending room restart timed out after 15.0s");
                    LocalRoomRestartSlController.NotifyReloadFailed("timeout-15s");
                    return;
                }

                if (nowSec < _pendingLocalSlNextPollAtSec) return;
                _pendingLocalSlNextPollAtSec = nowSec + 0.05;

                NGame game = NGame.Instance;
                if (game == null) return;

                if (_pendingLocalSlPhase == 1)
                {
                    if (RunManager.Instance != null && (RunManager.Instance.IsInProgress || RunManager.Instance.DebugOnlyGetState() != null))
                    {
                        return;
                    }
                    NMainMenu mainMenu = game.MainMenu;
                    NSubmenuStack stack = mainMenu != null ? mainMenu.SubmenuStack : null;
                    if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu) || !mainMenu.IsVisibleInTree()
                        || stack == null || !GodotObject.IsInstanceValid(stack))
                    {
                        return;
                    }
                    if (SaveManager.Instance == null || !SaveManager.Instance.HasMultiplayerRunSave)
                    {
                        _pendingLocalSlReload = false;
                        _pendingLocalSlPhase = 0;
                        LocalRoomRestartSlController.NotifyReloadFailed("save-missing-at-mainmenu");
                        return;
                    }
                    if (SaveManager.Instance.CurrentRunSaveTask != null && !SaveManager.Instance.CurrentRunSaveTask.IsCompleted)
                    {
                        return;
                    }
                    var loadRes = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1UL);
                    if (loadRes == null || !loadRes.Success || loadRes.SaveData == null || !IsLocalDuoSave(loadRes.SaveData))
                    {
                        _pendingLocalSlReload = false;
                        _pendingLocalSlPhase = 0;
                        LocalRoomRestartSlController.NotifyReloadFailed("save-invalid-at-mainmenu");
                        return;
                    }

                    bool started = StartLoadedLocalDuoRunWithStack(stack, loadRes.SaveData);
                    if (!started)
                    {
                        _pendingLocalSlReload = false;
                        _pendingLocalSlPhase = 0;
                        LocalRoomRestartSlController.NotifyReloadFailed("StartLoadedLocalDuoRunWithStack-failed");
                        return;
                    }
                    _pendingLocalSlPhase = 2;
                    _pendingLocalSlNextPollAtSec = nowSec + 0.08;
                    BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] Loaded save pushed onto submenu stack; awaiting local AI bots ready");
                    return;
                }

                if (_pendingLocalSlPhase == 2)
                {
                    object loadScreenObj = null;
                    LoadRunLobby loadLobby = null;

                    NMultiplayerLoadGameScreen mpLoad = FindNodeOfType<NMultiplayerLoadGameScreen>(game);
                    if (mpLoad != null && GodotObject.IsInstanceValid(mpLoad) && mpLoad.IsVisibleInTree())
                    {
                        loadScreenObj = mpLoad;
                        FieldInfo fLobby = typeof(NMultiplayerLoadGameScreen).GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        if (fLobby != null) loadLobby = fLobby.GetValue(mpLoad) as LoadRunLobby;
                    }
                    else
                    {
                        NCustomRunLoadScreen customLoad = FindNodeOfType<NCustomRunLoadScreen>(game);
                        if (customLoad != null && GodotObject.IsInstanceValid(customLoad) && customLoad.IsVisibleInTree())
                        {
                            loadScreenObj = customLoad;
                            FieldInfo fLobby = typeof(NCustomRunLoadScreen).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                            if (fLobby != null) loadLobby = fLobby.GetValue(customLoad) as LoadRunLobby;
                        }
                        else
                        {
                            NDailyRunLoadScreen dailyLoad = FindNodeOfType<NDailyRunLoadScreen>(game);
                            if (dailyLoad != null && GodotObject.IsInstanceValid(dailyLoad) && dailyLoad.IsVisibleInTree())
                            {
                                loadScreenObj = dailyLoad;
                                FieldInfo fLobby = typeof(NDailyRunLoadScreen).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (fLobby != null) loadLobby = fLobby.GetValue(dailyLoad) as LoadRunLobby;
                            }
                        }
                    }

                    if (loadScreenObj == null || loadLobby == null) return;

                    int expectedPlayers = (loadLobby.Run != null && loadLobby.Run.Players != null && loadLobby.Run.Players.Count >= 2)
                        ? loadLobby.Run.Players.Count
                        : 2;
                    bool allBotsReady = loadLobby.Players != null && loadLobby.Players.Count >= expectedPlayers;
                    if (allBotsReady)
                    {
                        for (int i = 0; i < loadLobby.Players.Count; i++)
                        {
                            var lp = loadLobby.Players[i];
                            if (lp.id >= 2UL && !loadLobby.IsPlayerReady(lp.id))
                            {
                                allBotsReady = false;
                                break;
                            }
                        }
                    }

                    if (allBotsReady)
                    {
                        MethodInfo mEmbark = AccessTools.Method(loadScreenObj.GetType(), "OnEmbarkPressed", new Type[] { typeof(NButton) });
                        if (mEmbark != null)
                        {
                            _pendingLocalSlPhase = 3;
                            _pendingLocalSlNextPollAtSec = nowSec + 0.12;
                            BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] LoadRunLobby bots ready -> invoking OnEmbarkPressed");
                            mEmbark.Invoke(loadScreenObj, new object[] { null });
                        }
                    }
                    return;
                }

                if (_pendingLocalSlPhase == 3)
                {
                    RunState rsNew = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                    if (rsNew != null && RunManager.Instance.IsInProgress && rsNew.CurrentRoom != null)
                    {
                        _pendingLocalSlReload = false;
                        _pendingLocalSlPhase = 0;
                        LocalRoomRestartSlController.NotifyReloadCompleted();
                        try { AiTeammateUiToggleOverlay.UpdateButtons(); } catch { }
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][LocalSL] Room restart SL complete! floor={0} players={1}",
                            rsNew.TotalFloor,
                            rsNew.Players != null ? rsNew.Players.Count : 0));
                    }
                }
            }
            catch (Exception ex)
            {
                _pendingLocalSlReload = false;
                _pendingLocalSlPhase = 0;
                string err = ex.GetType().Name + ": " + ex.Message;
                BattleTraceRecorder.SafePrint("[AiTeammate][LocalSL] TickLocalRoomRestartSl error: " + err);
                LocalRoomRestartSlController.NotifyReloadFailed(err);
            }
        }

        public static bool StartLoadedLocalDuoRunWithStack(NSubmenuStack stack, SerializableRun run)
        {
            try
            {
                if (IsThirdPartyMultiControlLoaded() || stack == null || run == null) return false;
                EnsureTickerAttached();
                HextechCompatBridge.EnsureHooksInstalledIfLoaded();

                int squadSize = (run.Players != null && run.Players.Count >= 2 && run.Players.Count <= 4) ? run.Players.Count : 2;

                // 2. Create loopback host + NetHostGameService
                LocalLoopbackTestNetHost host;
                NetHostGameService service = CreateLoopbackHostService(out host, squadSize);
                _activeHost = host;
                _activeService = service;
                _currentSenderId = host.HostNetId;
                _resolvedChoiceIds.Clear(); _resolvedChoiceKeys.Clear();
                _handledRewardsSetIds.Clear();
                LocalSquadManager5_209.ResetCombatTurnPipeline();

                // 1. Sync bot characters from saved players (NetId >= 2)
                if (run.Players != null)
                {
                    for (int i = 0; i < run.Players.Count; i++)
                    {
                        SerializablePlayer sp = run.Players[i];
                        if (sp != null && sp.NetId >= 2UL && sp.CharacterId != null)
                        {
                            try
                            {
                                CharacterModel botChar = ModelDb.GetById<CharacterModel>(sp.CharacterId);
                                if (botChar != null)
                                {
                                    host.SetBotCharacter(sp.NetId, botChar);
                                    if (sp.NetId == 2UL) SelectedBotCharacter = botChar;
                                    else _selectedBotCharacters[sp.NetId] = botChar;
                                }
                            }
                            catch { }
                        }
                    }
                }

                // 3. Push the appropriate load screen onto stack
                object lobbyObj = null;
                if (run.GameMode == GameMode.Daily)
                {
                    NDailyRunLoadScreen dailyScreen = stack.GetSubmenuType<NDailyRunLoadScreen>();
                    if (dailyScreen == null)
                    {
                        GD.PrintErr("[AiTeammate][LocalDuo] Failed to obtain NDailyRunLoadScreen from NSubmenuStack.");
                        return false;
                    }
                    dailyScreen.InitializeAsHost(service, run);
                    stack.Push(dailyScreen);
                    FieldInfo fLobby = typeof(NDailyRunLoadScreen).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (fLobby != null) lobbyObj = fLobby.GetValue(dailyScreen);
                }
                else if (run.IsCustomGame)
                {
                    NCustomRunLoadScreen customScreen = stack.GetSubmenuType<NCustomRunLoadScreen>();
                    if (customScreen == null)
                    {
                        GD.PrintErr("[AiTeammate][LocalDuo] Failed to obtain NCustomRunLoadScreen from NSubmenuStack.");
                        return false;
                    }
                    customScreen.InitializeAsHost(service, run);
                    stack.Push(customScreen);
                    FieldInfo fLobby = typeof(NCustomRunLoadScreen).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (fLobby != null) lobbyObj = fLobby.GetValue(customScreen);
                }
                else
                {
                    NMultiplayerLoadGameScreen loadScreen = stack.GetSubmenuType<NMultiplayerLoadGameScreen>();
                    if (loadScreen == null)
                    {
                        GD.PrintErr("[AiTeammate][LocalDuo] Failed to obtain NMultiplayerLoadGameScreen from NSubmenuStack.");
                        return false;
                    }
                    loadScreen.InitializeAsHost(service, run);
                    stack.Push(loadScreen);
                    FieldInfo fLobby = typeof(NMultiplayerLoadGameScreen).GetField("_runLobby", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (fLobby != null) lobbyObj = fLobby.GetValue(loadScreen);
                }

                // 4. Connect bot and drain outbound handshake
                host.SimulateBotConnected();
                host.DrainBotOutbound();

                GD.Print(string.Format("[AiTeammate][LocalDuo] Loaded lobby ready! HostNetId={0} BotNetId={1} BotChar={2} Floor={3} HasLobby={4}",
                    host.HostNetId, host.BotNetId,
                    host.BotCharacter != null ? host.BotCharacter.Id.Entry : "none",
                    run.FloorReached, lobbyObj != null));
                return true;
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] StartLoadedLocalDuoRunWithStack error: " + ex);
                return false;
            }
        }

        private static void ApplySquadSizeButtonText(NSubmenuButton btn)
        {
            if (btn == null) return;
            try
            {
                int sz = LocalSquadManager5_209.ResolveSquadSize();
                string titleText = string.Format("本地联机人数: {0}P", sz);
                string descText = string.Format("点击切换人数 (当前: 1 人类 + {0} AI 队友，支持 2P / 3P / 4P)", sz - 1);
                FieldInfo fTitle = typeof(NSubmenuButton).GetField("_title", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                FieldInfo fDesc = typeof(NSubmenuButton).GetField("_description", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                object titleNode = fTitle != null ? fTitle.GetValue(btn) : null;
                object descNode = fDesc != null ? fDesc.GetValue(btn) : null;
                if (titleNode != null)
                {
                    MethodInfo mSet = titleNode.GetType().GetMethod("SetTextAutoSize", new Type[] { typeof(string) });
                    if (mSet != null) mSet.Invoke(titleNode, new object[] { titleText });
                    else { PropertyInfo p = titleNode.GetType().GetProperty("Text"); if (p != null) p.SetValue(titleNode, titleText, null); }
                }
                if (descNode != null)
                {
                    MethodInfo mSet = descNode.GetType().GetMethod("SetTextAutoSize", new Type[] { typeof(string) });
                    if (mSet != null) mSet.Invoke(descNode, new object[] { descText });
                    else { PropertyInfo p = descNode.GetType().GetProperty("Text"); if (p != null) p.SetValue(descNode, descText, null); }
                }
            }
            catch { }
        }

        private static void ApplyDuoButtonText(NSubmenuButton btn)
        {
            if (btn == null) return;
            try
            {
                bool hasSave = false;
                try { hasSave = SaveManager.Instance != null && SaveManager.Instance.HasMultiplayerRunSave; } catch { }
                int sz = LocalSquadManager5_209.ResolveSquadSize();
                string titleText = hasSave ? "继续本地 AI 队友" : string.Format("本地 AI 队友 ({0}P)", sz);
                string descText = hasSave
                    ? "继续上一局未完成的本地多人 AI 合作存档"
                    : string.Format("无需联网，单机启动 P1(手动) + {0} 名 AI 队友 ({1}P 合作)", sz - 1, sz);

                FieldInfo fTitle = typeof(NSubmenuButton).GetField("_title", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                FieldInfo fDesc = typeof(NSubmenuButton).GetField("_description", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                object titleNode = fTitle != null ? fTitle.GetValue(btn) : null;
                object descNode = fDesc != null ? fDesc.GetValue(btn) : null;
                if (titleNode != null)
                {
                    PropertyInfo pText = titleNode.GetType().GetProperty("Text");
                    if (pText != null) pText.SetValue(titleNode, titleText, null);
                }
                if (descNode != null)
                {
                    MethodInfo mSetText = descNode.GetType().GetMethod("SetTextAutoSize", new Type[] { typeof(string) });
                    if (mSetText != null)
                    {
                        mSetText.Invoke(descNode, new object[] { descText });
                    }
                    else
                    {
                        PropertyInfo pText = descNode.GetType().GetProperty("Text");
                        if (pText != null) pText.SetValue(descNode, descText, null);
                    }
                }
            }
            catch { }
        }

        public static CharacterModel GetSelectedBotCharacter(ulong botNetId)
        {
            if (botNetId == DefaultBotNetId)
            {
                return SelectedBotCharacter;
            }
            CharacterModel ch;
            if (_selectedBotCharacters.TryGetValue(botNetId, out ch) && ch != null)
            {
                return ch;
            }
            if (_activeHost != null)
            {
                ch = _activeHost.GetBotCharacter(botNetId);
                if (ch != null)
                {
                    _selectedBotCharacters[botNetId] = ch;
                    return ch;
                }
            }
            return SelectedBotCharacter;
        }

        public static void SetSelectedBotCharacter(ulong botNetId, CharacterModel ch)
        {
            if (ch == null) return;
            if (botNetId == DefaultBotNetId)
            {
                SelectedBotCharacter = ch;
            }
            else
            {
                _selectedBotCharacters[botNetId] = ch;
            }
        }

        public static string GetBotCharacterButtonLabel(ulong botNetId, CharacterModel ch)
        {
            string displayName = null;
            if (ch != null)
            {
                try
                {
                    if (ch.Title != null)
                    {
                        string locTitle = ch.Title.GetFormattedText();
                        if (!string.IsNullOrWhiteSpace(locTitle))
                        {
                            displayName = locTitle.Trim();
                        }
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(displayName) && ch.Id != null && !string.IsNullOrEmpty(ch.Id.Entry))
                {
                    displayName = ch.Id.Entry;
                }
            }
            if (string.IsNullOrEmpty(displayName)) displayName = "SILENT";
            if (IsThirdPartyModCharacter(ch))
            {
                return string.Format("AI P{0}: {1} [MOD] [点击切换]", botNetId, displayName);
            }
            return string.Format("AI P{0}: {1} [点击切换]", botNetId, displayName);
        }

        public static int ComputeNextCycledCharacterIndex(IList<CharacterModel> chars, CharacterModel current)
        {
            if (chars == null || chars.Count == 0) return -1;
            for (int i = 0; i < chars.Count; i++)
            {
                if (current != null && chars[i] != null && chars[i].Id == current.Id)
                {
                    return (i + 1) % chars.Count;
                }
            }
            return 0;
        }

        public static IList<ulong> ResolveActiveBotNetIdsForUi()
        {
            if (_activeHost != null && _activeHost.BotNetIds != null && _activeHost.BotNetIds.Count > 0)
            {
                return (IList<ulong>)_activeHost.BotNetIds;
            }
            return LocalSquadManager5_209.GetBotNetIds(LocalSquadManager5_209.ResolveSquadSize());
        }

        private static void EnsureBotCharCycleButtons(NCharacterSelectScreen screen, bool visible)
        {
            if (screen == null) return;
            const string containerName = "AiBotCharCycleContainer";
            Node existingContainer = screen.GetNodeOrNull(containerName);
            if (existingContainer != null)
            {
                screen.RemoveChild(existingContainer);
                existingContainer.QueueFree();
            }
            Node legacyBtn = screen.GetNodeOrNull("AiP2CharCycleBtn");
            if (legacyBtn != null)
            {
                screen.RemoveChild(legacyBtn);
                legacyBtn.QueueFree();
            }
            _botCharCycleButtons.Clear();

            if (!visible) return;

            VBoxContainer container = new VBoxContainer();
            container.Name = containerName;
            container.Position = new Vector2(36, 92);
            container.AddThemeConstantOverride("separation", 6);
            container.Visible = true;

            IList<ulong> botIds = ResolveActiveBotNetIdsForUi();
            for (int i = 0; i < botIds.Count; i++)
            {
                ulong botId = botIds[i];
                int slotIndex = i + 1;
                HBoxContainer row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 6);

                Button btn = new Button();
                btn.Name = "AiP" + botId + "CharCycleBtn";
                btn.CustomMinimumSize = new Vector2(240, 42);
                btn.AddThemeFontSizeOverride("font_size", 18);
                ulong capturedBotId = botId;
                Button capturedBtn = btn;
                btn.Pressed += delegate
                {
                    CycleBotCharacter(screen, capturedBotId, capturedBtn);
                };
                row.AddChild(btn);

                LineEdit nameEdit = new LineEdit();
                nameEdit.Name = "AiP" + botId + "CustomNameEdit";
                nameEdit.CustomMinimumSize = new Vector2(118f, 42f);
                nameEdit.MaxLength = BotCustomNameStore.MaxNameLength;
                nameEdit.PlaceholderText = string.Format("AI #{0}", slotIndex);
                nameEdit.Text = BotCustomNameStore.GetCustomName(slotIndex);
                int capturedSlot = slotIndex;
                LineEdit capturedEdit = nameEdit;
                Action commitLocalName = delegate
                {
                    if (capturedEdit == null || !GodotObject.IsInstanceValid(capturedEdit)) return;
                    BotNameplateRefresher.CommitCustomNameAndRefresh(capturedSlot, capturedEdit.Text, "localduo-lobby-name");
                    capturedEdit.Text = BotCustomNameStore.GetCustomName(capturedSlot);
                    RefreshBotCharButtonText(capturedBotId, capturedBtn);
                };
                nameEdit.TextSubmitted += delegate(string submittedText)
                {
                    commitLocalName();
                };
                nameEdit.FocusExited += delegate
                {
                    commitLocalName();
                };
                row.AddChild(nameEdit);

                container.AddChild(row);
                _botCharCycleButtons[botId] = btn;
                RefreshBotCharButtonText(botId, btn);
            }
            screen.AddChild(container);
        }

        public static void CharacterSelectReadyPostfix(NCharacterSelectScreen __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (__instance == null || IsThirdPartyMultiControlLoaded()) return;
                if (__instance.GetNodeOrNull("AiBotCharCycleContainer") == null)
                    EnsureBotCharCycleButtons(__instance, false);
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] CharacterSelectReadyPostfix error: " + ex);
            }
        }

        public static void CharacterSelectInitHostPostfix(NCharacterSelectScreen __instance, INetGameService gameService)
        {
            // M2 real multiplayer lobby injection must run even before bots join (while Host still reports pure-human observer).
            try
            {
                NetHostGameService realSvc = gameService as NetHostGameService;
                if (realSvc != null && !(realSvc.NetHost is LocalLoopbackTestNetHost))
                {
                    StartRunLobby lobbyObj = null;
                    try
                    {
                        FieldInfo fLobby = AccessTools.Field(typeof(NCharacterSelectScreen), "_lobby");
                        if (fLobby != null) lobbyObj = fLobby.GetValue(__instance) as StartRunLobby;
                    }
                    catch (Exception exLobby)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] CharacterSelectInitHostPostfix _lobby read error: " + exLobby);
                    }
                    HybridMultiplayerHostBridge.OnCharacterSelectInitMultiplayerAsHostPostfix(__instance, gameService, lobbyObj);
                }
            }
            catch (Exception exHybrid)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] CharacterSelectInitHostPostfix hybrid bridge error: " + exHybrid);
            }

            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion
            if (IsThirdPartyMultiControlLoaded()) return;

            try
            {
                NetHostGameService svc = gameService as NetHostGameService;
                bool isLocalDuo = svc != null && svc.NetHost is LocalLoopbackTestNetHost;
                EnsureBotCharCycleButtons(__instance, isLocalDuo);
            }
            catch (Exception exBtns)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] CharacterSelectInitHostPostfix buttons error: " + exBtns);
            }
        }

        internal static List<CharacterModel> GetHybridCharactersInScreenOrder(NCharacterSelectScreen screen)
        {
            return GetCharactersInScreenOrder(screen);
        }

        private static List<CharacterModel> GetCharactersInScreenOrder(NCharacterSelectScreen screen)
        {
            List<CharacterModel> fallback = GetAllPlayableCharacters(true);
            if (screen == null) return fallback;
            try
            {
                FieldInfo fCont = AccessTools.Field(typeof(NCharacterSelectScreen), "_charButtonContainer");
                Node cont = fCont != null ? fCont.GetValue(screen) as Node : null;
                if (cont == null) return fallback;

                List<CharacterModel> ordered = new List<CharacterModel>();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int childCount = cont.GetChildCount();
                for (int i = 0; i < childCount; i++)
                {
                    Node child = cont.GetChild(i);
                    NCharacterSelectButton charBtn = child as NCharacterSelectButton;
                    if (charBtn == null || charBtn.IsRandom) continue;
                    CharacterModel ch = charBtn.Character;
                    if (ch == null || ch.Id == null || string.IsNullOrEmpty(ch.Id.Entry)) continue;
                    if (!seen.Add(ch.Id.Entry)) continue;
                    ordered.Add(ch);
                }
                if (ordered.Count == 0) return fallback;
                for (int i = 0; i < fallback.Count; i++)
                {
                    CharacterModel ch = fallback[i];
                    if (ch != null && ch.Id != null && !string.IsNullOrEmpty(ch.Id.Entry) && seen.Add(ch.Id.Entry))
                    {
                        ordered.Add(ch);
                    }
                }
                return ordered;
            }
            catch
            {
                return fallback;
            }
        }

        private static void CycleBotCharacter(NCharacterSelectScreen screen, ulong botNetId, Button btn)
        {
            try
            {
                List<CharacterModel> chars = GetCharactersInScreenOrder(screen);
                if (chars.Count == 0) return;

                CharacterModel current = GetSelectedBotCharacter(botNetId);
                int idx = ComputeNextCycledCharacterIndex(chars, current);
                if (idx < 0 || idx >= chars.Count) return;

                CharacterModel nextChar = chars[idx];
                SetSelectedBotCharacter(botNetId, nextChar);
                RefreshBotCharButtonText(botNetId, btn);

                if (_activeHost != null && _activeHost.IsConnected)
                {
                    _activeHost.SetBotCharacter(botNetId, nextChar);
                    _activeHost.EnqueueBotMessage(botNetId, new LobbyPlayerChangedCharacterMessage
                    {
                        character = nextChar,
                        isRotatingDread = false
                    });
                    _activeHost.EnqueueBotMessage(botNetId, new LobbyPlayerSetReadyMessage { ready = true });
                    _activeHost.DrainBotOutbound();
                }
                GD.Print(string.Format("[AiTeammate][LocalDuo] Cycled P{0} character -> {1}", botNetId, nextChar.Id.Entry));
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] CycleBotCharacter error: " + ex);
            }
        }

        private static void RefreshBotCharButtonText(ulong botNetId, Button btn)
        {
            if (btn == null) return;
            CharacterModel ch = GetSelectedBotCharacter(botNetId);
            btn.Text = GetBotCharacterButtonLabel(botNetId, ch);
        }

        private static void RefreshAllBotCharButtonTexts()
        {
            foreach (var kv in _botCharCycleButtons)
            {
                RefreshBotCharButtonText(kv.Key, kv.Value);
            }
        }

        // --- Runtime Bridges: Combat Actions, Choice Continuation, Shared Event, Rewards ---

        public static void EnqueueBotActionDirectly(ActionQueueSynchronizer sync, GameAction action, ulong botNetId)
        {
            if (sync == null || action == null) return;

            // Directive #5.134 Part 2: second line of defence behind ActionQueueOwnerPatch.
            // Anything that reaches this bridge with the battle already over is dropped here,
            // before the native EnqueueAction can push into a stopped queue.
            string actionName = action.GetType().Name;
            bool isCombatAction = actionName == "PlayCardAction"
                || actionName == "EndPlayerTurnAction"
                || actionName.IndexOf("UsePotion", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isCombatAction)
            {
                bool hardGatedAction = actionName == "PlayCardAction" || actionName == "EndPlayerTurnAction";
                string gateReason = null;
                bool gateRejectsAction = hardGatedAction
                    ? (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out gateReason))
                    : (TurnCoordinator.IsInCombat() && (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out gateReason)));
                if (gateRejectsAction)
                {
                    if (TurnCoordinator.IsTerminalCombatFinalized) gateReason = "terminal-combat-finalized";
                    GD.Print(string.Format("[AiTeammate][LocalDuo] combat-action-enqueue-blocked action={0} source=enqueue-bot-direct reason={1}",
                        actionName, gateReason ?? "unknown"));
                    ActionQueueOwnerPatch.TryCancelAction(action);
                    return;
                }
            }

            MethodInfo mEnqueue = AccessTools.Method(typeof(ActionQueueSynchronizer), "EnqueueAction", new Type[] { typeof(GameAction), typeof(ulong) });
            if (mEnqueue == null)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] Missing ActionQueueSynchronizer.EnqueueAction(GameAction, ulong)!");
                return;
            }
            mEnqueue.Invoke(sync, new object[] { action, botNetId });
        }

        public static void BeginEventPostfix(EventSynchronizer __instance)
        {            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;  // #5.184 P0 / #5.264 singleplayer silence

            try
            {
                if (!IsActive || __instance == null) return;
                Player p2 = GetBotPlayer();
                if (p2 == null) return;

                bool isShared = false;
                try { isShared = __instance.IsShared; } catch { }
                if (isShared) return;

                // Non-shared event (such as Neow blessing on Floor 0!): resolve for P2 on deferred tick
                Callable.From(delegate
                {
                    try
                    {
                        if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;
                        if (RunManager.Instance == null || RunManager.Instance.EventSynchronizer == null) return;
                        FlowCoordinator.ResolveAllBotsPendingEvent(RunManager.Instance.EventSynchronizer);
                    }
                    catch (Exception exInner)
                    {
                        GD.PrintErr("[AiTeammate][LocalDuo] Deferred BeginEvent P2 resolve error: " + exInner.Message);
                    }
                }).CallDeferred();
            }
            catch { }
        }

        /// <summary>
        /// #5.162 Task2: Clamp a mirrored shared-event option index to the live event page's
        /// option count. P1 may vote index 1 while P2's current page has only 1 option (0) during
        /// a page transition; mirroring the raw index throws "option index out of range" and stalls
        /// the shared event. Returns -1 (skip vote) when no valid option exists.
        /// </summary>
        public static int ClampSharedEventOptionIndex(uint requestedIndex, int availableOptionCount)
        {
            if (availableOptionCount <= 0) return -1;
            long idx = requestedIndex;
            if (idx < 0) idx = 0;
            if (idx >= availableOptionCount) idx = availableOptionCount - 1;
            return (int)idx;
        }

        /// <summary>
        /// #5.163: last-line defence for EVENT.DENSE_VEGETATION (godot.log:13350). Vanilla indexes
        /// VotedForSharedEventOptionMessage.optionIndex into the CURRENT page's option list; when the
        /// sender is one page ahead (index 1) while the receiver exposes one option, that throws
        /// "option index out of range" and stalls the shared event. Clamp against the live page here.
        /// </summary>
        public static bool HandleVotedForSharedEventOptionPrefix(
            EventSynchronizer __instance,
            ref VotedForSharedEventOptionMessage message,
            ulong senderId)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (!IsActive || __instance == null) return true;
                EventModel localEvent = null;
                try { localEvent = __instance.GetLocalEvent(); } catch { }
                if (localEvent == null)
                {
                    Player bot = GetBotPlayer();
                    if (bot != null)
                    {
                        try { localEvent = __instance.GetEventForPlayer(bot); } catch { }
                    }
                }
                if (localEvent == null || localEvent.IsFinished) return true;
                int optCount = localEvent.CurrentOptions != null ? localEvent.CurrentOptions.Count : 0;
                int safe = ClampSharedEventOptionIndex(message.optionIndex, optCount);
                if (safe < 0)
                {
                    GD.Print("[AiTeammate][LocalDuo] Dropped out-of-range shared event vote (no live options)");
                    return false;
                }
                if (safe != (int)message.optionIndex)
                {
                    GD.Print(string.Format("[AiTeammate][LocalDuo] Clamped incoming shared event vote {0}->{1} for {2}",
                        message.optionIndex, safe, localEvent.Id != null ? localEvent.Id.Entry : "?"));
                    message.optionIndex = (uint)safe;
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] HandleVotedForSharedEventOptionPrefix error: " + ex.Message);
            }
            return true;
        }

        public static bool ShouldMirrorSharedEventVote(bool isHybrid, ulong voterNetId, ulong hostNetId, bool isHostAlive, bool isVoterManagedBot)
        {
            if (isVoterManagedBot) return false;
            if (!isHybrid) return voterNetId != 0UL && voterNetId == hostNetId;
            if (isHostAlive) return voterNetId != 0UL && voterNetId == hostNetId;
            return voterNetId != 0UL;
        }

        public static void SharedEventVotedPostfix(EventSynchronizer __instance, Player player, uint optionIndex, uint pageIndex)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (!IsActive || __instance == null || player == null) return;
                bool isVoterBot = LocalSquadManager5_209.IsAiBot(player);
                if (isVoterBot) return;
                bool isLoopback = _activeHost != null && _activeHost.IsConnected;
                bool isHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
                if (!isLoopback && !isHybrid) return;

                RunState runState = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                ulong hostId = TurnCoordinator.GetPlayer1NetId();
                if (hostId == 0UL) hostId = HostNetId;
                bool isHostAlive = true;
                if (runState != null && runState.Players != null)
                {
                    for (int pi = 0; pi < runState.Players.Count; pi++)
                    {
                        Player rp = runState.Players[pi];
                        if (rp != null && rp.NetId == hostId)
                        {
                            isHostAlive = (rp.Creature == null || !rp.Creature.IsDead);
                            break;
                        }
                    }
                }
                if (!ShouldMirrorSharedEventVote(isHybrid, player.NetId, hostId, isHostAlive, isVoterBot)) return;
                var bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
                if (bots.Count == 0 && isLoopback)
                {
                    Player p2Fallback = GetBotPlayer();
                    if (p2Fallback != null) bots.Add(p2Fallback);
                }
                if (bots.Count == 0) return;

                RunLocation loc = RunManager.Instance != null && RunManager.Instance.RunLocationTargetedBuffer != null
                    ? RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation
                    : new RunLocation(runState != null ? runState.CurrentActIndex : 0, null, null);

                bool sentAny = false;
                for (int bi = 0; bi < bots.Count; bi++)
                {
                    Player bot = bots[bi];
                    if (bot == null || (bot.Creature != null && bot.Creature.IsDead)) continue;

                    int safeOptionIndex = -1;
                    try
                    {
                        EventModel botEvent = __instance.GetEventForPlayer(bot);
                        if (botEvent == null || botEvent.IsFinished) continue;
                        int optCount = botEvent.CurrentOptions != null ? botEvent.CurrentOptions.Count : 0;
                        safeOptionIndex = ClampSharedEventOptionIndex(optionIndex, optCount);
                        if (safeOptionIndex < 0) continue;
                    }
                    catch (InvalidOperationException) { continue; }
                    catch { continue; }

                    VotedForSharedEventOptionMessage evVote = new VotedForSharedEventOptionMessage
                    {
                        optionIndex = (uint)safeOptionIndex,
                        pageIndex = pageIndex,
                        location = loc
                    };
                    if (isHybrid && HybridRoomRoster.IsHybridRealMultiplayerBot(bot.NetId))
                    {
                        HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(null, bot.NetId, evVote, delegate(RunLocation settledLoc)
                        {
                            evVote.location = settledLoc;
                            return evVote;
                        }, "HybridSharedEventVote");
                    }
                    else if (isLoopback)
                    {
                        _activeHost.EnqueueBotMessage(bot.NetId, evVote);
                        sentAny = true;
                    }
                    GD.Print(string.Format("[AiTeammate][LocalDuo] Bot P{0} mirrored shared event vote option={1} page={2} (rawOption={3}, clamped={4})",
                        bot.NetId, safeOptionIndex, pageIndex, optionIndex, safeOptionIndex != (int)optionIndex));
                }
                if (sentAny && _activeHost != null) _activeHost.DrainBotOutbound();
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] SharedEventVotedPostfix error: " + ex.Message);
            }
        }

        public static int ClampScrollboxBundleIndex(int rawIndex, int bundleCount)
        {
            if (bundleCount <= 0) return 0;
            if (rawIndex < 0) return 0;
            if (rawIndex >= bundleCount) return bundleCount - 1;
            return rawIndex;
        }

        public static bool IsStaleCombatCardChoiceOutsideCombat(bool hasExactNetResult, MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType choiceType, bool useCardResult, bool inCombatChoice, bool preferCombatCardChoice)
        {
            bool isCombatCardResult = useCardResult || (hasExactNetResult && choiceType == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
            return isCombatCardResult && !inCombatChoice && !preferCombatCardChoice;
        }

        public static bool IsCombatCardChoiceStack(string choiceStack, out bool isBundleChoice)
        {
            isBundleChoice = !string.IsNullOrEmpty(choiceStack)
                && choiceStack.IndexOf("FromChooseABundleScreen", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isBundleChoice || string.IsNullOrEmpty(choiceStack))
            {
                return false;
            }
            return choiceStack.IndexOf("FromHand", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("FromCombatPile", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("Survivor.OnPlay", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsExplicitIndexChoiceStack(string choiceStack)
        {
            if (string.IsNullOrEmpty(choiceStack)) return false;
            return choiceStack.IndexOf("FromSimpleGrid", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("FromChooseACardScreen", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("FromChooseABundleScreen", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("FromDeck", StringComparison.OrdinalIgnoreCase) >= 0
                || choiceStack.IndexOf("CardReward", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string ExtractCardSelectSourceFamilyFromStack(string choiceStack)
        {
            if (string.IsNullOrEmpty(choiceStack)) return null;
            if (choiceStack.IndexOf("FromDeckForUpgrade", StringComparison.OrdinalIgnoreCase) >= 0) return "FromDeckForUpgrade";
            if (choiceStack.IndexOf("FromDeckForEnchantment", StringComparison.OrdinalIgnoreCase) >= 0) return "FromDeckForEnchantment";
            if (choiceStack.IndexOf("FromDeckForRemoval", StringComparison.OrdinalIgnoreCase) >= 0) return "FromDeckForRemoval";
            if (choiceStack.IndexOf("FromDeckForTransformation", StringComparison.OrdinalIgnoreCase) >= 0) return "FromDeckForTransformation";
            if (choiceStack.IndexOf("FromDeckGeneric", StringComparison.OrdinalIgnoreCase) >= 0) return "FromDeckGeneric";
            if (choiceStack.IndexOf("FromSimpleGridForRewards", StringComparison.OrdinalIgnoreCase) >= 0) return "FromSimpleGridForRewards";
            if (choiceStack.IndexOf("FromSimpleGrid", StringComparison.OrdinalIgnoreCase) >= 0) return "FromSimpleGrid";
            if (choiceStack.IndexOf("FromChooseACardScreen", StringComparison.OrdinalIgnoreCase) >= 0) return "FromChooseACardScreen";
            if (choiceStack.IndexOf("FromChooseABundleScreen", StringComparison.OrdinalIgnoreCase) >= 0) return "FromChooseABundleScreen";
            if (choiceStack.IndexOf("FromCombatPile", StringComparison.OrdinalIgnoreCase) >= 0) return "FromCombatPile";
            if (choiceStack.IndexOf("FromHand", StringComparison.OrdinalIgnoreCase) >= 0) return "FromHand";
            return null;
        }

        private static string ExtractKnownSourceFamily(string candidateSource)
        {
            if (string.IsNullOrEmpty(candidateSource)) return null;
            string canonical = FlowPatches.HybridCardSelectBridge.CanonicalChoiceSourceFamily(candidateSource);
            return ExtractCardSelectSourceFamilyFromStack(canonical);
        }

        public static bool DoesPendingSourceMatchFamily(string candidateSource, string expectedSourceFamily)
        {
            if (string.IsNullOrEmpty(expectedSourceFamily) || string.IsNullOrEmpty(candidateSource)) return false;
            string candidateFamily = ExtractKnownSourceFamily(candidateSource);
            if (!string.IsNullOrEmpty(candidateFamily))
            {
                return string.Equals(candidateFamily, expectedSourceFamily, StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(candidateSource, expectedSourceFamily, StringComparison.OrdinalIgnoreCase)
                || candidateSource.StartsWith(expectedSourceFamily + ":", StringComparison.OrdinalIgnoreCase);
        }

        public static bool WaitForRemoteChoicePrefix(PlayerChoiceSynchronizer __instance, Player player, uint choiceId)
        {
            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            try
            {
                if (!IsActive || __instance == null || player == null) return true;
                if (!TurnCoordinator.IsManagedBotNetId(player.NetId)) return true;

                // #5.213 + v1.2.5 + PR-A5: identify card-select choices at the call site (including both
                // CardSelectCmd.FromCombatPile / CardSelectCmd.FromHand and async state-machine frames
                // like CardSelectCmd.<FromDeckForUpgrade>d__...).
                bool preferCombatCardChoice = false;
                bool isBundleChoice = false;
                bool isExplicitIndexScreen = false;
                string expectedSourceFamily = null;
                try
                {
                    string choiceStack = System.Environment.StackTrace ?? "";
                    preferCombatCardChoice = IsCombatCardChoiceStack(choiceStack, out isBundleChoice)
                        || (!isBundleChoice && choiceStack.IndexOf("CardSelectCmd.FromCombatPile", StringComparison.OrdinalIgnoreCase) >= 0);
                    isExplicitIndexScreen = IsExplicitIndexChoiceStack(choiceStack);
                    expectedSourceFamily = ExtractCardSelectSourceFamilyFromStack(choiceStack);
                }
                catch { }

                string choiceKey = player.NetId.ToString() + ":" + choiceId.ToString();
                if (!_resolvedChoiceKeys.Add(choiceKey)) return true;

                // Defer safe fallback resolution so Synchronizer sets up its TaskCompletionSource first!
                Callable.From(delegate
                {
                    try
                    {
                        // Directive #5.170 Task 2.1: the index comes from real scoring now, not a
                        // hardcoded 0. Everything that can pre-score a P2 choice (RewardsSet
                        // CardReward, CardSelectCmd grids) enqueues here first.
                        int chosenIdx = 0;
                        string chosenCardId = "none";
                        string choiceSource = "fallback-zero";
                        List<CardModel> cardResultCards = null;
                        P2PendingChoice pending;
                        bool inCombatChoice = false;
                        try
                        {
                            CombatManager choiceCm = CombatManager.Instance;
                            inCombatChoice = choiceCm != null && choiceCm.IsInProgress && !choiceCm.IsOverOrEnding;
                        }
                        catch { }
                        if (TryTakeP2PendingChoice(out pending, player.NetId, preferCombatCardChoice, expectedSourceFamily) && pending != null)
                        {
                            bool isCombatCardResult = pending.UseCardResult ||
                                (pending.HasExactNetResult && pending.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                            if (isCombatCardResult && !inCombatChoice && !preferCombatCardChoice)
                            {
                                BattleTraceRecorder.SafePrintErr(string.Format(
                                    "[AiTeammate][WARN] Discarded stale CombatCard P2PendingChoice outside combat (bot=P{0} src={1})",
                                    player.NetId, pending.ExpectedSource ?? pending.Source ?? "unknown"));
                                pending = null;
                            }
                        }
                        if (pending == null && inCombatChoice && !isBundleChoice && !isExplicitIndexScreen && !preferCombatCardChoice)
                        {
                            // v1.2.5 safety net: if JIT inlining obscured FromCombatPile/FromHand in the stack trace,
                            // still match a freshly precomputed exact CombatCard choice for this exact bot NetId.
                            TryTakeFreshExactCombatChoice(out pending, player.NetId, 1500);
                        }
                        if (pending != null)
                        {
                            if (pending.HasExactNetResult)
                            {
                                FlowPatches.HybridCardSelectBridge.ClearLastTokenIfMatch(player.NetId, pending.PrecomputedToken);
                                NetPlayerChoiceResult exactRes = pending.ExactNetResult;
                                string exactSrc = pending.ExpectedSource ?? pending.Source ?? "card-select";
                                if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player))
                                {
                                    HybridVirtualPeerPump.EnqueueBotMessageToHost(null, player.NetId, new PlayerChoiceMessage
                                    {
                                        choiceId = choiceId,
                                        result = exactRes
                                    }, "HybridCardSelectChoice");
                                    GD.Print(string.Format("[AiTeammate][HybridChoiceWire] Bot P{0} choiceId={1} src={2}",
                                        player.NetId, choiceId, exactSrc));
                                }
                                else if (_activeHost != null && _activeHost.IsConnected)
                                {
                                    _activeHost.EnqueueBotMessage(player.NetId, new PlayerChoiceMessage
                                    {
                                        choiceId = choiceId,
                                        result = exactRes
                                    });
                                    _activeHost.DrainBotOutbound();
                                }
                                else
                                {
                                    __instance.ReceiveReplayChoice(player, choiceId, exactRes);
                                }
                                return;
                            }
                            chosenIdx = pending.Index < 0 ? 0 : pending.Index;
                            chosenCardId = pending.CardId ?? "none";
                            choiceSource = pending.Source ?? "scored";
                            if (pending.UseCardResult && pending.Cards != null && pending.Cards.Count > 0)
                            {
                                // #5.213: answer a combat card-selection with the real card.
                                if (chosenIdx >= pending.Cards.Count) chosenIdx = pending.Cards.Count - 1;
                                cardResultCards = new List<CardModel>();
                                cardResultCards.Add(pending.Cards[chosenIdx]);
                            }
                        }
                        // #5.189 Task 4.1: CardReward.OnSelect only accepts
                        // `index < _cards.Count + alternatives.Count` (IL: CardReward+<OnSelect>d__50).
                        // A queued index from a different screen (5-card select grid, Orrery, ...)
                        // used to be submitted verbatim and the game logged
                        // "Received bad player choice index 4/5 for a card reward with 3 cards and
                        // 1 alternatives". Re-resolve against the LIVE screen's option list whenever
                        // one is open: card ids are authoritative, indices are not.
                        try
                        {
                            string[] liveIds;
                            int liveCards, liveAlts;
                            if (cardResultCards == null && TryReadLiveCardRewardOptions(out liveIds, out liveCards, out liveAlts) && liveCards > 0)
                            {
                                bool idKnown = false;
                                for (int oi = 0; oi < liveIds.Length; oi++)
                                {
                                    if (string.Equals(liveIds[oi], chosenCardId, StringComparison.OrdinalIgnoreCase))
                                    {
                                        int corrected = CardRewardIndexPolicy5_189.ResolvePickIndex(chosenCardId, chosenIdx, liveIds, liveCards, liveAlts);
                                        if (corrected != chosenIdx)
                                            GD.Print(string.Format("[AiTeammate][LocalDuo] p2-card-index-corrected choiceId={0} from={1} to={2} card={3} cards={4} alts={5}",
                                                choiceId, chosenIdx, corrected, chosenCardId, liveCards, liveAlts));
                                        chosenIdx = corrected;
                                        idKnown = true;
                                        break;
                                    }
                                }
                                if (!idKnown)
                                {
                                    // Stale queue entry (belongs to another choice): score THIS board
                                    // instead of forcing a foreign index into it.
                                    double best = double.MinValue;
                                    int bestIdx = 0;
                                    object rsLive = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                                    for (int oi = 0; oi < liveCards && oi < liveIds.Length; oi++)
                                    {
                                        try
                                        {
                                            CardModel cm = FindLiveCardRewardCard(oi);
                                            if (cm == null) continue;
                                            double s = DeckSynergyEvaluator.ScoreCardDraft(cm, player, rsLive as RunState);
                                            if (s > best) { best = s; bestIdx = oi; }
                                        }
                                        catch { }
                                    }
                                    GD.Print(string.Format("[AiTeammate][LocalDuo] p2-card-index-stale choiceId={0} queuedCard={1} queuedIdx={2} liveCards={3} alts={4} -> rescored idx={5}",
                                        choiceId, chosenCardId, chosenIdx, liveCards, liveAlts, bestIdx));
                                    chosenIdx = CardRewardIndexPolicy5_189.ClampCardPick(bestIdx, liveCards);
                                    chosenCardId = (chosenIdx >= 0 && chosenIdx < liveIds.Length) ? liveIds[chosenIdx] : chosenCardId;
                                    choiceSource = "live-rescore";
                                }
                            }
                            else if (chosenIdx < 0)
                            {
                                chosenIdx = 0;
                            }
                        }
                        catch (Exception exIdx)
                        {
                            GD.PrintErr("[AiTeammate][LocalDuo] p2-card-index-guard error: " + exIdx.Message);
                        }
                        if (isBundleChoice)
                        {
                            cardResultCards = null;
                            int liveBundleCount = 0;
                            try
                            {
                                var bundleScreen = FindLiveNodeByType<MegaCrit.Sts2.Core.Nodes.Screens.CardSelection.NChooseABundleSelectionScreen>();
                                if (bundleScreen != null && GodotObject.IsInstanceValid(bundleScreen))
                                {
                                    FieldInfo fBundles = AccessTools.Field(bundleScreen.GetType(), "_bundles");
                                    var bList = fBundles != null ? fBundles.GetValue(bundleScreen) as System.Collections.ICollection : null;
                                    if (bList != null) liveBundleCount = bList.Count;
                                }
                            }
                            catch { }
                            if (liveBundleCount > 0) chosenIdx = ClampScrollboxBundleIndex(chosenIdx, liveBundleCount);
                            else if (chosenIdx < 0) chosenIdx = 0;
                        }
                        NetPlayerChoiceResult netRes = cardResultCards != null
                            ? PlayerChoiceResult.FromMutableCombatCards(cardResultCards).ToNetData()
                            : PlayerChoiceResult.FromIndex(chosenIdx).ToNetData();
                        if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player))
                        {
                            HybridVirtualPeerPump.EnqueueBotMessageToHost(null, player.NetId, new PlayerChoiceMessage
                            {
                                choiceId = choiceId,
                                result = netRes
                            }, "HybridRemoteChoice");
                        }
                        else if (_activeHost != null && _activeHost.IsConnected)
                        {
                            _activeHost.EnqueueBotMessage(player.NetId, new PlayerChoiceMessage
                            {
                                choiceId = choiceId,
                                result = netRes
                            });
                            _activeHost.DrainBotOutbound();
                        }
                        else
                        {
                            __instance.ReceiveReplayChoice(player, choiceId, netRes);
                        }
                        GD.Print(string.Format("[AiTeammate][LocalDuo] Auto-resolved WaitForRemoteChoice for P{0} choiceId={1} idx={2} card={3} source={4} result={5}",
                            player.NetId, choiceId, chosenIdx, chosenCardId, choiceSource,
                            cardResultCards != null ? "combat-card" : "index"));
                    }
                    catch (Exception exDeferred)
                    {
                        GD.PrintErr("[AiTeammate][LocalDuo] Deferred WaitForRemoteChoice resolve error: " + exDeferred.Message);
                    }
                    finally
                    {
                        // Directive #5.134 Part 3: this auto-resolution bypasses
                        // PlayerChoiceSyncLocalPatch, so the increment taken by
                        // PlayerChoiceReservePatch has no matching decrement and would leak
                        // forever, blocking every later reward/door gate. Consume it here, floored
                        // at zero so a stale count can never go negative.
                        TurnCoordinator.ConsumeP2PendingChoiceForPlayer(player.NetId, "wait-for-remote-choice:" + choiceId);
                    }
                }).CallDeferred();
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] WaitForRemoteChoicePrefix error: " + ex.Message);
            }
            return true;
        }

        public static bool ShouldDispatchBridgeReplySynchronously(bool isExecutingAutoShop)
        {
            return isExecutingAutoShop;
        }

        private static void DispatchBotPlayerChoiceNow(ulong botNetId, uint choiceId, NetPlayerChoiceResult netRes, int capturedRunGen)
        {
            try
            {
                bool isLoopback = IsLocalDuoHostActive && _activeHost != null && _activeHost.IsConnected;
                bool isHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots() && HybridRoomRoster.IsHybridRealMultiplayerBot(botNetId);
                if (!isLoopback && !isHybrid)
                {
                    return;
                }
                if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen))
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][HextechCompat] Skipped bridge reply after run reload: P{0} choiceId={1}",
                        botNetId, choiceId));
                    return;
                }
                var msg = new PlayerChoiceMessage
                {
                    choiceId = choiceId,
                    result = netRes
                };
                if (isHybrid)
                {
                    HybridVirtualPeerPump.EnqueueBotMessageToHost(null, botNetId, msg, "HybridHextechChoice");
                }
                else
                {
                    _activeHost.EnqueueBotMessage(botNetId, msg);
                    _activeHost.DrainBotOutbound();
                }
            }
            catch (Exception exDispatch)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] Bridge dispatch error: " + exDispatch.Message);
            }
            finally
            {
                if (LocalSquadManager5_209.IsAiBotNetId(botNetId))
                {
                    TurnCoordinator.ConsumeP2PendingChoice("hextech-compat:P" + botNetId + ":" + choiceId);
                }
            }
        }

        public static bool SendBotPlayerChoiceFromBridge(ulong botNetId, uint choiceId, NetPlayerChoiceResult netRes, int capturedRunGen)
        {
            bool isLoopback = IsLocalDuoHostActive && _activeHost != null && _activeHost.IsConnected && LocalSquadManager5_209.IsAiBotNetId(botNetId);
            bool isHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots() && HybridRoomRoster.IsHybridRealMultiplayerBot(botNetId);
            if (!isLoopback && !isHybrid)
            {
                return false;
            }
            if (ShouldDispatchBridgeReplySynchronously(FlowCoordinator.IsExecutingP2AutoShop))
            {
                DispatchBotPlayerChoiceNow(botNetId, choiceId, netRes, capturedRunGen);
                return true;
            }
            Callable.From(() =>
            {
                DispatchBotPlayerChoiceNow(botNetId, choiceId, netRes, capturedRunGen);
            }).CallDeferred();
            return true;
        }

        public static void BeginRewardsSetPostfix(RewardsSetSynchronizer __instance, RewardsSet set)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (!IsActive || __instance == null || set == null || set.Player == null) return;
                if (!TurnCoordinator.IsManagedBotNetId(set.Player.NetId)) return;

                int setKey = ((int)set.Player.NetId << 20) | ((int)set.Id & 0xFFFFF);
                if (!_handledRewardsSetIds.Add(setKey)) return;

                Callable.From(delegate
                {
                    AutoCompleteBotRewardsSetAsync(__instance, set);
                }).CallDeferred();
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] BeginRewardsSetPostfix error: " + ex.Message);
            }
        }

        private static async void AutoCompleteBotRewardsSetAsync(RewardsSetSynchronizer sync, RewardsSet set)
        {
            try
            {
                if (sync == null || set == null || set.Player == null) return;
                Player p2 = set.Player;
                if (sync.IsRewardsSetCompleted(set)) return;

                MethodInfo mSelect = AccessTools.Method(typeof(RewardsSetSynchronizer), "SelectRewardForPlayer", new Type[] { typeof(Player), typeof(int) });
                MethodInfo mSkip = AccessTools.Method(typeof(RewardsSetSynchronizer), "SkipRewardsSetOnStackTopForPlayer", new Type[] { typeof(Player) });

                GD.Print(string.Format("[AiTeammate][LocalDuo] Auto-resolving P2 RewardsSet id={0} count={1}",
                    set.Id, set.Rewards != null ? set.Rewards.Count : 0));

                if (set.Rewards != null && mSelect != null)
                {
                    // Snapshot reward indices from back to front
                    for (int i = set.Rewards.Count - 1; i >= 0; i--)
                    {
                        if (sync.IsRewardsSetCompleted(set)) break;
                        Reward reward = set.Rewards[i];
                        if (reward == null || reward.SuccessfullySelected) continue;

                        // Directive #5.170 Task 2.1: a P2 CardReward is scored by the SAME model P1 uses.
                        // The old code called SelectRewardForPlayer and let WaitForRemoteChoice fall back
                        // to a hardcoded index 0, so Silent took STARDUST/NOCK over UPPERCUT/SHRUG_IT_OFF.
                        CardReward cardReward = reward as CardReward;
                        if (cardReward != null)
                        {
                            if (!TryResolveP2CardRewardChoice(cardReward, p2, i, set)) continue;
                        }

                        bool shouldPick = (reward is GoldReward)
                            || (reward is RelicReward)
                            || (reward is CardReward)
                            || (reward is PotionReward && p2.HasOpenPotionSlots);
                        if (!shouldPick) continue;

                        if (reward is RelicReward)
                        {
                            bool skipVetoedRelic = false;
                            try
                            {
                                RelicReward rr = (RelicReward)reward;
                                RelicModel rm = rr != null ? rr.Relic : null;
                                IRunState rsRel = FlowCoordinator.GetRunState();
                                if (rm != null && rm.Id != null)
                                {
                                    double relicScore = RelicSemanticRegistry.ScoreRelicForDraft(rm, p2, rsRel, "treasure");
                                    if (!ObserverMode.IsObserverOnlyActive() && rsRel != null && rsRel.Players != null && rsRel.Players.Count >= 2
                                        && (RelicSemanticRegistry.IsHarmfulForActor(rm, p2, rsRel) || RelicSemanticRegistry.LastRelicWasFatalVeto))
                                    {
                                        skipVetoedRelic = true;
                                        BattleTraceRecorder.SafePrint(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                            "[AiTeammate][LocalDuo] P2 RelicReward skip vetoed relic={0} score={1:F1}",
                                            rm.Id.Entry, relicScore));
                                    }
                                    else
                                    {
                                        GD.Print(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                                            "[AiTeammate][LocalDuo] P2 RelicReward pick relic={0} score={1:F1}",
                                            rm.Id.Entry, relicScore));
                                    }
                                }
                            }
                            catch (Exception exRel)
                            {
                                BattleTraceRecorder.SafePrintErr("[AiTeammate][LocalDuo] P2 RelicReward eval error: " + exRel.Message);
                            }
                            if (skipVetoedRelic) continue;
                        }

                        try
                        {
                            if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
                            {
                                var rewardMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RewardSelectedMessage();
                                rewardMsg.location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                                rewardMsg.setId = set.Id;
                                rewardMsg.rewardIndex = i;
                                HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(null, p2.NetId, rewardMsg, delegate(RunLocation settledLoc)
                                {
                                    rewardMsg.location = settledLoc;
                                    return rewardMsg;
                                }, "HybridRewardSelected");
                                for (int w = 0; w < 100; w++)
                                {
                                    await Task.Delay(30);
                                    if (reward.SuccessfullySelected || sync.IsRewardsSetCompleted(set)) break;
                                }
                            }
                            else
                            {
                                Task t = mSelect.Invoke(sync, new object[] { p2, i }) as Task;
                                if (t != null) await t;
                            }
                        }
                        catch (Exception exPick)
                        {
                            GD.PrintErr("[AiTeammate][LocalDuo] P2 reward select warning (" + reward.GetType().Name + "): " + exPick.Message);
                        }
                    }
                }

                if (!sync.IsRewardsSetCompleted(set))
                {
                    if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
                    {
                        var skipMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RewardSetSkippedMessage();
                        skipMsg.location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                        skipMsg.setId = set.Id;
                        HybridVirtualPeerPump.EnqueueBotMessageToHost(null, p2.NetId, skipMsg, "HybridRewardSetSkipped");
                        GD.Print("[AiTeammate][Hybrid] Routed RewardSetSkippedMessage for P" + p2.NetId + " setId=" + set.Id);
                    }
                    else if (mSkip != null)
                    {
                        try
                        {
                            mSkip.Invoke(sync, new object[] { p2 });
                            GD.Print("[AiTeammate][LocalDuo] P2 skipped remaining rewards for RewardsSet id=" + set.Id);
                        }
                        catch (Exception exSkip)
                        {
                            GD.PrintErr("[AiTeammate][LocalDuo] P2 SkipRewardsSetOnStackTopForPlayer warning: " + exSkip.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] AutoCompleteBotRewardsSetAsync error: " + ex);
            }
            finally
            {
                // Directive #5.134 Part 3: a completed reward set means every P2 choice this set
                // spawned has been answered. Clear any residue here so a leaked counter can never
                // hold the next reward / door / map gate closed after leaving the room.
                try
                {
                    if (sync != null && set != null && sync.IsRewardsSetCompleted(set))
                    {
                        ulong completedNetId = set.Player != null ? set.Player.NetId : 0UL;
                        TurnCoordinator.ResetP2PendingChoiceCountForPlayer(completedNetId, "rewards-set-completed");
                        ClearP2PendingChoicesForPlayer(completedNetId, "rewards-set-completed");
                    }
                }
                catch { }
            }
        }

        // ------------------------------------------------------------------
        // Directive #5.170 Task 2: real scoring for every P2 remote choice.
        // ------------------------------------------------------------------
        private sealed class P2PendingChoice
        {
            public int Index;
            public string CardId;
            public string Scores;
            public string Source;
            public long RegisteredAtMsec;
            // #5.213: CardSelectCmd.FromHand choices require a card-typed PlayerChoiceResult;
            // sending an index leaves the PlayCardAction paused forever (Survivor repro).
            public bool UseCardResult;
            public List<CardModel> Cards;
            public ulong OwnerNetId;
            // Directive v1.2.0-M2.4: Exact serialized NetPlayerChoiceResult for hybrid CardSelectCmd passthrough.
            public NetPlayerChoiceResult ExactNetResult;
            public bool HasExactNetResult;
            public int PrecomputedToken;
            public string ExpectedSource;
            public int CombatGen;
            public int RoundNumber;
        }

        private static void CaptureHeadlessChoiceScope(out int combatGen, out int roundNumber)
        {
            combatGen = 0;
            roundNumber = -1;
            try { combatGen = ReloadGenerationWatchdog5_262.CombatGen; } catch { }
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm != null && cm.IsInProgress && !cm.IsOverOrEnding)
                {
                    CombatState cs = cm.DebugOnlyGetState();
                    if (cs != null) roundNumber = cs.RoundNumber;
                }
            }
            catch { }
        }

        public static bool IsHeadlessPendingChoiceValid(
            bool isHeadlessActive,
            long nowMsec,
            long registeredAtMsec,
            int maxAgeMsec,
            int entryCombatGen,
            int entryRoundNumber,
            bool isCombatCardChoice,
            int currentCombatGen,
            int currentRoundNumber)
        {
            if (!isHeadlessActive)
            {
                return (nowMsec - registeredAtMsec) <= maxAgeMsec;
            }
            if (entryCombatGen != currentCombatGen)
            {
                return false;
            }
            if (isCombatCardChoice)
            {
                if (currentRoundNumber < 0) return false;
                if (entryRoundNumber >= 0 && entryRoundNumber != currentRoundNumber) return false;
            }
            else if (entryRoundNumber >= 0 && currentRoundNumber >= 0 && entryRoundNumber != currentRoundNumber)
            {
                return false;
            }
            return true;
        }

        private static bool HasValidNonCombatPendingChoiceForOwner(ulong ownerNetId, int curCombatGen, int curRound)
        {
            lock (_p2PendingChoiceLock)
            {
                for (int i = 0; i < _p2PendingChoices.Count; i++)
                {
                    P2PendingChoice c = _p2PendingChoices[i];
                    if (c == null) continue;
                    if (ownerNetId != 0UL && c.OwnerNetId != 0UL && c.OwnerNetId != ownerNetId) continue;
                    bool isCombatCard = c.UseCardResult ||
                        (c.HasExactNetResult && c.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                    if (isCombatCard) continue;
                    if (IsHeadlessPendingChoiceValid(true, 0L, c.RegisteredAtMsec, P2PendingChoiceMaxAgeMsec, c.CombatGen, c.RoundNumber, false, curCombatGen, curRound))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // #5.213: a List (not a FIFO Queue) lets the resolver pick the entry that actually
        // belongs to the choice being answered instead of consuming a stale screen's index.
        private static readonly List<P2PendingChoice> _p2PendingChoices = new List<P2PendingChoice>();
        private static readonly object _p2PendingChoiceLock = new object();
        private static long _p2PendingChoiceSuppressUntilMsec;
        private static int _nextPrecomputedToken = 0;
        private const int P2PendingChoiceMaxAgeMsec = 15000;

        private static long SafeNowMsec()
        {
            if (IsGodotNativeLoaded())
            {
                try { return (long)Time.GetTicksMsec(); } catch { }
            }
            return (System.Diagnostics.Stopwatch.GetTimestamp() * 1000L) / Math.Max(1L, System.Diagnostics.Stopwatch.Frequency);
        }

        public static int EnqueueHybridPrecomputedChoice(ulong botNetId, NetPlayerChoiceResult netRes, string source, string cardSummary)
        {
            bool isCombatCardResult = (netRes.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
            return EnqueueHybridPrecomputedChoice(botNetId, netRes, source, cardSummary, isCombatCardResult);
        }

        public static int EnqueueHybridPrecomputedChoice(ulong botNetId, NetPlayerChoiceResult netRes, string source, string cardSummary, bool isCombatCardResult)
        {
            try
            {
                int token = System.Threading.Interlocked.Increment(ref _nextPrecomputedToken);
                lock (_p2PendingChoiceLock)
                {
                    if (_p2PendingChoices.Count >= 32) _p2PendingChoices.RemoveAt(0);
                    int scopeGen, scopeRound;
                    CaptureHeadlessChoiceScope(out scopeGen, out scopeRound);
                    var e = new P2PendingChoice();
                    e.Index = 0;
                    e.CardId = cardSummary ?? "exact-net-result";
                    e.Scores = "";
                    e.Source = source ?? "card-select";
                    e.ExpectedSource = source ?? "card-select";
                    e.RegisteredAtMsec = SafeNowMsec();
                    e.OwnerNetId = botNetId;
                    e.UseCardResult = isCombatCardResult || (netRes.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                    e.ExactNetResult = netRes;
                    e.HasExactNetResult = true;
                    e.PrecomputedToken = token;
                    e.CombatGen = scopeGen;
                    e.RoundNumber = scopeRound;
                    _p2PendingChoices.Add(e);
                }
                return token;
            }
            catch
            {
                return 0;
            }
        }

        public static bool DiscardUnconsumedPrecomputedChoice(ulong botNetId, int token)
        {
            if (token <= 0) return false;
            try
            {
                lock (_p2PendingChoiceLock)
                {
                    for (int i = _p2PendingChoices.Count - 1; i >= 0; i--)
                    {
                        P2PendingChoice c = _p2PendingChoices[i];
                        if (c != null && c.PrecomputedToken == token && (botNetId == 0UL || c.OwnerNetId == botNetId))
                        {
                            _p2PendingChoices.RemoveAt(i);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool TryTakeHybridPrecomputedChoiceForTests(ulong botNetId, out NetPlayerChoiceResult netRes, out int token, out string source)
        {
            return TryTakeHybridPrecomputedChoiceForTests(botNetId, false, out netRes, out token, out source);
        }

        public static bool HasPendingChoiceForBotWithSourcePrefix(ulong ownerNetId, string sourcePrefix)
        {
            if (ownerNetId == 0UL || string.IsNullOrEmpty(sourcePrefix)) return false;
            try
            {
                long now = SafeNowMsec();
                int curCombatGen, curRound;
                CaptureHeadlessChoiceScope(out curCombatGen, out curRound);
                bool isHeadless = HeadlessClimbRuntime.IsHeadlessActive;
                lock (_p2PendingChoiceLock)
                {
                    for (int i = 0; i < _p2PendingChoices.Count; i++)
                    {
                        P2PendingChoice c = _p2PendingChoices[i];
                        if (c == null) continue;
                        if (c.OwnerNetId != 0UL && c.OwnerNetId != ownerNetId) continue;
                        bool isCombatCard = c.UseCardResult ||
                            (c.HasExactNetResult && c.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                        if (!IsHeadlessPendingChoiceValid(isHeadless, now, c.RegisteredAtMsec, P2PendingChoiceMaxAgeMsec, c.CombatGen, c.RoundNumber, isCombatCard, curCombatGen, curRound)) continue;
                        string src = c.ExpectedSource ?? c.Source ?? "";
                        if (DoesPendingSourceMatchFamily(src, sourcePrefix) || src.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool TryTakeHybridPrecomputedChoiceForTests(ulong botNetId, bool preferCombatCard, out NetPlayerChoiceResult netRes, out int token, out string source)
        {
            return TryTakeHybridPrecomputedChoiceForTests(botNetId, preferCombatCard, null, out netRes, out token, out source);
        }

        public static bool TryTakeHybridPrecomputedChoiceForTests(ulong botNetId, bool preferCombatCard, string expectedSourceFamily, out NetPlayerChoiceResult netRes, out int token, out string source)
        {
            netRes = default(NetPlayerChoiceResult);
            token = 0;
            source = null;
            P2PendingChoice p;
            if (TryTakeP2PendingChoice(out p, botNetId, preferCombatCard, expectedSourceFamily) && p != null && p.HasExactNetResult)
            {
                netRes = p.ExactNetResult;
                token = p.PrecomputedToken;
                source = p.ExpectedSource ?? p.Source;
                FlowPatches.HybridCardSelectBridge.ClearLastTokenIfMatch(botNetId, token);
                return true;
            }
            return false;
        }

        public static void ClearP2PendingChoices(string reason)
        {
            try
            {
                FlowPatches.HybridCardSelectBridge.ClearAllTokens();
                lock (_p2PendingChoiceLock)
                {
                    int n = _p2PendingChoices.Count;
                    _p2PendingChoices.Clear();
                    if (n > 0)
                    {
                        BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][LocalDuo] p2-pending-choices-cleared count={0} reason={1}", n, reason ?? "unknown"));
                    }
                }
            }
            catch { }
        }

        public static void ClearP2PendingChoicesForPlayer(ulong playerNetId, string reason)
        {
            if (playerNetId == 0UL)
            {
                ClearP2PendingChoices(reason);
                return;
            }
            try
            {
                FlowPatches.HybridCardSelectBridge.ClearTokensForPlayer(playerNetId);
                lock (_p2PendingChoiceLock)
                {
                    int removed = 0;
                    for (int i = _p2PendingChoices.Count - 1; i >= 0; i--)
                    {
                        P2PendingChoice c = _p2PendingChoices[i];
                        if (c != null && c.OwnerNetId == playerNetId)
                        {
                            _p2PendingChoices.RemoveAt(i);
                            removed++;
                        }
                    }
                    if (removed > 0)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][LocalDuo] p2-pending-choices-cleared-player owner=P{0} count={1} remaining={2} reason={3}",
                            playerNetId, removed, _p2PendingChoices.Count, reason ?? "unknown"));
                    }
                }
            }
            catch { }
        }

        public static void RegisterP2PendingChoice(int index, string cardId, string scores, string source, ulong netId = 0UL)
        {
            try
            {
                if (index < 0) return;
                lock (_p2PendingChoiceLock)
                {
                    if (_p2PendingChoices.Count >= 8) _p2PendingChoices.RemoveAt(0);
                    int scopeGen, scopeRound;
                    CaptureHeadlessChoiceScope(out scopeGen, out scopeRound);
                    var e = new P2PendingChoice();
                    e.Index = index;
                    e.CardId = cardId;
                    e.Scores = scores;
                    e.Source = source;
                    e.RegisteredAtMsec = SafeNowMsec();
                    e.OwnerNetId = netId;
                    e.CombatGen = scopeGen;
                    e.RoundNumber = scopeRound;
                    _p2PendingChoices.Add(e);
                }
            }
            catch { }
        }

        /// <summary>#5.213: register an in-hand card selection that must answer with cards, not an index.</summary>
        public static void RegisterP2CombatCardChoice(int index, List<CardModel> cards, string source, ulong netId)
        {
            try
            {
                if (cards == null || cards.Count == 0 || index < 0 || index >= cards.Count) return;
                lock (_p2PendingChoiceLock)
                {
                    if (_p2PendingChoices.Count >= 8) _p2PendingChoices.RemoveAt(0);
                    int scopeGen, scopeRound;
                    CaptureHeadlessChoiceScope(out scopeGen, out scopeRound);
                    var e = new P2PendingChoice();
                    e.Index = index;
                    e.CardId = cards[index] != null && cards[index].Id != null ? cards[index].Id.Entry : "none";
                    e.Scores = "";
                    e.Source = source ?? "card-select:combat-hand";
                    e.RegisteredAtMsec = SafeNowMsec();
                    e.UseCardResult = true;
                    e.Cards = new List<CardModel>(cards);
                    e.OwnerNetId = netId;
                    e.CombatGen = scopeGen;
                    e.RoundNumber = scopeRound;
                    _p2PendingChoices.Add(e);
                }
            }
            catch { }
        }

        private static bool TryTakeP2PendingChoice(out P2PendingChoice choice)
        {
            return TryTakeP2PendingChoice(out choice, 0UL, false, null);
        }

        private static bool TryTakeP2PendingChoice(out P2PendingChoice choice, ulong ownerNetId, bool preferCombatCard)
        {
            return TryTakeP2PendingChoice(out choice, ownerNetId, preferCombatCard, null);
        }

        /// <summary>
        /// #5.213 + PR-A5: prefer the entry that belongs to this owner, choice shape, and CardSelectCmd
        /// source family (expectedSourceFamily). Prevents stale non-combat entries from Hextech/events
        /// from stealing a FromDeckForUpgrade payload via raw FIFO order.
        /// </summary>
        private static bool TryTakeP2PendingChoice(out P2PendingChoice choice, ulong ownerNetId, bool preferCombatCard, string expectedSourceFamily)
        {
            choice = null;
            try
            {
                long now = SafeNowMsec();
                int curCombatGen, curRound;
                CaptureHeadlessChoiceScope(out curCombatGen, out curRound);
                bool isHeadless = HeadlessClimbRuntime.IsHeadlessActive;
                lock (_p2PendingChoiceLock)
                {
                    // Pass 1: if caller identified a CardSelectCmd method family, match ExpectedSource family first.
                    if (!string.IsNullOrEmpty(expectedSourceFamily))
                    {
                        for (int i = 0; i < _p2PendingChoices.Count; i++)
                        {
                            P2PendingChoice candidate = _p2PendingChoices[i];
                            if (candidate == null) continue;
                            bool candidateIsCombatCard = candidate.UseCardResult ||
                                (candidate.HasExactNetResult && candidate.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                            if (!IsHeadlessPendingChoiceValid(isHeadless, now, candidate.RegisteredAtMsec, P2PendingChoiceMaxAgeMsec, candidate.CombatGen, candidate.RoundNumber, candidateIsCombatCard, curCombatGen, curRound)) continue;
                            if (ownerNetId != 0UL && candidate.OwnerNetId != 0UL && candidate.OwnerNetId != ownerNetId) continue;
                            if (candidateIsCombatCard != preferCombatCard) continue;
                            string candSrc = candidate.ExpectedSource ?? candidate.Source;
                            if (DoesPendingSourceMatchFamily(candSrc, expectedSourceFamily))
                            {
                                choice = candidate;
                                _p2PendingChoices.RemoveAt(i);
                                return true;
                            }
                        }
                    }

                    // Pass 2: general match (skipping entries explicitly tagged for a DIFFERENT CardSelectCmd family).
                    for (int i = 0; i < _p2PendingChoices.Count; i++)
                    {
                        P2PendingChoice candidate = _p2PendingChoices[i];
                        if (candidate == null) continue;
                        bool candidateIsCombatCard = candidate.UseCardResult ||
                            (candidate.HasExactNetResult && candidate.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                        if (!IsHeadlessPendingChoiceValid(isHeadless, now, candidate.RegisteredAtMsec, P2PendingChoiceMaxAgeMsec, candidate.CombatGen, candidate.RoundNumber, candidateIsCombatCard, curCombatGen, curRound)) continue;
                        if (ownerNetId != 0UL && candidate.OwnerNetId != 0UL && candidate.OwnerNetId != ownerNetId) continue;
                        if (candidateIsCombatCard != preferCombatCard) continue;
                        if (!string.IsNullOrEmpty(expectedSourceFamily))
                        {
                            string candFamily = ExtractKnownSourceFamily(candidate.ExpectedSource ?? candidate.Source);
                            if (!string.IsNullOrEmpty(candFamily) && !string.Equals(candFamily, expectedSourceFamily, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }
                        choice = candidate;
                        _p2PendingChoices.RemoveAt(i);
                        return true;
                    }
                    // Drop stale entries so they cannot poison a later choice.
                    for (int i = _p2PendingChoices.Count - 1; i >= 0; i--)
                    {
                        P2PendingChoice stale = _p2PendingChoices[i];
                        if (stale == null)
                        {
                            _p2PendingChoices.RemoveAt(i);
                            continue;
                        }
                        bool staleIsCombatCard = stale.UseCardResult ||
                            (stale.HasExactNetResult && stale.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
                        if (!IsHeadlessPendingChoiceValid(isHeadless, now, stale.RegisteredAtMsec, P2PendingChoiceMaxAgeMsec, stale.CombatGen, stale.RoundNumber, staleIsCombatCard, curCombatGen, curRound))
                            _p2PendingChoices.RemoveAt(i);
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryTakeFreshExactCombatChoice(out P2PendingChoice choice, ulong ownerNetId, int maxAgeMsec)
        {
            choice = null;
            if (ownerNetId == 0UL) return false;
            try
            {
                long now = SafeNowMsec();
                int curCombatGen, curRound;
                CaptureHeadlessChoiceScope(out curCombatGen, out curRound);
                bool isHeadless = HeadlessClimbRuntime.IsHeadlessActive;
                lock (_p2PendingChoiceLock)
                {
                    for (int i = _p2PendingChoices.Count - 1; i >= 0; i--)
                    {
                        P2PendingChoice candidate = _p2PendingChoices[i];
                        if (candidate == null || !candidate.HasExactNetResult) continue;
                        if (candidate.OwnerNetId != ownerNetId) continue;
                        if (candidate.ExactNetResult.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard)
                        {
                            if (!IsHeadlessPendingChoiceValid(isHeadless, now, candidate.RegisteredAtMsec, maxAgeMsec, candidate.CombatGen, candidate.RoundNumber, true, curCombatGen, curRound)) continue;
                            choice = candidate;
                            _p2PendingChoices.RemoveAt(i);
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static FieldInfo _cardRewardCardsField = null;
        private static ConstructorInfo _cardCreationResultCtor = null;

        // ------------------------------------------------------------------
        // #5.189 Task 4.1 - live card-reward screen readers (index legality).
        // ------------------------------------------------------------------
        private static object FindLiveCardRewardScreen()
        {
            try
            {
                Type stackType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack");
                if (stackType == null) return null;
                PropertyInfo inst = stackType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object stack = inst != null ? inst.GetValue(null, null) : null;
                if (stack == null) return null;
                FieldInfo f = AccessTools.Field(stackType, "_overlays");
                IList xs = f != null ? f.GetValue(stack) as IList : null;
                if (xs == null) return null;
                for (int i = xs.Count - 1; i >= 0; i--)
                {
                    object o = xs[i];
                    if (!(o is GodotObject)) continue;
                    if (o.GetType().Name == "NCardRewardSelectionScreen") return o;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Reads the on-screen card options + alternative count; empty when no screen.</summary>
        private static List<CardModel> ReadLiveCardRewardCards(out int alternatives)
        {
            alternatives = 0;
            var cards = new List<CardModel>();
            try
            {
                object screen = FindLiveCardRewardScreen();
                if (screen == null) return cards;
                FieldInfo fOpts = AccessTools.Field(screen.GetType(), "_options");
                IEnumerable opts = fOpts != null ? fOpts.GetValue(screen) as IEnumerable : null;
                if (opts != null)
                {
                    foreach (object o in opts)
                    {
                        if (o == null) continue;
                        object cm = null;
                        try
                        {
                            PropertyInfo p = o.GetType().GetProperty("Card", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            cm = p != null ? p.GetValue(o, null) : null;
                        }
                        catch { }
                        CardModel card = cm as CardModel;
                        if (card != null) cards.Add(card);
                    }
                }
                FieldInfo fAlt = AccessTools.Field(screen.GetType(), "_extraOptions");
                object altObj = fAlt != null ? fAlt.GetValue(screen) : null;
                ICollection altCol = altObj as ICollection;
                if (altCol != null) alternatives = altCol.Count;
            }
            catch { }
            return cards;
        }

        private static bool TryReadLiveCardRewardOptions(out string[] ids, out int cardCount, out int alternatives)
        {
            ids = new string[0];
            cardCount = 0;
            alternatives = 0;
            List<CardModel> cards = ReadLiveCardRewardCards(out alternatives);
            if (cards.Count == 0) return false;
            ids = new string[cards.Count];
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                ids[i] = (c != null && c.Id != null) ? c.Id.Entry : "";
            }
            cardCount = cards.Count;
            return true;
        }

        private static CardModel FindLiveCardRewardCard(int index)
        {
            int alts;
            List<CardModel> cards = ReadLiveCardRewardCards(out alts);
            return index >= 0 && index < cards.Count ? cards[index] : null;
        }

        /// <summary>
        /// Directive #5.171 Task 3: the honest way to read a CardReward's options on this build.
        ///
        ///   CardReward.Cards   -> IEnumerable&lt;CardModel&gt;      (public view)
        ///   CardReward._cards  -> List&lt;CardCreationResult&gt;    (private backing store)
        ///
        /// `Cards as IReadOnlyList<CardCreationResult>` could therefore never succeed, which is why
        /// #5.170 logged `source=fallback-zero` on every live P2 reward. `_cards` is read first; when
        /// it is still empty the public CardModel view is re-wrapped through the
        /// `CardCreationResult(CardModel)` constructor so the shared scorer gets real options either way.
        /// </summary>
        public static List<CardCreationResult> ExtractCardRewardOptions(CardReward cardReward)
        {
            string ignoredOrigin;
            return ExtractCardRewardOptions(cardReward, out ignoredOrigin);
        }

        /// <summary>Same as above, but also reports WHERE the options came from (`_cards` / `Cards`).</summary>
        public static List<CardCreationResult> ExtractCardRewardOptions(CardReward cardReward, out string origin)
        {
            origin = "none";
            var list = new List<CardCreationResult>();
            if (cardReward == null) return list;
            try
            {
                if (_cardRewardCardsField == null)
                {
                    _cardRewardCardsField = typeof(CardReward).GetField("_cards",
                        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
                }
                if (_cardRewardCardsField != null)
                {
                    object raw = _cardRewardCardsField.GetValue(cardReward);
                    System.Collections.IEnumerable seq = raw as System.Collections.IEnumerable;
                    if (seq != null)
                    {
                        foreach (object o in seq)
                        {
                            CardCreationResult ccr = o as CardCreationResult;
                            if (ccr != null && ccr.Card != null) list.Add(ccr);
                        }
                    }
                }
            }
            catch { }
            if (list.Count > 0) { origin = "cards-field"; return list; }
            try
            {
                if (_cardCreationResultCtor == null)
                {
                    _cardCreationResultCtor = typeof(CardCreationResult).GetConstructor(
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new Type[] { typeof(CardModel) }, null);
                }
                System.Collections.IEnumerable cards = cardReward.Cards;
                if (cards != null)
                {
                    foreach (object o in cards)
                    {
                        CardModel c = o as CardModel;
                        if (c == null) continue;
                        CardCreationResult ccr = null;
                        if (_cardCreationResultCtor != null)
                        {
                            try { ccr = _cardCreationResultCtor.Invoke(new object[] { c }) as CardCreationResult; } catch { }
                        }
                        if (ccr != null) list.Add(ccr);
                    }
                }
            }
            catch { }
            if (list.Count > 0) origin = "cards-property";
            return list;
        }

        /// <summary>
        /// Directive #5.171 Task 3: called from the CardReward.OnSelect prefix, i.e. at the point
        /// where `_cards` is guaranteed populated (godot.log:2358 prints
        /// `CardReward:CARD.FLICK_FLACK,CARD.PREDATOR,CARD.HIDDEN_DAGGERS` right before the select).
        /// Re-registers the scored index if the earlier rewards-set pass saw an empty list.
        /// </summary>
        public static void TryResolveP2CardRewardAtSelect(CardReward cardReward)
        {
            try
            {
                if (!IsActive || cardReward == null) return;
                Player owner = null;
                try { owner = cardReward.Player; } catch { }
                if (owner == null) return;
                if (!LocalSquadManager5_209.IsAiBot(owner)) return;
                // This entry point runs AFTER the natives filled `_cards`, so the suppression guard
                // that protects the rewards-set pass must not swallow it.
                _p2PendingChoiceSuppressUntilMsec = 0;
                int rsIdx = 0;
                try { rsIdx = cardReward.RewardsSetIndex; } catch { }
                TryResolveP2CardRewardChoice(cardReward, owner, rsIdx, null);
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] TryResolveP2CardRewardAtSelect error: " + ex.Message);
            }
        }

        /// <summary>
        /// Scores the CardReward for P2 exactly like P1 (EvaluateCardReward already applies
        /// DeckSynergyEvaluator.ScoreCardDraft + ShouldSkipCardReward) and registers the chosen
        /// index for WaitForRemoteChoicePrefix. Returns false when the reward must be skipped.
        /// </summary>
        private static bool TryResolveP2CardRewardChoice(CardReward cardReward, Player p2, int rewardIndex, RewardsSet set)
        {
            if (cardReward == null || p2 == null) return true;
            try
            {
                // Directive #5.171 Task 3: `CardReward.Cards` is IEnumerable<CardModel>, so the old
                // `cardReward.Cards as IReadOnlyList<CardCreationResult>` ALWAYS produced null and
                // every live P2 card reward fell through to `source=fallback-zero`.
                // The real List<CardCreationResult> lives in the private field `_cards`.
                string extractOrigin;
                IReadOnlyList<CardCreationResult> cards = ExtractCardRewardOptions(cardReward, out extractOrigin);
                if (cards != null && cards.Count > 0)
                {
                    GD.Print(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][LocalDuo] P2 CardReward options extracted count={0} source=card-reward:{1}",
                        cards.Count, extractOrigin));
                }
                if (cards == null || cards.Count == 0)
                {
                    // Genuinely not populated yet: CardReward.OnSelectPrefix /
                    // RegisterP2CardSelectCandidates will score it once the natives fill `_cards`.
                    return true;
                }
                string chosenId;
                CardModel chosenCard;
                string source;
                int chosenIdx;
                string coreErr;
                string scoresStr;
                FlowCoordinator.EvaluateCardReward(p2, cards, out chosenId, out chosenCard, out source, out chosenIdx, out coreErr, out scoresStr);
                if (chosenIdx < 0 || chosenCard == null)
                {
                    if (set == null)
                    {
                        // OnSelect is already executing (non-RewardsSet or deferred CardReward):
                        // register the explicit SKIP alternative index so WaitForRemoteChoice submits
                        // Skip instead of falling back to card index 0 (fallback-zero).
                        int skipIdx = cards.Count;
                        try
                        {
                            var alts = MegaCrit.Sts2.Core.Entities.CardRewardAlternatives.CardRewardAlternative.Generate(cardReward);
                            if (alts != null && alts.Count > 0)
                            {
                                for (int ai = 0; ai < alts.Count; ai++)
                                {
                                    if (alts[ai] != null && string.Equals(alts[ai].OptionId, "SKIP", StringComparison.OrdinalIgnoreCase))
                                    {
                                        skipIdx = cards.Count + ai;
                                        break;
                                    }
                                }
                            }
                        }
                        catch { }
                        RegisterP2PendingChoice(skipIdx, "SKIP", scoresStr, "card-reward:skip:" + (source ?? "unknown"), p2.NetId);
                    }
                    GD.Print(string.Format("[AiTeammate][LocalDuo] P2 skipped CardReward via EvaluateCardReward scores={0} source={1}",
                        scoresStr ?? "none", source ?? "unknown"));
                    return false;
                }
                if (chosenIdx >= cards.Count) chosenIdx = 0;
                RegisterP2PendingChoice(chosenIdx, chosenId, scoresStr, "card-reward:" + (source ?? "unknown"), p2.NetId);
                // Suppress the CardSelectCmd registrar while SelectRewardForPlayer drives this grid:
                // otherwise it would enqueue a second, competing index for the same choice.
                if (!HeadlessClimbRuntime.IsHeadlessActive)
                {
                    _p2PendingChoiceSuppressUntilMsec = (long)Time.GetTicksMsec() + 3000;
                }
                GD.Print(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][LocalDuo] P2 CardReward scored rewardIndex={0} idx={1} card={2} source={3} scores={4}",
                    rewardIndex, chosenIdx, chosenId, source ?? "unknown", scoresStr ?? "none"));
            }
            catch (Exception ex)
            {
                GD.PrintErr("[AiTeammate][LocalDuo] TryResolveP2CardRewardChoice error: " + ex.Message);
            }
            return true;
        }

        /// <summary>
        /// Capture hook for CardSelectCmd grids that are NOT a RewardsSet CardReward
        /// (LeadPaperweight / SeaGlass / Orrery / Astrolabe / EmptyCage / Toolbox / event grids).
        /// `methodName` decides the purpose so removal/upgrade/transform use the right model.
        /// </summary>
        public static void RegisterP2CardSelectCandidates(Player player, IReadOnlyList<CardModel> candidates, string methodName)
        {
            try
            {
                if (!IsActive || player == null || candidates == null || candidates.Count < 2) return;
                if (BotNetId != 0 && player.NetId != BotNetId && !TurnCoordinator.IsPlayer2(player)) return;
                if (!HeadlessClimbRuntime.IsHeadlessActive)
                {
                    long now = SafeNowMsec();
                    if (now < _p2PendingChoiceSuppressUntilMsec) return;
                }

                string purpose = ClassifyCardSelectPurpose(methodName);
                CombatState cs = CombatManager.Instance != null && CombatManager.Instance.IsInProgress
                    ? CombatManager.Instance.DebugOnlyGetState() : null;
                if (HeadlessClimbRuntime.IsHeadlessActive && cs == null)
                {
                    int curCombatGen, curRound;
                    CaptureHeadlessChoiceScope(out curCombatGen, out curRound);
                    if (HasValidNonCombatPendingChoiceForOwner(player.NetId, curCombatGen, curRound)) return;
                }
                int remEnergy = (player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0;

                int bestIdx = 0;
                double bestScore = double.MinValue;
                string bestId = "none";
                var scoreEntries = new List<string>();
                if (purpose == "upgrade" && cs == null && AlphaDefectMacroEngine.IsActiveForPlayer(player))
                {
                    try
                    {
                        MacroDecisionResult adUpg = AlphaDefectMacroEngine.EvaluateSmithUpgrade(player, FlowCoordinator.GetRunState() as RunState, candidates);
                        if (adUpg.Success && adUpg.ChosenIndex >= 0 && adUpg.ChosenIndex < candidates.Count && candidates[adUpg.ChosenIndex] != null)
                        {
                            bestIdx = adUpg.ChosenIndex;
                            bestId = candidates[bestIdx].Id != null ? candidates[bestIdx].Id.Entry : "unknown";
                            for (int i = 0; i < candidates.Count; i++)
                            {
                                if (candidates[i] == null) continue;
                                double lg = (adUpg.AllLogits != null && i < adUpg.AllLogits.Length) ? adUpg.AllLogits[i] : 0.0;
                                string cid = candidates[i].Id != null ? candidates[i].Id.Entry : "unknown";
                                scoreEntries.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}:{1:F3}", cid, lg));
                            }
                            RegisterP2PendingChoice(bestIdx, bestId, string.Join(",", scoreEntries.ToArray()), "card-select:alphadefect_onnx", player.NetId);
                            return;
                        }
                    }
                    catch (Exception exAdUpgP2Sel)
                    {
                        HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-card-select upgrade fallback: " + exAdUpgP2Sel.GetType().Name + ": " + exAdUpgP2Sel.Message);
                    }
                }
                for (int i = 0; i < candidates.Count; i++)
                {
                    CardModel c = candidates[i];
                    if (c == null) continue;
                    double sc;
                    if (purpose == "upgrade") sc = DeckSynergyEvaluator.ScoreCardUpgrade(c, player, FlowCoordinator.GetRunState() as RunState);
                    else if (purpose == "remove") sc = DeckSynergyEvaluator.ScoreCardForRemoval(c, player, FlowCoordinator.GetRunState() as RunState, candidates);
                    else if (cs != null) sc = LearnedValueStore.ScoreInCombatCardChoice(cs, player, c, "add_to_hand", remEnergy);
                    else sc = DeckSynergyEvaluator.ScoreCardDraft(c, player, FlowCoordinator.GetRunState() as RunState);
                    string cid = c.Id != null ? c.Id.Entry : "unknown";
                    scoreEntries.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}:{1:F1}", cid, sc));
                    if (sc > bestScore)
                    {
                        bestScore = sc;
                        bestIdx = i;
                        bestId = cid;
                    }
                }
                if (bestScore == double.MinValue) return;
                // Removal grids want the WORST card, so keep idx 0 (the UI's own ordering) for that case.
                if (purpose == "remove") return;
                // #5.213: an in-combat FromHand grid must answer with the actual CardModel(s).
                if (string.Equals(methodName, "FromHand", StringComparison.Ordinal) && cs != null)
                {
                    var handCards = new List<CardModel>();
                    for (int hi = 0; hi < candidates.Count; hi++) if (candidates[hi] != null) handCards.Add(candidates[hi]);
                    RegisterP2CombatCardChoice(bestIdx, handCards, "card-select:FromHand", player.NetId);
                    GD.Print(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][LocalDuo] P2 combat-hand choice registered purpose={0} idx={1} card={2} candidates={3}",
                        purpose, bestIdx, bestId, handCards.Count));
                    return;
                }
                RegisterP2PendingChoice(bestIdx, bestId, string.Join(",", scoreEntries.ToArray()), "card-select:" + (methodName ?? "unknown"), player.NetId);
                GD.Print(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[AiTeammate][LocalDuo] P2 card-select scored purpose={0} method={1} idx={2} card={3}",
                    purpose, methodName ?? "unknown", bestIdx, bestId));
            }
            catch { }
        }

        private static string ClassifyCardSelectPurpose(string methodName)
        {
            string m = (methodName ?? "").ToLowerInvariant();
            if (m.Contains("upgrade")) return "upgrade";
            if (m.Contains("remove")) return "remove";
            if (m.Contains("transform")) return "transform";
            if (m.Contains("enchant")) return "enchant";
            return "pick";
        }

        public static void SetReadyToBeginEnemyTurnPrefix(Player player, ref Func<Task> actionDuringEnemyTurn)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                if (!IsActive || player == null) return;
                CombatState cs = CombatManager.Instance != null ? CombatManager.Instance.DebugOnlyGetState() : null;
                int round = cs != null ? cs.RoundNumber : -1;
                if (player.NetId == HostNetId)
                {
                    _cachedEnemyTurnAction = actionDuringEnemyTurn;
                    _cachedEnemyTurnRound = round;
                }
                else if (LocalSquadManager5_209.IsAiBotNetId(player.NetId) && actionDuringEnemyTurn == null && _cachedEnemyTurnAction != null && _cachedEnemyTurnRound == round)
                {
                    // Directive #5.332 (C-6): Preserve _cachedEnemyTurnAction for all AI bots in this round (3P/4P).
                    actionDuringEnemyTurn = _cachedEnemyTurnAction;
                }
            }
            catch { }
        }

        private static bool _pendingAbandonOrGameOverSaveCleanup = false;

        private static void TryDeleteLocalDuoMultiplayerSave(string reason)
        {
            try
            {
                if (SaveManager.Instance != null && SaveManager.Instance.HasMultiplayerRunSave)
                {
                    SaveManager.Instance.DeleteCurrentMultiplayerRun();
                    LogInfo(string.Format("[AiTeammate][LocalDuo] Deleted current_run_mp.save reason={0}", reason ?? "unknown"));
                }
            }
            catch (Exception ex)
            {
                LogInfo("[AiTeammate][LocalDuo] DeleteCurrentMultiplayerRun warning (" + (reason ?? "unknown") + "): " + ex.Message);
            }
        }

        public static void RunAbandonInternalPostfix()
        {
            try
            {
                if (!IsActive || ObserverMode.IsObserverOnlyActive()) return;
                _pendingAbandonOrGameOverSaveCleanup = true;
                TryDeleteLocalDuoMultiplayerSave("RunManager.AbandonInternal");
            }
            catch { }
        }

        public static void GameOverReturnToMainMenuPrefix()
        {
            try
            {
                if (!IsActive || ObserverMode.IsObserverOnlyActive()) return;
                _pendingAbandonOrGameOverSaveCleanup = true;
                TryDeleteLocalDuoMultiplayerSave("NGameOverScreen.ReturnToMainMenu");
            }
            catch { }
        }

        public static void RunCleanUpPostfix()
        {
            ObserverMode.InvalidateCache();
            SpireNetBrainAdapter.ResetForNewRun();
            bool shouldCleanAbandonedSave = _pendingAbandonOrGameOverSaveCleanup
                && !ObserverMode.IsObserverOnlyActive()
                && (_activeHost != null || IsActive);
            _pendingAbandonOrGameOverSaveCleanup = false;
            if (shouldCleanAbandonedSave)
            {
                TryDeleteLocalDuoMultiplayerSave("RunManager.CleanUp:abandoned-or-gameover");
            }
            if (_activeHost != null && (RunManager.Instance == null || RunManager.Instance.NetService == null || object.ReferenceEquals(RunManager.Instance.NetService, _activeService)))
            {
                DeactivateForRealMultiplayerOrMenu("RunManager.CleanUp");
            }
            ClearP2PendingChoices("RunManager.CleanUp");
            bool wasHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("RunManager.CleanUp");
            if (!wasHybrid && ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            _resolvedChoiceIds.Clear(); _resolvedChoiceKeys.Clear();
            _handledRewardsSetIds.Clear();
            _cachedEnemyTurnAction = null;
            _cachedEnemyTurnRound = -1;
            _currentSenderId = HostNetId;
        }

        private static FieldInfo _fCursorTranslator;
        private static FieldInfo _fMapBgContainer;
        private static MethodInfo _mStopCursorOverride;

        public static bool SyncLocalMousePosPrefix(object __instance)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            if (__instance == null) return true;
            try
            {
                if (_fCursorTranslator == null)
                {
                    _fCursorTranslator = __instance.GetType().GetField("_cursorTranslator", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                object translator = _fCursorTranslator != null ? _fCursorTranslator.GetValue(__instance) : null;
                if (translator == null) return true;

                bool invalid = false;
                GodotObject go = translator as GodotObject;
                if (go != null && !GodotObject.IsInstanceValid(go))
                {
                    invalid = true;
                }
                else if (translator is MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen)
                {
                    if (_fMapBgContainer == null)
                    {
                        _fMapBgContainer = translator.GetType().GetField("_mapBgContainer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                            ?? translator.GetType().GetField("_mapBg", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    }
                    object mapBg = _fMapBgContainer != null ? _fMapBgContainer.GetValue(translator) : null;
                    if (mapBg == null || (mapBg is GodotObject && !GodotObject.IsInstanceValid((GodotObject)mapBg)))
                    {
                        invalid = true;
                    }
                }

                if (invalid)
                {
                    InvokeStopOverridingCursorPositioning(__instance);
                    return false;
                }
            }
            catch (ObjectDisposedException)
            {
                InvokeStopOverridingCursorPositioning(__instance);
                return false;
            }
            catch { }
            return true;
        }

        public static Exception SyncLocalMousePosFinalizer(object __instance, Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception is ObjectDisposedException)
            {
                InvokeStopOverridingCursorPositioning(__instance);
                return null;
            }
            return __exception;
        }

        private static void InvokeStopOverridingCursorPositioning(object syncInstance)
        {
            if (syncInstance == null) return;
            try
            {
                if (_mStopCursorOverride == null)
                {
                    _mStopCursorOverride = syncInstance.GetType().GetMethod("StopOverridingCursorPositioning", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                if (_mStopCursorOverride != null)
                {
                    _mStopCursorOverride.Invoke(syncInstance, null);
                }
            }
            catch { }
        }

        private static Player GetBotPlayer()
        {
            try
            {
                RunState runState = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (runState != null)
                {
                    Player p = runState.GetPlayer(BotNetId);
                    if (p != null) return p;
                    if (runState.Players != null && runState.Players.Count > 1)
                    {
                        return runState.Players[1];
                    }
                }
            }
            catch { }
            return null;
        }
    }

    public static class LocManagerSmartFormatThreadSafePatch
    {
        private static readonly object _smartFormatLock = new object();
        private static MethodInfo _originalGetFormattedText;
        private static MethodInfo _originalSmartFormatterFormat;
        [ThreadStatic]
        private static bool _inGetFormattedText;
        [ThreadStatic]
        private static bool _inSmartFormatterFormat;

        public static void SetOriginalGetFormattedText(MethodInfo method)
        {
            _originalGetFormattedText = method;
        }

        public static void SetOriginalSmartFormatterFormat(MethodInfo method)
        {
            _originalSmartFormatterFormat = method;
        }

        private static bool RunLocked(ref bool reentrantFlag, MethodInfo orig, object instance, object[] args, ref string result)
        {
            if (reentrantFlag || orig == null)
            {
                return true;
            }

            lock (_smartFormatLock)
            {
                reentrantFlag = true;
                try
                {
                    object res = orig.Invoke(instance, args);
                    result = res != null ? res.ToString() : string.Empty;
                }
                catch
                {
                    if (result == null) result = string.Empty;
                }
                finally
                {
                    reentrantFlag = false;
                }
            }
            return false;
        }

        public static bool PrefixGetFormattedText(object __instance, ref string __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            return RunLocked(ref _inGetFormattedText, _originalGetFormattedText, __instance, null, ref __result);
        }

        public static bool PrefixSmartFormatterFormat(object __instance, object __0, object __1, ref string __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            return RunLocked(ref _inSmartFormatterFormat, _originalSmartFormatterFormat, __instance, new object[] { __0, __1 }, ref __result);
        }
    }
}
