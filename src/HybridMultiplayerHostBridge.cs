using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace AiTeammate
{
    /// <summary>
    /// Directive v1.2.0-M2 (Module 1): Thread-safe virtual bot roster for real Steam/ENet
    /// hybrid multiplayer rooms. Remote human clients never install AiTeammate; all virtual
    /// bot IDs sit in a synthetic Steam64 reserved band (76561197960265728 + 0xFFFFFF01..+3)
    /// and are driven by the host through serialized INetMessage -> OnPacketReceived on deferred ticks.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class HybridRoomRoster
    {
        public const ulong VirtualBotBaseNetId = 76561197960265728UL + 0xFFFFFF00UL;
        public const int MaxVirtualBotSlots = 3;

        public sealed class VirtualBotEntry
        {
            public ulong NetId;
            public int SlotIndex;
            public string CharacterEntry;
            public CharacterModel Character;
            public bool PendingProfileSync;
            public double RegisteredAtSec;
        }

        private static readonly object _rosterLock = new object();
        private static readonly Dictionary<ulong, VirtualBotEntry> _virtualBots = new Dictionary<ulong, VirtualBotEntry>();
        private static readonly List<ulong> _orderedBotNetIds = new List<ulong>();
        private static volatile NetHostGameService _activeHostService;
        private static volatile StartRunLobby _activeStartLobby;
        private static volatile LoadRunLobby _activeLoadLobby;
        private static volatile NCharacterSelectScreen _activeCharSelectScreen;
        private static volatile bool _forceTestHostContext = false;

        public static ulong GetVirtualBotNetIdForSlot(int slotIndex)
        {
            if (slotIndex < 1 || slotIndex > MaxVirtualBotSlots) return 0UL;
            return VirtualBotBaseNetId + (ulong)slotIndex;
        }

        public static bool IsVirtualBotReservedRange(ulong netId)
        {
            return netId >= (VirtualBotBaseNetId + 1UL) && netId <= (VirtualBotBaseNetId + (ulong)MaxVirtualBotSlots);
        }

        public static bool IsRegisteredVirtualBot(ulong netId)
        {
            if (netId == 0UL) return false;
            lock (_rosterLock)
            {
                return _virtualBots.ContainsKey(netId);
            }
        }

        public static int GetRegisteredBotCount()
        {
            lock (_rosterLock)
            {
                return _orderedBotNetIds.Count;
            }
        }

        public static List<ulong> GetRegisteredBotNetIds()
        {
            lock (_rosterLock)
            {
                return new List<ulong>(_orderedBotNetIds);
            }
        }

        public static int GetBotSlotNumber(ulong netId)
        {
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (_virtualBots.TryGetValue(netId, out e) && e != null)
                {
                    return e.SlotIndex;
                }
            }
            if (IsVirtualBotReservedRange(netId))
            {
                return (int)(netId - VirtualBotBaseNetId);
            }
            return 0;
        }

        public static CharacterModel GetBotCharacter(ulong netId)
        {
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (_virtualBots.TryGetValue(netId, out e) && e != null)
                {
                    return e.Character;
                }
                return null;
            }
        }

        public static bool SetBotCharacter(ulong netId, CharacterModel character)
        {
            if (netId == 0UL) return false;
            bool updated = false;
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (_virtualBots.TryGetValue(netId, out e) && e != null)
                {
                    e.Character = character;
                    e.CharacterEntry = (character != null && character.Id != null) ? character.Id.Entry : "IRONCLAD";
                    e.PendingProfileSync = true;
                    updated = true;
                }
            }
            if (updated)
            {
                ObserverMode.InvalidateCache();
            }
            return updated;
        }

        internal static bool GetBotCharacterAndSyncState(ulong netId, out CharacterModel character, out bool pendingProfileSync)
        {
            character = null;
            pendingProfileSync = false;
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (_virtualBots.TryGetValue(netId, out e) && e != null)
                {
                    character = e.Character;
                    pendingProfileSync = e.PendingProfileSync;
                    return true;
                }
                return false;
            }
        }

        internal static void MarkPendingProfileSync(ulong netId, bool pending)
        {
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (_virtualBots.TryGetValue(netId, out e) && e != null)
                {
                    e.PendingProfileSync = pending;
                }
            }
        }

        public static void SetActiveLobbyContext(NetHostGameService hostService, StartRunLobby lobby, NCharacterSelectScreen screen)
        {
            lock (_rosterLock)
            {
                if (hostService != null) _activeHostService = hostService;
                if (lobby != null) _activeStartLobby = lobby;
                if (screen != null) _activeCharSelectScreen = screen;
            }
        }

        public static NetHostGameService GetActiveHostService()
        {
            NetHostGameService svc = _activeHostService;
            if (svc != null && svc.IsConnected) return svc;
            try
            {
                if (RunManager.Instance != null)
                {
                    NetHostGameService runSvc = RunManager.Instance.NetService as NetHostGameService;
                    if (runSvc != null && runSvc.IsConnected)
                    {
                        _activeHostService = runSvc;
                        return runSvc;
                    }
                }
            }
            catch { }
            return svc;
        }

        public static StartRunLobby GetActiveStartLobby()
        {
            return _activeStartLobby;
        }

        public static void SetActiveLoadLobbyContext(NetHostGameService hostService, LoadRunLobby loadLobby)
        {
            lock (_rosterLock)
            {
                if (hostService != null) _activeHostService = hostService;
                _activeLoadLobby = loadLobby;
            }
        }

        public static LoadRunLobby GetActiveLoadLobby()
        {
            return _activeLoadLobby;
        }

        public static void ClearActiveLoadLobbyOnly()
        {
            lock (_rosterLock)
            {
                _activeLoadLobby = null;
            }
        }

        public static NCharacterSelectScreen GetActiveCharSelectScreen()
        {
            return _activeCharSelectScreen;
        }

        public static void SetTestHostContextForUnitTests(bool enabled)
        {
            _forceTestHostContext = enabled;
            ObserverMode.InvalidateCache();
        }

        public static bool RegisterVirtualBot(ulong netId, int slotIndex, CharacterModel character, NetHostGameService hostService, bool pendingProfileSync)
        {
            if (!IsVirtualBotReservedRange(netId)) return false;
            lock (_rosterLock)
            {
                if (hostService != null) _activeHostService = hostService;
                VirtualBotEntry entry;
                if (!_virtualBots.TryGetValue(netId, out entry) || entry == null)
                {
                    entry = new VirtualBotEntry();
                    _virtualBots[netId] = entry;
                    if (!_orderedBotNetIds.Contains(netId))
                    {
                        _orderedBotNetIds.Add(netId);
                    }
                }
                entry.NetId = netId;
                entry.SlotIndex = slotIndex;
                entry.Character = character;
                entry.CharacterEntry = (character != null && character.Id != null) ? character.Id.Entry : "IRONCLAD";
                entry.PendingProfileSync = pendingProfileSync;
                entry.RegisteredAtSec = SafeNowSec();
            }
            ObserverMode.InvalidateCache();
            return true;
        }

        public static bool UnregisterVirtualBot(ulong netId)
        {
            bool removed;
            lock (_rosterLock)
            {
                removed = _virtualBots.Remove(netId);
                _orderedBotNetIds.Remove(netId);
            }
            ObserverMode.InvalidateCache();
            return removed;
        }

        public static void Clear(string reason)
        {
            int prevCount;
            lock (_rosterLock)
            {
                prevCount = _orderedBotNetIds.Count;
                _virtualBots.Clear();
                _orderedBotNetIds.Clear();
                _activeHostService = null;
                _activeStartLobby = null;
                _activeLoadLobby = null;
                _activeCharSelectScreen = null;
                _forceTestHostContext = false;
            }
            HybridHostIsolationPolicy.ClearCachedPeerStats();
            ObserverMode.InvalidateCache();
            if (prevCount > 0)
            {
                LogBridgeInfo(string.Format("[AiTeammate][Hybrid] Roster cleared count={0} reason={1}", prevCount, reason ?? "unknown"));
            }
        }

        internal static bool IsClientOrLoopbackBlocked(NetGameType netType, bool localDuoActive)
        {
            if (netType == NetGameType.Client) return true;
            if (localDuoActive) return true;
            if (netType == NetGameType.Singleplayer && !_forceTestHostContext) return true;
            return false;
        }

        /// <summary>
        /// True ONLY when this process is an active multiplayer Host (NOT Client, NOT LocalLoopback, NOT Singleplayer)
        /// with at least one registered virtual bot. Does not consult ObserverMode.IsObserverOnlyActive() so ObserverMode
        /// can safely query HasRegisteredHybridBotsForHost() without recursion.
        /// </summary>
        public static bool HasHybridRealMultiplayerBots()
        {
            int count;
            lock (_rosterLock)
            {
                count = _orderedBotNetIds.Count;
            }
            if (count <= 0) return false;
            if (LocalDuoHost.IsLocalDuoHostActive) return false;
            NetGameType ngt = ObserverMode.GetCurrentNetGameTypeSafe();
            if (IsClientOrLoopbackBlocked(ngt, false)) return false;
            return _forceTestHostContext || ngt == NetGameType.Host;
        }

        public static bool IsHybridRealMultiplayerBot(ulong netId)
        {
            if (netId == 0UL || !IsVirtualBotReservedRange(netId)) return false;
            if (!HasHybridRealMultiplayerBots()) return false;
            lock (_rosterLock)
            {
                return _virtualBots.ContainsKey(netId);
            }
        }

        public static bool HasHybridRealMultiplayerBotForPlayer(Player player)
        {
            return player != null && IsHybridRealMultiplayerBot(player.NetId);
        }

        /// <summary>
        /// Type-A Host-Managed Bot predicate: returns true for BOTH local loopback bots (2..4)
        /// AND real online hybrid-room virtual bots (76561197960265728 + 0xFFFFFF01..+3), while
        /// strictly rejecting remote humans, Client processes, and vanilla singleplayer.
        /// </summary>
        public static bool IsHostManagedBot(ulong netId)
        {
            if (netId == 0UL) return false;
            if (ObserverMode.IsObserverOnlyActive()) return false;
            if (LocalDuoHost.IsLocalDuoHostActive)
            {
                return LocalSquadManager5_209.IsLoopbackManagedBotNetId(netId, LocalSquadManager5_209.ResolveActivePartySize());
            }
            return IsHybridRealMultiplayerBot(netId);
        }

        /// <summary>
        /// Type-A aggregate predicate: true when Host currently manages >= 1 AI bot in EITHER
        /// LocalDuoHost loopback OR a real Steam/ENet hybrid room.
        /// </summary>
        public static bool HasAnyManagedAiBot()
        {
            if (ObserverMode.IsObserverOnlyActive()) return false;
            if (LocalDuoHost.IsLocalDuoHostActive) return true;
            return HasHybridRealMultiplayerBots();
        }

        /// <summary>
        /// Pure evaluator for offline unit tests and save checks.
        /// Extracts all virtual bot SerializablePlayer entries in save order.
        /// </summary>
        public static List<SerializablePlayer> ExtractVirtualBotPlayersFromSave(SerializableRun save)
        {
            List<SerializablePlayer> result = new List<SerializablePlayer>();
            if (save == null || save.Players == null) return result;
            for (int i = 0; i < save.Players.Count; i++)
            {
                SerializablePlayer sp = save.Players[i];
                if (sp != null && IsVirtualBotReservedRange(sp.NetId))
                {
                    result.Add(sp);
                }
            }
            return result;
        }

        /// <summary>
        /// Pure evaluator for offline unit tests and save checks.
        /// True when a multiplayer SerializableRun contains any player in the reserved virtual bot ID band.
        /// </summary>
        public static bool ContainsVirtualBotSavePlayers(SerializableRun save)
        {
            return ExtractVirtualBotPlayersFromSave(save).Count > 0;
        }

        internal static bool TryMarkPendingProfileSyncConsumed(ulong netId, out CharacterModel charModel)
        {
            charModel = null;
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (!_virtualBots.TryGetValue(netId, out e) || e == null || !e.PendingProfileSync)
                {
                    return false;
                }
                e.PendingProfileSync = false;
                charModel = e.Character;
                return true;
            }
        }

        internal static bool TryPeekPendingProfileSync(ulong netId, out CharacterModel charModel)
        {
            charModel = null;
            lock (_rosterLock)
            {
                VirtualBotEntry e;
                if (!_virtualBots.TryGetValue(netId, out e) || e == null || !e.PendingProfileSync)
                {
                    return false;
                }
                charModel = e.Character;
                return true;
            }
        }

        private static double SafeNowSec()
        {
            return (double)System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        }

        internal static void LogBridgeInfo(string msg)
        {
            LocalDuoHost.LogInfo(msg);
        }
    }

    /// <summary>
    /// M2 Virtual Peer Packet Pump & Serialization Engine.
    /// Guarantees ALL hybrid-room bot actions become wire-identical INetMessage byte arrays
    /// delivered on a deferred main-thread tick via NetHostGameService.OnPacketReceived(botNetId, bytes).
    /// Zero synchronous re-entry inside Harmony hooks or transport calls.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class HybridVirtualPeerPump
    {
        public sealed class QueuedBotPacket
        {
            public NetHostGameService HostService;
            public ulong BotNetId;
            public byte[] PacketBytes;
            public NetTransferMode Mode;
            public int Channel;
            public string Tag;
            public bool IsPlayerChoice;
        }

        public sealed class PendingLocationSettledMessage
        {
            public NetHostGameService HostService;
            public ulong BotNetId;
            public INetMessage Message;
            public Func<RunLocation, INetMessage> RefreshLocationFn;
            public string Tag;
            public int RunGen;
            public int TotalFloor;
            public double EnqueuedAtSec;
            public string ExpectedSemantic;
            public Action OnFlushed;
        }

        private static readonly object _queueLock = new object();
        private static readonly object _readerLock = new object();
        private static readonly Queue<QueuedBotPacket> _highPriorityQueue = new Queue<QueuedBotPacket>();
        private static readonly Queue<QueuedBotPacket> _outboundQueue = new Queue<QueuedBotPacket>();
        private static readonly List<PendingLocationSettledMessage> _locationSettledQueue = new List<PendingLocationSettledMessage>();
        private static readonly List<string> _recentHostToBot = new List<string>(24);
        private static readonly List<string> _recentBotToHost = new List<string>(24);
        private static readonly List<string> _recentExceptions = new List<string>(16);
        private static readonly PacketWriter _sharedWriter = new PacketWriter();
        private static readonly PacketReader _sharedReader = new PacketReader();
        private static bool _isFlushing = false;
        private static int _totalEnqueuedCount = 0;
        private static int _totalFlushedCount = 0;

        public static int PendingCount
        {
            get
            {
                lock (_queueLock)
                {
                    return _highPriorityQueue.Count + _outboundQueue.Count;
                }
            }
        }

        public static int HighPriorityPendingCount
        {
            get
            {
                lock (_queueLock)
                {
                    return _highPriorityQueue.Count;
                }
            }
        }

        public static int NormalPendingCount
        {
            get
            {
                lock (_queueLock)
                {
                    return _outboundQueue.Count;
                }
            }
        }

        public static int TotalEnqueuedCount
        {
            get { return _totalEnqueuedCount; }
        }

        public static int TotalFlushedCount
        {
            get { return _totalFlushedCount; }
        }

        public static int LocationSettledPendingCount
        {
            get
            {
                lock (_queueLock)
                {
                    return _locationSettledQueue.Count;
                }
            }
        }

        public static void Clear()
        {
            lock (_queueLock)
            {
                _highPriorityQueue.Clear();
                _outboundQueue.Clear();
                _locationSettledQueue.Clear();
                _recentHostToBot.Clear();
                _recentBotToHost.Clear();
                _recentExceptions.Clear();
            }
            HybridActionResumeAfterChoicePatch.Clear();
        }

        public static List<QueuedBotPacket> SnapshotPendingPacketsForTests()
        {
            lock (_queueLock)
            {
                List<QueuedBotPacket> snap = new List<QueuedBotPacket>(_highPriorityQueue.Count + _outboundQueue.Count);
                snap.AddRange(_highPriorityQueue);
                snap.AddRange(_outboundQueue);
                return snap;
            }
        }

        public static bool HasQueuedPacketWithTag(ulong botNetId, string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            lock (_queueLock)
            {
                foreach (QueuedBotPacket p in _highPriorityQueue)
                {
                    if (p != null && p.BotNetId == botNetId && p.Tag == tag) return true;
                }
                foreach (QueuedBotPacket p in _outboundQueue)
                {
                    if (p != null && p.BotNetId == botNetId && p.Tag == tag) return true;
                }
            }
            return false;
        }

        public static bool HasLocationSettledPacketWithTag(ulong botNetId, string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            lock (_queueLock)
            {
                for (int i = 0; i < _locationSettledQueue.Count; i++)
                {
                    PendingLocationSettledMessage item = _locationSettledQueue[i];
                    if (item != null && item.BotNetId == botNetId && item.Tag == tag) return true;
                }
            }
            return false;
        }

        public static bool HasQueuedPlayerChoicePacket(ulong botNetId)
        {
            lock (_queueLock)
            {
                foreach (QueuedBotPacket p in _highPriorityQueue)
                {
                    if (p != null && p.BotNetId == botNetId && (p.IsPlayerChoice || p.Tag == "HybridCardSelectChoice")) return true;
                }
                foreach (QueuedBotPacket p in _outboundQueue)
                {
                    if (p != null && p.BotNetId == botNetId && (p.IsPlayerChoice || p.Tag == "HybridCardSelectChoice")) return true;
                }
            }
            return false;
        }

        public static bool ShouldExpireLocationSettledItemPure(string tag, int itemRunGen, int curRunGen, int itemFloor, int curFloor, double ageSec)
        {
            if (itemRunGen != curRunGen || itemFloor != curFloor) return true;
            if (string.Equals(tag, "RestSiteOptionChosen", StringComparison.Ordinal))
            {
                return false;
            }
            return ageSec > 15.0;
        }

        public static int ResolveLiveRestSiteOptionIndex(IList liveOptions, string targetSemantic, int fallbackIndex)
        {
            if (liveOptions == null || liveOptions.Count == 0 || string.IsNullOrEmpty(targetSemantic))
            {
                return fallbackIndex;
            }
            string exactVanillaType = null;
            if (string.Equals(targetSemantic, "smith", StringComparison.OrdinalIgnoreCase)) exactVanillaType = "SmithRestSiteOption";
            else if (string.Equals(targetSemantic, "heal", StringComparison.OrdinalIgnoreCase)) exactVanillaType = "HealRestSiteOption";
            else if (string.Equals(targetSemantic, "mend", StringComparison.OrdinalIgnoreCase)) exactVanillaType = "MendRestSiteOption";
            else if (string.Equals(targetSemantic, "dig", StringComparison.OrdinalIgnoreCase)) exactVanillaType = "DigRestSiteOption";

            int semanticMatchIdx = -1;
            for (int i = 0; i < liveOptions.Count; i++)
            {
                object opt = liveOptions[i];
                if (opt == null) continue;
                bool enabled = true;
                try
                {
                    PropertyInfo pEn = AccessTools.Property(opt.GetType(), "IsEnabled");
                    if (pEn != null) enabled = Convert.ToBoolean(pEn.GetValue(opt, null));
                }
                catch { }
                if (!enabled) continue;

                string tName = opt.GetType().Name;
                if (exactVanillaType != null && string.Equals(tName, exactVanillaType, StringComparison.Ordinal))
                {
                    return i;
                }
                if (semanticMatchIdx < 0 && string.Equals(FlowCoordinator.GetRestOptionSemantic(opt), targetSemantic, StringComparison.OrdinalIgnoreCase))
                {
                    semanticMatchIdx = i;
                }
            }
            return semanticMatchIdx >= 0 ? semanticMatchIdx : fallbackIndex;
        }

        private static INetMessage RefreshRestSiteOptionIndexIfNeeded(ulong botNetId, INetMessage msg, string expectedSemantic)
        {
            if (msg == null || string.IsNullOrEmpty(expectedSemantic)) return msg;
            if (!(msg is MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage)) return msg;
            MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage optMsg =
                (MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage)msg;
            if (optMsg.type != MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexType.RestSite) return msg;
            if (!LocalDuoHost.IsGodotNativeLoaded() || RunManager.Instance == null) return msg;
            try
            {
                RestSiteSynchronizer sync = RunManager.Instance.RestSiteSynchronizer;
                RunState rs = RunManager.Instance.DebugOnlyGetState();
                if (sync == null || rs == null || rs.Players == null) return msg;
                Player bot = null;
                for (int pi = 0; pi < rs.Players.Count; pi++)
                {
                    if (rs.Players[pi] != null && rs.Players[pi].NetId == botNetId)
                    {
                        bot = rs.Players[pi];
                        break;
                    }
                }
                if (bot == null) return msg;
                MethodInfo mGetOpts = AccessTools.Method(sync.GetType(), "GetOptionsForPlayer", new Type[] { typeof(Player) });
                if (mGetOpts == null) return msg;
                IList liveOptions = mGetOpts.Invoke(sync, new object[] { bot }) as IList;
                if (liveOptions == null || liveOptions.Count == 0) return msg;
                int oldIdx = (int)optMsg.optionIndex;
                int newIdx = ResolveLiveRestSiteOptionIndex(liveOptions, expectedSemantic, oldIdx);
                if (newIdx >= 0 && newIdx != oldIdx)
                {
                    optMsg.optionIndex = (uint)newIdx;
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Refreshed RestSiteOptionChosen index bot=P{0} sem={1} oldIdx={2} newIdx={3} optCount={4}",
                        botNetId, expectedSemantic, oldIdx, newIdx, liveOptions.Count));
                    return optMsg;
                }
            }
            catch { }
            return msg;
        }

        private static void AppendBoundedLog(List<string> list, string entry, int maxItems)
        {
            if (string.IsNullOrEmpty(entry)) return;
            while (list.Count >= maxItems) list.RemoveAt(0);
            list.Add(entry);
        }

        public static void RecordHostToBotIntercept(ulong botNetId, string summary)
        {
            lock (_queueLock)
            {
                AppendBoundedLog(_recentHostToBot, "H->B[" + botNetId + "] " + summary, 20);
            }
        }

        public static void RecordBotToHostInjected(ulong botNetId, string summary)
        {
            lock (_queueLock)
            {
                AppendBoundedLog(_recentBotToHost, "B->H[" + botNetId + "] " + summary, 20);
            }
        }

        public static void RecordPumpException(string err)
        {
            lock (_queueLock)
            {
                AppendBoundedLog(_recentExceptions, err, 10);
            }
        }

        public static List<string> SnapshotRecentHostToBot()
        {
            lock (_queueLock) { return new List<string>(_recentHostToBot); }
        }

        public static List<string> SnapshotRecentBotToHost()
        {
            lock (_queueLock) { return new List<string>(_recentBotToHost); }
        }

        public static List<string> SnapshotRecentExceptions()
        {
            lock (_queueLock) { return new List<string>(_recentExceptions); }
        }

        public static bool IsHighPriorityBarrierMessage(INetMessage message, string tag)
        {
            if (message is SyncPlayerDataMessage
                || message is RestSiteSkippedMessage
                || message is RewardSetSkippedMessage
                || message is HeartbeatResponseMessage
                || message is MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.ExitingMerchantRoomMessage)
            {
                return true;
            }
            if (message is RequestEnqueueActionMessage)
            {
                RequestEnqueueActionMessage req = (RequestEnqueueActionMessage)message;
                if (req.action is NetReadyToBeginEnemyTurnAction || req.action is NetVoteToMoveToNextActAction)
                {
                    return true;
                }
            }
            return tag == "combat-sync" || tag == "combat-sync-retry" || tag == "restsite-skip" || tag == "rewardset-skip"
                || tag == "heartbeat" || tag == "HeartbeatResponse" || tag == "ready-enemy-turn"
                || tag == "act-vote" || tag == "watchdog-ready-enemy-turn";
        }

        /// <summary>
        /// Serializes an INetMessage identically to NetMessageBus.SerializeMessage:
        /// [8-bit MessageTypes.ToId][64-bit senderId][IPacketSerializable payload].
        /// Returns null cleanly if MessageTypes has not been initialized or msg is null.
        /// </summary>
        public static byte[] SerializeBotMessagePacket(INetMessage message, ulong senderId)
        {
            if (message == null || senderId == 0UL) return null;
            lock (_queueLock)
            {
                try
                {
                    _sharedWriter.Reset();
                    int id = MessageTypes.ToId(message);
                    _sharedWriter.WriteByte((byte)id, 8);
                    _sharedWriter.WriteULong(senderId, 64);
                    message.Serialize(_sharedWriter);
                    int byteLen = _sharedWriter.BytePosition;
                    if (byteLen <= 0 || _sharedWriter.Buffer == null || _sharedWriter.Buffer.Length < byteLen)
                    {
                        return null;
                    }
                    byte[] copy = new byte[byteLen];
                    Buffer.BlockCopy(_sharedWriter.Buffer, 0, copy, 0, byteLen);
                    return copy;
                }
                catch (Exception ex)
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] SerializeBotMessagePacket error msg={0} sender={1}: {2}",
                        message.GetType().Name, senderId, ex.Message));
                    return null;
                }
            }
        }

        private static byte[] SerializeBotMessagePacketForHost(NetHostGameService hostSvc, INetMessage message, ulong senderId)
        {
            // Directive #5.332 (Issue #6): Always serialize bot responses via isolated _sharedWriter.
            // Never call host _messageBus.SerializeMessage<T>, which overwrites the shared broadcast buffer in-place.
            return SerializeBotMessagePacket(message, senderId);
        }

        public static bool EnqueueBotMessageToHost(NetHostGameService hostSvc, ulong botNetId, INetMessage message, string tag = null, int channel = 0)
        {
            if (hostSvc == null) hostSvc = HybridRoomRoster.GetActiveHostService();
            if (hostSvc == null || !hostSvc.IsConnected || message == null) return false;
            if (!HybridRoomRoster.IsVirtualBotReservedRange(botNetId) && !HybridRoomRoster.IsRegisteredVirtualBot(botNetId))
            {
                return false;
            }
            byte[] packetBytes = SerializeBotMessagePacketForHost(hostSvc, message, botNetId);
            if (packetBytes == null || packetBytes.Length < 9) return false;

            NetTransferMode mode = NetTransferMode.Reliable;
            try { mode = message.Mode; } catch { mode = NetTransferMode.Reliable; }

            bool highPriority = IsHighPriorityBarrierMessage(message, tag);
            bool isPlayerChoice = message is PlayerChoiceMessage;
            string resolvedTag = tag ?? message.GetType().Name;
            QueuedBotPacket packet = new QueuedBotPacket
            {
                HostService = hostSvc,
                BotNetId = botNetId,
                PacketBytes = packetBytes,
                Mode = mode,
                Channel = channel,
                Tag = resolvedTag,
                IsPlayerChoice = isPlayerChoice
            };

            lock (_queueLock)
            {
                if (highPriority)
                {
                    _highPriorityQueue.Enqueue(packet);
                }
                else
                {
                    if (_outboundQueue.Count >= 512)
                    {
                        _outboundQueue.Dequeue();
                    }
                    _outboundQueue.Enqueue(packet);
                }
                _totalEnqueuedCount++;
                AppendBoundedLog(_recentBotToHost, "B->H[" + botNetId + "] " + resolvedTag + (highPriority ? "(HP)" : ""), 20);
            }
            return true;
        }

        public static bool IsRunLocationSettledForRoomAction(bool isChangingRooms, RunLocation bufferLoc, RunLocation stateLoc)
        {
            return !isChangingRooms && bufferLoc.Equals(stateLoc);
        }

        private static double _lastDeferredLocationLogSec = -10.0;

        private static RunLocation GetSafeStateRunLocation()
        {
            try
            {
                IRunState rs = RunManager.Instance != null ? (IRunState)RunManager.Instance.DebugOnlyGetState() : null;
                return rs != null ? rs.RunLocation : default(RunLocation);
            }
            catch
            {
                return default(RunLocation);
            }
        }

        private static double SafeMonotonicSeconds()
        {
            return (double)Stopwatch.GetTimestamp() / (double)Math.Max(1L, Stopwatch.Frequency);
        }

        public static bool EnqueueLocationSettledBotMessage(
            NetHostGameService hostSvc,
            ulong botNetId,
            INetMessage message,
            Func<RunLocation, INetMessage> refreshLocationFn,
            string tag,
            bool? overrideIsChangingRooms = null,
            RunLocation? overrideBufferLoc = null,
            RunLocation? overrideStateLoc = null,
            int? overrideRunGen = null,
            int? overrideFloor = null,
            double? overrideNowSec = null,
            string expectedSemantic = null,
            Action onFlushed = null)
        {
            if (message == null) return false;
            bool isChanging = overrideIsChangingRooms.HasValue
                ? overrideIsChangingRooms.Value
                : (LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null && RunManager.Instance.IsChangingRooms);
            RunLocation bufLoc = overrideBufferLoc.HasValue ? overrideBufferLoc.Value : GetSafeCurrentRunLocation();
            RunLocation stLoc = overrideStateLoc.HasValue ? overrideStateLoc.Value : GetSafeStateRunLocation();

            if (IsRunLocationSettledForRoomAction(isChanging, bufLoc, stLoc))
            {
                INetMessage finalMsg = refreshLocationFn != null ? refreshLocationFn(bufLoc) : message;
                if (finalMsg == null) finalMsg = message;
                finalMsg = RefreshRestSiteOptionIndexIfNeeded(botNetId, finalMsg, expectedSemantic);
                bool sent = EnqueueBotMessageToHost(hostSvc, botNetId, finalMsg, tag);
                if (sent && onFlushed != null)
                {
                    try { onFlushed(); } catch { }
                }
                return sent;
            }

            if (hostSvc == null) hostSvc = HybridRoomRoster.GetActiveHostService();
            int runGen = overrideRunGen.HasValue ? overrideRunGen.Value : ReloadGenerationWatchdog5_262.RunGen;
            int floor = overrideFloor.HasValue ? overrideFloor.Value : 0;
            if (!overrideFloor.HasValue && LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null)
            {
                try
                {
                    RunState rs = RunManager.Instance.DebugOnlyGetState();
                    if (rs != null) floor = rs.TotalFloor;
                }
                catch { }
            }
            double nowSec = overrideNowSec.HasValue ? overrideNowSec.Value : SafeMonotonicSeconds();

            lock (_queueLock)
            {
                if (_locationSettledQueue.Count >= 64) _locationSettledQueue.RemoveAt(0);
                _locationSettledQueue.Add(new PendingLocationSettledMessage
                {
                    HostService = hostSvc,
                    BotNetId = botNetId,
                    Message = message,
                    RefreshLocationFn = refreshLocationFn,
                    Tag = tag ?? message.GetType().Name,
                    RunGen = runGen,
                    TotalFloor = floor,
                    EnqueuedAtSec = nowSec,
                    ExpectedSemantic = expectedSemantic,
                    OnFlushed = onFlushed
                });
            }
            if ((nowSec - _lastDeferredLocationLogSec) >= 1.0)
            {
                _lastDeferredLocationLogSec = nowSec;
                HybridRoomRoster.LogBridgeInfo(string.Format(
                    "[AiTeammate][Hybrid] Deferred location-settled msg={0} bufLoc={1} stateLoc={2} isChanging={3}",
                    message.GetType().Name, bufLoc, stLoc, isChanging));
            }
            return true;
        }

        public static int FlushLocationSettledMessages(
            bool? overrideIsChangingRooms = null,
            RunLocation? overrideBufferLoc = null,
            RunLocation? overrideStateLoc = null,
            int? overrideRunGen = null,
            int? overrideFloor = null,
            double? overrideNowSec = null)
        {
            int curRunGen = overrideRunGen.HasValue ? overrideRunGen.Value : ReloadGenerationWatchdog5_262.RunGen;
            int curFloor = overrideFloor.HasValue ? overrideFloor.Value : 0;
            if (!overrideFloor.HasValue && LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null)
            {
                try
                {
                    RunState rs = RunManager.Instance.DebugOnlyGetState();
                    if (rs != null) curFloor = rs.TotalFloor;
                }
                catch { }
            }
            double nowSec = overrideNowSec.HasValue ? overrideNowSec.Value : SafeMonotonicSeconds();

            bool isChanging = overrideIsChangingRooms.HasValue
                ? overrideIsChangingRooms.Value
                : (LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null && RunManager.Instance.IsChangingRooms);
            RunLocation bufLoc = overrideBufferLoc.HasValue ? overrideBufferLoc.Value : GetSafeCurrentRunLocation();
            RunLocation stLoc = overrideStateLoc.HasValue ? overrideStateLoc.Value : GetSafeStateRunLocation();

            List<PendingLocationSettledMessage> readyToSend = null;
            lock (_queueLock)
            {
                if (_locationSettledQueue.Count == 0) return 0;
                for (int i = _locationSettledQueue.Count - 1; i >= 0; i--)
                {
                    PendingLocationSettledMessage item = _locationSettledQueue[i];
                    if (item == null || ShouldExpireLocationSettledItemPure(item.Tag, item.RunGen, curRunGen, item.TotalFloor, curFloor, nowSec - item.EnqueuedAtSec))
                    {
                        _locationSettledQueue.RemoveAt(i);
                    }
                }
                if (_locationSettledQueue.Count == 0 || !IsRunLocationSettledForRoomAction(isChanging, bufLoc, stLoc))
                {
                    return 0;
                }
                readyToSend = new List<PendingLocationSettledMessage>(_locationSettledQueue);
                _locationSettledQueue.Clear();
            }

            int flushed = 0;
            for (int i = 0; i < readyToSend.Count; i++)
            {
                PendingLocationSettledMessage item = readyToSend[i];
                if (item == null || item.Message == null) continue;
                INetMessage finalMsg = item.RefreshLocationFn != null ? item.RefreshLocationFn(bufLoc) : item.Message;
                if (finalMsg == null) finalMsg = item.Message;
                finalMsg = RefreshRestSiteOptionIndexIfNeeded(item.BotNetId, finalMsg, item.ExpectedSemantic);
                if (EnqueueBotMessageToHost(item.HostService, item.BotNetId, finalMsg, item.Tag))
                {
                    flushed++;
                    if (item.OnFlushed != null)
                    {
                        try { item.OnFlushed(); } catch { }
                    }
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Flushed location-settled msg={0} bot=P{1} loc={2}",
                        finalMsg.GetType().Name, item.BotNetId, bufLoc));
                }
            }
            return flushed;
        }

        public static RunLocation GetSafeCurrentRunLocation()
        {
            try
            {
                if (RunManager.Instance != null && RunManager.Instance.RunLocationTargetedBuffer != null)
                {
                    return RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation;
                }
                IRunState rs = RunManager.Instance != null ? (IRunState)RunManager.Instance.DebugOnlyGetState() : null;
                return rs != null ? rs.RunLocation : default(RunLocation);
            }
            catch
            {
                return default(RunLocation);
            }
        }

        /// <summary>
        /// Converts any GameAction (PlayCardAction, EndPlayerTurnAction, UsePotionAction,
        /// UndoEndPlayerTurnAction, VoteForMapCoordAction, PickRelicAction) into RequestEnqueueActionMessage
        /// and pushes it into the deferred virtual peer queue.
        /// </summary>
        public static bool EnqueueBotActionToHost(ulong botNetId, GameAction action, string tag = null)
        {
            if (action == null) return false;
            if (!HybridRoomRoster.IsHybridRealMultiplayerBot(botNetId)) return false;

            string actionName = action.GetType().Name;
            bool isCombatAction = actionName == "PlayCardAction"
                || actionName == "EndPlayerTurnAction"
                || actionName.IndexOf("UsePotion", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isCombatAction)
            {
                bool hardGatedAction = actionName == "PlayCardAction" || actionName == "EndPlayerTurnAction";
                string gateReason = null;
                bool gateRejects = hardGatedAction
                    ? (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out gateReason))
                    : (TurnCoordinator.IsInCombat() && (TurnCoordinator.IsTerminalCombatFinalized || !TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out gateReason)));
                if (gateRejects)
                {
                    ActionQueueOwnerPatch.TryCancelAction(action);
                    return false;
                }
            }

            NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
            if (hostSvc == null || !hostSvc.IsConnected) return false;

            INetAction netAct;
            try
            {
                netAct = action.ToNetAction();
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] GameAction.ToNetAction failed: " + ex.Message);
                return false;
            }
            if (netAct == null) return false;

            RequestEnqueueActionMessage msg = new RequestEnqueueActionMessage();
            msg.location = GetSafeCurrentRunLocation();
            msg.action = netAct;
            return EnqueueBotMessageToHost(hostSvc, botNetId, msg, tag ?? ("Action:" + actionName));
        }

        /// <summary>
        /// Pure queue partition helper for barriers: extracts up to maxItems queued PlayerChoiceMessage
        /// packets from normalQueue in FIFO order while keeping all remaining packets in FIFO order.
        /// </summary>
        public static List<QueuedBotPacket> PartitionNormalChoicesForBarrier(Queue<QueuedBotPacket> normalQueue, int maxItems)
        {
            List<QueuedBotPacket> extracted = new List<QueuedBotPacket>();
            if (normalQueue == null || normalQueue.Count == 0 || maxItems <= 0)
            {
                return extracted;
            }
            int count = normalQueue.Count;
            for (int i = 0; i < count; i++)
            {
                QueuedBotPacket pkt = normalQueue.Dequeue();
                if (pkt != null && (pkt.IsPlayerChoice || pkt.Tag == "RestSiteOptionChosen") && extracted.Count < maxItems)
                {
                    extracted.Add(pkt);
                }
                else
                {
                    normalQueue.Enqueue(pkt);
                }
            }
            return extracted;
        }

        /// <summary>
        /// Flushes pending normal-priority PlayerChoiceMessage packets before sending a
        /// high-priority room-exit barrier (e.g., ExitingMerchantRoomMessage), preventing the
        /// high-priority barrier from jumping ahead of an in-flight card/reward selection.
        /// </summary>
        public static int FlushPendingNormalChoicesBeforeBarrier(int maxItems = 16, string reason = null)
        {
            if (maxItems <= 0) return 0;
            List<QueuedBotPacket> choicesToFlush;
            lock (_queueLock)
            {
                if (_outboundQueue.Count == 0) return 0;
                choicesToFlush = PartitionNormalChoicesForBarrier(_outboundQueue, maxItems);
                if (choicesToFlush.Count == 0) return 0;
                if (_isFlushing)
                {
                    // Re-entrant fallback: promote into high-priority queue so choices still precede subsequent barriers.
                    for (int i = 0; i < choicesToFlush.Count; i++)
                    {
                        _highPriorityQueue.Enqueue(choicesToFlush[i]);
                    }
                    return choicesToFlush.Count;
                }
                _isFlushing = true;
            }

            int delivered = 0;
            try
            {
                for (int i = 0; i < choicesToFlush.Count; i++)
                {
                    QueuedBotPacket item = choicesToFlush[i];
                    if (item == null || item.HostService == null || item.PacketBytes == null) continue;
                    if (!item.HostService.IsConnected) continue;
                    if (!HybridRoomRoster.IsVirtualBotReservedRange(item.BotNetId) && !HybridRoomRoster.IsRegisteredVirtualBot(item.BotNetId))
                    {
                        continue;
                    }
                    try
                    {
                        item.HostService.OnPacketReceived(item.BotNetId, item.PacketBytes, item.Mode, item.Channel);
                        delivered++;
                        _totalFlushedCount++;
                    }
                    catch (Exception ex)
                    {
                        string errMsg = string.Format(
                            "[AiTeammate][Hybrid] FlushPendingNormalChoicesBeforeBarrier error peer={0} tag={1} reason={2}: {3}",
                            item.BotNetId, item.Tag ?? "unknown", reason ?? "unknown", ex.Message);
                        RecordPumpException(errMsg);
                        BattleTraceRecorder.SafePrintErr(errMsg);
                    }
                }
                if (delivered > 0)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][Hybrid] Flushed {0} pending PlayerChoiceMessage(s) before barrier reason={1}",
                        delivered, reason ?? "unknown"));
                }
            }
            finally
            {
                _isFlushing = false;
            }
            return delivered;
        }

        /// <summary>
        /// Synchronously drains queued high-priority barrier packets (e.g. ExitingMerchantRoomMessage,
        /// RewardSetSkippedMessage) on the current frame before room-exit awaits complete.
        /// Keeps exact FIFO order inside _highPriorityQueue and guards against re-entrancy.
        /// </summary>
        public static int FlushHighPriorityBarrierMessagesNow(int maxItems = 16, string reason = null)
        {
            if (maxItems <= 0) return 0;
            List<QueuedBotPacket> itemsToFlush = new List<QueuedBotPacket>();
            lock (_queueLock)
            {
                if (_isFlushing || _highPriorityQueue.Count == 0) return 0;
                _isFlushing = true;
                while (_highPriorityQueue.Count > 0 && itemsToFlush.Count < maxItems)
                {
                    itemsToFlush.Add(_highPriorityQueue.Dequeue());
                }
            }

            int delivered = 0;
            try
            {
                for (int i = 0; i < itemsToFlush.Count; i++)
                {
                    QueuedBotPacket item = itemsToFlush[i];
                    if (item == null || item.HostService == null || item.PacketBytes == null) continue;
                    if (!item.HostService.IsConnected) continue;
                    if (!HybridRoomRoster.IsVirtualBotReservedRange(item.BotNetId) && !HybridRoomRoster.IsRegisteredVirtualBot(item.BotNetId))
                    {
                        continue;
                    }
                    try
                    {
                        item.HostService.OnPacketReceived(item.BotNetId, item.PacketBytes, item.Mode, item.Channel);
                        delivered++;
                        _totalFlushedCount++;
                    }
                    catch (Exception ex)
                    {
                        string errMsg = string.Format(
                            "[AiTeammate][Hybrid] FlushHighPriorityBarrierMessagesNow error peer={0} tag={1} reason={2}: {3}",
                            item.BotNetId, item.Tag ?? "unknown", reason ?? "unknown", ex.Message);
                        RecordPumpException(errMsg);
                        BattleTraceRecorder.SafePrintErr(errMsg);
                    }
                }
                if (delivered > 0)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][Hybrid] Flushed {0} high-priority barrier message(s) now reason={1}",
                        delivered, reason ?? "unknown"));
                }
            }
            finally
            {
                _isFlushing = false;
            }
            return delivered;
        }

        /// <summary>
        /// Drains up to maxPerFrame packets into NetHostGameService.OnPacketReceived(botNetId, bytes, mode, channel).
        /// Always non-reentrant and main-thread safe.
        /// </summary>
        public static int FlushPendingBotMessages(int maxPerFrame = 16)
        {
            if (_isFlushing) return 0;
            _isFlushing = true;
            int delivered = 0;
            try
            {
                int normalLimit = maxPerFrame > 0 ? maxPerFrame : 16;
                int normalProcessed = 0;
                while (true)
                {
                    QueuedBotPacket item = null;
                    lock (_queueLock)
                    {
                        if (_highPriorityQueue.Count > 0)
                        {
                            item = _highPriorityQueue.Dequeue();
                        }
                        else if (_outboundQueue.Count > 0 && normalProcessed < normalLimit)
                        {
                            item = _outboundQueue.Dequeue();
                            normalProcessed++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (item == null || item.HostService == null || item.PacketBytes == null) continue;
                    if (!item.HostService.IsConnected) continue;
                    if (!HybridRoomRoster.IsVirtualBotReservedRange(item.BotNetId) && !HybridRoomRoster.IsRegisteredVirtualBot(item.BotNetId))
                    {
                        continue;
                    }
                    try
                    {
                        item.HostService.OnPacketReceived(item.BotNetId, item.PacketBytes, item.Mode, item.Channel);
                        delivered++;
                        _totalFlushedCount++;
                    }
                    catch (Exception ex)
                    {
                        string errMsg = string.Format(
                            "[AiTeammate][Hybrid] FlushPendingBotMessages OnPacketReceived error peer={0} tag={1}: {2}",
                            item.BotNetId, item.Tag ?? "unknown", ex.Message);
                        RecordPumpException(errMsg);
                        HybridRoomRoster.LogBridgeInfo(errMsg);
                    }
                }
            }
            finally
            {
                _isFlushing = false;
            }
            return delivered;
        }

        /// <summary>
        /// Inspects raw host-to-bot packet bytes serialized by NetMessageBus.
        /// Automatically answers HeartbeatRequestMessage, SyncPlayerDataMessage (combat/room sync barrier),
        /// and ActionEnqueuedMessage(NetReadyToBeginEnemyTurnAction / NetVoteToMoveToNextActAction).
        /// </summary>
        public static bool TryAutoRespondToInterceptedHostPacket(ulong botNetId, byte[] bytes, int length)
        {
            return TryAutoRespondToInterceptedHostPacketWithContext(botNetId, bytes, length, null, null, 0UL, -1.0);
        }

        public static bool TryAutoRespondToInterceptedHostPacketWithContext(
            ulong botNetId,
            byte[] bytes,
            int length,
            NetHostGameService explicitHostSvc,
            RunState overrideRunState,
            ulong overrideHostNetId,
            double overrideNowSec)
        {
            if (bytes == null || length < 9 || bytes.Length < length) return false;
            if (!HybridRoomRoster.IsVirtualBotReservedRange(botNetId) && !HybridRoomRoster.IsRegisteredVirtualBot(botNetId))
            {
                return false;
            }
            try
            {
                byte[] slice = bytes;
                if (bytes.Length != length)
                {
                    slice = new byte[length];
                    Buffer.BlockCopy(bytes, 0, slice, 0, length);
                }

                ulong senderId = 0UL;
                Type msgType = null;
                INetMessage decodedMsg = null;

                lock (_readerLock)
                {
                    _sharedReader.Reset(slice);
                    int msgId = (int)_sharedReader.ReadByte(8);
                    senderId = _sharedReader.ReadULong(64);
                    if (!MessageTypes.TryGetMessageType(msgId, out msgType) || msgType == null)
                    {
                        return false;
                    }
                    if (msgType == typeof(HeartbeatRequestMessage))
                    {
                        HeartbeatRequestMessage req = new HeartbeatRequestMessage();
                        req.Deserialize(_sharedReader);
                        decodedMsg = req;
                    }
                    else if (msgType == typeof(SyncPlayerDataMessage))
                    {
                        SyncPlayerDataMessage spm = new SyncPlayerDataMessage();
                        spm.Deserialize(_sharedReader);
                        decodedMsg = spm;
                    }
                    else if (msgType == typeof(ActionEnqueuedMessage))
                    {
                        ActionEnqueuedMessage aem = new ActionEnqueuedMessage();
                        aem.Deserialize(_sharedReader);
                        decodedMsg = aem;
                    }
                    else if (msgType == typeof(RestSiteSkippedMessage))
                    {
                        RestSiteSkippedMessage rsm = new RestSiteSkippedMessage();
                        rsm.Deserialize(_sharedReader);
                        decodedMsg = rsm;
                    }
                    else if (msgType == typeof(RewardSetSkippedMessage))
                    {
                        RewardSetSkippedMessage rwm = new RewardSetSkippedMessage();
                        rwm.Deserialize(_sharedReader);
                        decodedMsg = rwm;
                    }
                    else
                    {
                        RecordHostToBotIntercept(botNetId, msgType.Name + "(ignored)");
                        return false;
                    }
                }

                if (decodedMsg != null)
                {
                    string h2bTag = decodedMsg.GetType().Name;
                    if (decodedMsg is ActionEnqueuedMessage)
                    {
                        ActionEnqueuedMessage aemDiag = (ActionEnqueuedMessage)decodedMsg;
                        h2bTag = "ActionEnqueued(" + (aemDiag.action != null ? aemDiag.action.GetType().Name : "null") + ",p=" + aemDiag.playerId + ")";
                    }
                    RecordHostToBotIntercept(botNetId, h2bTag);
                }

                NetHostGameService hostSvc = explicitHostSvc ?? HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;
                ulong hostId = overrideHostNetId != 0UL ? overrideHostNetId : hostSvc.NetId;

                if (decodedMsg is HeartbeatRequestMessage)
                {
                    HeartbeatRequestMessage req = (HeartbeatRequestMessage)decodedMsg;
                    HeartbeatResponseMessage resp = new HeartbeatResponseMessage();
                    resp.counter = req.counter;
                    resp.isLoading = false;
                    return EnqueueBotMessageToHost(hostSvc, botNetId, resp, "HeartbeatResponse", 0);
                }

                if (decodedMsg is SyncPlayerDataMessage)
                {
                    if (senderId != hostId) return false;
                    SyncPlayerDataMessage spm = (SyncPlayerDataMessage)decodedMsg;
                    if (spm.player != null && spm.player.NetId != hostId) return false;
                    if (senderId == botNetId
                        || HybridRoomRoster.IsVirtualBotReservedRange(senderId)
                        || HybridRoomRoster.IsRegisteredVirtualBot(senderId)
                        || HybridMultiplayerHostBridge.IsVirtualBotSyncedInCombatState(botNetId)
                        || HasQueuedPacketWithTag(botNetId, "combat-sync")
                        || HasQueuedPacketWithTag(botNetId, "combat-sync-retry"))
                    {
                        return false;
                    }
                    double nowSec = overrideNowSec >= 0.0
                        ? overrideNowSec
                        : ((double)System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
                    return HybridMultiplayerHostBridge.TryReplyCombatSyncForVirtualBot(hostSvc, botNetId, nowSec, overrideRunState);
                }

                if (decodedMsg is RestSiteSkippedMessage)
                {
                    if (senderId == botNetId) return false;
                    RestSiteSkippedMessage rsm = (RestSiteSkippedMessage)decodedMsg;
                    return HybridMultiplayerHostBridge.TryReplyRestSiteSkippedForVirtualBot(hostSvc, botNetId, rsm.Location);
                }

                if (decodedMsg is RewardSetSkippedMessage)
                {
                    if (senderId == botNetId) return false;
                    RewardSetSkippedMessage rwm = (RewardSetSkippedMessage)decodedMsg;
                    return HybridMultiplayerHostBridge.TryReplyRewardSetSkippedForVirtualBot(hostSvc, botNetId, rwm.location, rwm.setId);
                }

                if (decodedMsg is ActionEnqueuedMessage)
                {
                    ActionEnqueuedMessage aem = (ActionEnqueuedMessage)decodedMsg;
                    bool isHostSender = (aem.playerId == hostId);
                    bool isHumanNonBotSender = aem.playerId != 0UL
                        && !HybridRoomRoster.IsVirtualBotReservedRange(aem.playerId)
                        && !HybridRoomRoster.IsRegisteredVirtualBot(aem.playerId);
                    if (isHostSender || (isHumanNonBotSender && (aem.action is NetVoteToMoveToNextActAction)))
                    {
                        return HybridMultiplayerHostBridge.TryReplyHostActionBarrierForVirtualBot(hostSvc, botNetId, aem, isHostSender);
                    }
                    return false;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Pure helper for Host->Bot isolation decisions, unit-testable without Godot runtime.
    /// </summary>
    public static class HybridHostIsolationPolicy
    {
        public static bool ShouldInterceptHostPacketToPeer(ulong peerId)
        {
            return HybridRoomRoster.IsVirtualBotReservedRange(peerId) || HybridRoomRoster.IsRegisteredVirtualBot(peerId);
        }

        public static bool ShouldBypassTransportDisconnect(ulong peerId)
        {
            return HybridRoomRoster.IsVirtualBotReservedRange(peerId) || HybridRoomRoster.IsRegisteredVirtualBot(peerId);
        }

        private static readonly ConcurrentDictionary<ulong, ConnectionStats> _cachedStatsByPeer =
            new ConcurrentDictionary<ulong, ConnectionStats>();
        private static readonly FieldInfo _fStatsPeerId = AccessTools.Field(typeof(ConnectionStats), "<PeerId>k__BackingField");
        private static readonly FieldInfo _fStatsPing = AccessTools.Field(typeof(ConnectionStats), "<PingMsec>k__BackingField");
        private static readonly FieldInfo _fStatsLoss = AccessTools.Field(typeof(ConnectionStats), "<PacketLoss>k__BackingField");
        private static readonly FieldInfo _fStatsRemoteLoading = AccessTools.Field(typeof(ConnectionStats), "<RemoteIsLoading>k__BackingField");
        private static readonly FieldInfo _fStatsLastReceivedTime = AccessTools.Field(typeof(ConnectionStats), "<LastReceivedTime>k__BackingField");
        private static MethodInfo _mGetUninitObj;
        private static bool _mGetUninitObjInit = false;

        public static void ClearCachedPeerStats()
        {
            _cachedStatsByPeer.Clear();
        }

        public static ConnectionStats BuildHealthyVirtualPeerStats(ulong peerId)
        {
            ConnectionStats stats;
            ulong nowMs = (ulong)Math.Max(1L, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
            if (_cachedStatsByPeer.TryGetValue(peerId, out stats) && stats != null)
            {
                try
                {
                    if (_fStatsLastReceivedTime != null) _fStatsLastReceivedTime.SetValue(stats, (ulong?)nowMs);
                }
                catch { }
                return stats;
            }

            if (LocalDuoHost.IsGodotNativeLoaded())
            {
                stats = new ConnectionStats(peerId);
            }
            else
            {
                try
                {
                    if (!_mGetUninitObjInit)
                    {
                        Type fs = Type.GetType("System.Runtime.Serialization.FormatterServices, System.Runtime.Serialization.Formatters", false);
                        _mGetUninitObj = fs != null ? fs.GetMethod("GetUninitializedObject", new Type[] { typeof(Type) }) : null;
                        _mGetUninitObjInit = true;
                    }
                    if (_mGetUninitObj != null) stats = _mGetUninitObj.Invoke(null, new object[] { typeof(ConnectionStats) }) as ConnectionStats;
                }
                catch { }
                if (stats == null) return null;
            }
            try
            {
                if (_fStatsPeerId != null) _fStatsPeerId.SetValue(stats, peerId);
                if (_fStatsPing != null) _fStatsPing.SetValue(stats, 1.0f);
                if (_fStatsLoss != null) _fStatsLoss.SetValue(stats, 0.0f);
                if (_fStatsRemoteLoading != null) _fStatsRemoteLoading.SetValue(stats, false);
                if (_fStatsLastReceivedTime != null) _fStatsLastReceivedTime.SetValue(stats, (ulong?)nowMs);
            }
            catch { }
            _cachedStatsByPeer[peerId] = stats;
            return stats;
        }
    }

    /// <summary>
    /// Host coordinator for M2: transport isolation patches, live lobby virtual bot join/remove/cycle,
    /// room-restart UI lockout, and LoadRunLobby incompatible save banner.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class HybridMultiplayerHostBridge
    {
        private static bool _hooksInstalled = false;
        private static double _lastHybridCombatTickAt = 0.0;
        private static double _lastLobbySyncCheckAt = 0.0;

        // Directive #5.282 & v1.6.1-PR1: CombatSync & EnemyTurnReady barrier reply state for virtual bots
        private static readonly PendingCombatSyncRetryQueue _pendingCombatSyncRetries = new PendingCombatSyncRetryQueue();
        private static readonly object _barrierReplyLock = new object();
        private static long _combatSyncRoundId = 0L;
        private static readonly Dictionary<ulong, long> _lastRepliedCombatSyncRound = new Dictionary<ulong, long>();
        private static readonly HashSet<string> _repliedReadyEnemyTurnKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> _repliedActVoteKeys = new HashSet<string>(StringComparer.Ordinal);
        private static RunLocation _lastEnemyTurnReadyLoc;
        private static bool _hasLastEnemyTurnReadyLoc = false;
        private static int _turnSeq = 0;

        public static long CurrentCombatSyncRoundId
        {
            get { return Interlocked.Read(ref _combatSyncRoundId); }
        }

        public static int PendingCombatSyncRetryCount
        {
            get { return _pendingCombatSyncRetries.Count; }
        }

        // UI Node names injected on NCharacterSelectScreen / NMultiplayerLoadGameScreen
        private const string HybridLobbyPanelName = "AiTeammateHybridLobbyPanel";
        private const string HybridLoadWarningName = "AiTeammateHybridLoadWarningBanner";
        private static readonly List<HBoxContainer> _botSlotRows = new List<HBoxContainer>();
        private static readonly List<Button> _botCharButtons = new List<Button>();
        private static readonly List<LineEdit> _botNameEdits = new List<LineEdit>();
        private static readonly List<ulong> _botCharButtonIds = new List<ulong>();
        private static Button _addBotBtn = null;
        private static Button _removeBotBtn = null;
        private static Label _statusLabel = null;

        public static void InstallPatches(Harmony harmony)
        {
            if (_hooksInstalled || harmony == null) return;
            _hooksInstalled = true;
            try
            {
                // 1. Transport send isolation: NEVER send to SteamNetworkingSockets / ENetPeer for virtual bots.
                MethodInfo mSteamSend = AccessTools.Method(typeof(SteamHost), "SendMessageToClient",
                    new Type[] { typeof(ulong), typeof(byte[]), typeof(int), typeof(NetTransferMode), typeof(int) });
                if (mSteamSend != null)
                {
                    harmony.Patch(mSteamSend, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "TransportSendToClientPrefix"), null);
                }
                MethodInfo mENetSend = AccessTools.Method(typeof(ENetHost), "SendMessageToClient",
                    new Type[] { typeof(ulong), typeof(byte[]), typeof(int), typeof(NetTransferMode), typeof(int) });
                if (mENetSend != null)
                {
                    harmony.Patch(mENetSend, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "TransportSendToClientPrefix"), null);
                }

                // 2. Disconnect isolation: SteamHost / ENetHost + NetHostGameService.DisconnectClient.
                MethodInfo mSteamDisc = AccessTools.Method(typeof(SteamHost), "DisconnectClient",
                    new Type[] { typeof(ulong), typeof(NetError), typeof(bool), typeof(string) });
                if (mSteamDisc != null)
                {
                    harmony.Patch(mSteamDisc, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "TransportDisconnectPrefix"), null);
                }
                MethodInfo mENetDisc = AccessTools.Method(typeof(ENetHost), "DisconnectClient",
                    new Type[] { typeof(ulong), typeof(NetError), typeof(bool), typeof(string) });
                if (mENetDisc != null)
                {
                    harmony.Patch(mENetDisc, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "TransportDisconnectPrefix"), null);
                }
                MethodInfo mHostDisc = AccessTools.Method(typeof(NetHostGameService), "DisconnectClient",
                    new Type[] { typeof(ulong), typeof(NetError), typeof(bool), typeof(string) });
                if (mHostDisc != null)
                {
                    harmony.Patch(mHostDisc, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "NetHostDisconnectClientPrefix"), null);
                }

                // 3. Stats safety fallback for virtual bots so timeout overlay never triggers false disconnect warning.
                MethodInfo mStats = AccessTools.Method(typeof(NetHostGameService), "GetStatsForPeer", new Type[] { typeof(ulong) });
                if (mStats != null)
                {
                    harmony.Patch(mStats, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "NetHostGetStatsForPeerPostfix"));
                }

                // 4. CleanUp & Pre-Embark hooks on StartRunLobby.
                MethodInfo mLobbyClean = AccessTools.Method(typeof(StartRunLobby), "CleanUp", new Type[] { typeof(bool), typeof(NetError) });
                if (mLobbyClean != null)
                {
                    harmony.Patch(mLobbyClean, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "StartRunLobbyCleanUpPostfix"));
                }
                MethodInfo mLobbyBeginRun = AccessTools.Method(typeof(StartRunLobby), "BeginRunForAllPlayers",
                    new Type[] { typeof(string), typeof(List<ModifierModel>) });
                if (mLobbyBeginRun != null)
                {
                    harmony.Patch(mLobbyBeginRun, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "StartRunLobbyBeginRunForAllPlayersPrefix"), null);
                }

                // 5. LoadRunLobby auto-reconnect & CleanUp hooks (Directive v1.2.0-M2.5)
                MethodInfo mLoadHost = AccessTools.Method(typeof(NMultiplayerLoadGameScreen), "InitializeAsHost",
                    new Type[] { typeof(INetGameService), typeof(SerializableRun) });
                if (mLoadHost != null)
                {
                    harmony.Patch(mLoadHost, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "LoadGameInitHostPostfix"));
                }
                Type tCustomLoad = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.CustomRun.NCustomRunLoadScreen");
                MethodInfo mCustomLoadHost = tCustomLoad != null
                    ? AccessTools.Method(tCustomLoad, "InitializeAsHost", new Type[] { typeof(INetGameService), typeof(SerializableRun) })
                    : null;
                if (mCustomLoadHost != null)
                {
                    harmony.Patch(mCustomLoadHost, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "CustomRunLoadInitHostPostfix"));
                }
                MethodInfo mLoadLobbyClean = AccessTools.Method(typeof(LoadRunLobby), "CleanUp",
                    new Type[] { typeof(bool), typeof(NetError) });
                if (mLoadLobbyClean != null)
                {
                    harmony.Patch(mLoadLobbyClean, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "LoadRunLobbyCleanUpPostfix"));
                }

                // 6. Directive #5.283: Drain NAssetLoader background preload sessions when exiting a run back to MainMenu.
                MethodInfo mLoadMainMenuAssets = AccessTools.Method(typeof(PreloadManager), "LoadCommonAndMainMenuAssets", Type.EmptyTypes);
                if (mLoadMainMenuAssets != null)
                {
                    harmony.Patch(mLoadMainMenuAssets, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "LoadCommonAndMainMenuAssetsPostfix"));
                }

                // 7. Directive v1.2.0-M2.1 (B1): Guard MapSelectionSynchronizer.MoveToMapCoord & CombatStateSynchronizer.StartSync
                MethodInfo mMoveToMapCoord = AccessTools.Method(typeof(MapSelectionSynchronizer), "MoveToMapCoord", Type.EmptyTypes);
                if (mMoveToMapCoord != null)
                {
                    harmony.Patch(mMoveToMapCoord, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "MapSelectionMoveToMapCoordPrefix"), null);
                }
                MethodInfo mStartSync = AccessTools.Method(typeof(CombatStateSynchronizer), "StartSync", Type.EmptyTypes);
                if (mStartSync != null)
                {
                    harmony.Patch(mStartSync,
                        new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "CombatStateStartSyncPrefix"),
                        new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "CombatStateStartSyncPostfix"));
                }

                // 8. Directive v1.2.0-M2.1 (B2/B3/B6): RestSite exit, RewardSet exit, ActChange barriers
                MethodInfo mRestBeforeExit = AccessTools.Method(typeof(RestSiteSynchronizer), "BeforeLocalRestSiteExited", Type.EmptyTypes);
                if (mRestBeforeExit != null)
                {
                    harmony.Patch(mRestBeforeExit, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "RestSiteBeforeLocalExitedPostfix"));
                }
                MethodInfo mRewardBeforeLeave = AccessTools.Method(typeof(RewardsSetSynchronizer), "BeforeLeavingRoom", Type.EmptyTypes);
                if (mRewardBeforeLeave != null)
                {
                    harmony.Patch(mRewardBeforeLeave, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "RewardsSetBeforeLeavingRoomPostfix"));
                }
                MethodInfo mMoveToNextAct = AccessTools.Method(typeof(ActChangeSynchronizer), "MoveToNextAct", Type.EmptyTypes);
                if (mMoveToNextAct != null)
                {
                    harmony.Patch(mMoveToNextAct, null, new HarmonyMethod(typeof(HybridMultiplayerHostBridge), "ActChangeMoveToNextActPostfix"));
                }

                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] HybridMultiplayerHostBridge patches installed.");
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] InstallPatches error: " + ex);
            }
        }

        public static bool TransportSendToClientPrefix(ulong peerId, byte[] bytes, int length)
        {
            if (!HybridHostIsolationPolicy.ShouldInterceptHostPacketToPeer(peerId))
            {
                // Directive v1.2.0-M2.2 (Task 2): Purely passive wire-level diagnostic for remote humans in hybrid rooms.
                try
                {
                    if (bytes != null && length >= 9 && HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                        ulong hostId = hostSvc != null ? hostSvc.NetId : 0UL;
                        if (peerId != hostId && !HybridRoomRoster.IsRegisteredVirtualBot(peerId))
                        {
                            Type msgType;
                            if (MessageTypes.TryGetMessageType((int)bytes[0], out msgType) && msgType != null)
                            {
                                if (msgType == typeof(PlayerJoinedMessage)
                                    || msgType == typeof(PlayerLeftMessage)
                                    || msgType == typeof(LobbyPlayerChangedCharacterMessage)
                                    || msgType == typeof(LobbyPlayerSetReadyMessage))
                                {
                                    HybridRoomRoster.LogBridgeInfo(string.Format(
                                        "[AiTeammate][HybridLobbyWire] SendToRemoteHuman type={0} target={1} bytes={2}",
                                        msgType.Name, peerId, length));
                                }
                            }
                        }
                    }
                }
                catch { }
                return true;
            }
            if (bytes != null && length > 0 && bytes.Length >= length)
            {
                byte[] packetCopy = new byte[length];
                Buffer.BlockCopy(bytes, 0, packetCopy, 0, length);
                HybridVirtualPeerPump.TryAutoRespondToInterceptedHostPacket(peerId, packetCopy, length);
            }
            return false;
        }

        public static bool TransportDisconnectPrefix(ulong peerId)
        {
            if (HybridHostIsolationPolicy.ShouldBypassTransportDisconnect(peerId))
            {
                return false;
            }
            return true;
        }

        public static bool NetHostDisconnectClientPrefix(NetHostGameService __instance, ulong peerId, NetError reason)
        {
            if (!HybridHostIsolationPolicy.ShouldBypassTransportDisconnect(peerId))
            {
                return true;
            }
            try
            {
                HybridRoomRoster.UnregisterVirtualBot(peerId);
                if (__instance != null)
                {
                    MethodInfo mOnDisc = AccessTools.Method(typeof(NetHostGameService), "OnPeerDisconnected",
                        new Type[] { typeof(ulong), typeof(NetErrorInfo) });
                    if (mOnDisc != null)
                    {
                        mOnDisc.Invoke(__instance, new object[] { peerId, new NetErrorInfo(reason, true) });
                    }
                }
                HybridRoomRoster.LogBridgeInfo(string.Format(
                    "[AiTeammate][Hybrid] Virtual bot P{0} gracefully disconnected (reason={1}, zero transport call).",
                    peerId, reason));
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] NetHostDisconnectClientPrefix error: " + ex.Message);
            }
            return false;
        }

        public static void NetHostGetStatsForPeerPostfix(ulong peerId, ref ConnectionStats __result)
        {
            if (__result == null && HybridHostIsolationPolicy.ShouldInterceptHostPacketToPeer(peerId))
            {
                __result = HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats(peerId);
            }
        }

        public static void StartRunLobbyCleanUpPostfix(StartRunLobby __instance, bool disconnectSession)
        {
            if (disconnectSession)
            {
                if (LocalDuoHost.IsActiveLocalDuoLobby(__instance))
                {
                    LocalDuoHost.DeactivateForRealMultiplayerOrMenu("StartRunLobby.CleanUp(disconnectSession=true)");
                }
                if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                {
                    ResetBarrierState();
                    HybridVirtualPeerPump.Clear();
                    HybridRoomRoster.Clear("StartRunLobby.CleanUp(disconnectSession=true)");
                }
            }
        }

        private static FieldInfo _fAssetLoaderCurrentSession;
        private static FieldInfo _fAssetLoaderSessions;

        public static void LoadCommonAndMainMenuAssetsPostfix(ref Task __result)
        {
            try
            {
                // Zero startup intrusion: only wrap when leaving an active run back to main menu.
                if (RunManager.Instance == null || !RunManager.Instance.IsInProgress)
                {
                    return;
                }
                __result = AwaitMainMenuAssetLoaderDrainAsync(__result, 5000);
            }
            catch { }
        }

        private static bool HasPendingAssetLoaderSessions()
        {
            NAssetLoader loader = NAssetLoader.Instance;
            if (loader == null) return false;

            if (_fAssetLoaderCurrentSession == null)
            {
                _fAssetLoaderCurrentSession = typeof(NAssetLoader).GetField("_currentSession", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }
            if (_fAssetLoaderSessions == null)
            {
                _fAssetLoaderSessions = typeof(NAssetLoader).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }

            if (_fAssetLoaderCurrentSession != null)
            {
                AssetLoadingSession cur = _fAssetLoaderCurrentSession.GetValue(loader) as AssetLoadingSession;
                if (cur != null && !cur.IsCompleted) return true;
            }

            if (_fAssetLoaderSessions != null)
            {
                IEnumerable sessions = _fAssetLoaderSessions.GetValue(loader) as IEnumerable;
                if (sessions != null)
                {
                    foreach (object item in sessions)
                    {
                        AssetLoadingSession s = item as AssetLoadingSession;
                        if (s != null && !s.IsCompleted) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Directive #5.283: Pure async poll/drain helper for NAssetLoader sessions.
        /// Returns true when drained cleanly (or on probe exception fail-open), false on timeout.
        /// </summary>
        public static async Task<bool> AwaitPreloadSessionsDrainAsync(Func<bool> hasPendingSessions, int timeoutMs, int pollMs)
        {
            if (hasPendingSessions == null) return true;
            Stopwatch sw = Stopwatch.StartNew();
            int safeTimeout = Math.Max(0, timeoutMs);
            int safePoll = Math.Max(1, pollMs);

            while (true)
            {
                bool pending;
                try
                {
                    pending = hasPendingSessions();
                }
                catch
                {
                    return true;
                }
                if (!pending) return true;
                if (sw.ElapsedMilliseconds >= safeTimeout) return false;

                int remaining = safeTimeout - (int)sw.ElapsedMilliseconds;
                int step = Math.Max(1, Math.Min(safePoll, remaining));
                await Task.Delay(step);
            }
        }

        public static async Task AwaitMainMenuAssetLoaderDrainAsync(Task origTask, int maxWaitMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            if (origTask != null)
            {
                await origTask;
            }
            bool drained = await AwaitPreloadSessionsDrainAsync(HasPendingAssetLoaderSessions, maxWaitMs, 16);
            if (drained)
            {
                HybridRoomRoster.LogBridgeInfo(string.Format(
                    "[AiTeammate][Hybrid] MainMenu preload drained cleanly in {0}ms",
                    sw.ElapsedMilliseconds));
            }
            else
            {
                HybridRoomRoster.LogBridgeInfo(string.Format(
                    "[AiTeammate][Hybrid] MainMenu preload drain timed out after {0}ms (fail-open)",
                    maxWaitMs));
            }
        }

        public static void ResetForCleanRunOrMenu(string reason)
        {
            ResetBarrierState();
            HybridVirtualPeerPump.Clear();
            HybridRoomRoster.Clear(reason);
        }

        private static void ResetBarrierState()
        {
            _pendingCombatSyncRetries.Clear();
            Interlocked.Exchange(ref _combatSyncRoundId, 0L);
            lock (_barrierReplyLock)
            {
                _lastRepliedCombatSyncRound.Clear();
                _repliedReadyEnemyTurnKeys.Clear();
                _repliedActVoteKeys.Clear();
                _hasLastEnemyTurnReadyLoc = false;
                _lastEnemyTurnReadyLoc = default(RunLocation);
                _turnSeq = 0;
            }
            HybridBlackScreenDiagWatchdog.Reset();
            HybridActionResumeAfterChoicePatch.Clear();
        }

        public static void NotifyPlayerTurnStarted()
        {
            lock (_barrierReplyLock)
            {
                _turnSeq++;
                _repliedReadyEnemyTurnKeys.Clear();
                _repliedActVoteKeys.Clear();
                _hasLastEnemyTurnReadyLoc = false;
            }
        }

        private static string BuildEnemyTurnReadyDedupKey(ulong botNetId, RunLocation loc)
        {
            string coordStr = loc.mapLocation.coord.HasValue ? loc.mapLocation.coord.Value.ToString() : "null";
            string baseLoc = botNetId + ":" + loc.mapLocation.actIndex + ":" + coordStr;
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
                        return baseLoc + ":" + cid + ":r" + cs.RoundNumber + ":t" + _turnSeq;
                    }
                }
            }
            catch { }
            return baseLoc;
        }

        private static readonly FieldInfo _combatSyncDataField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncData");
        private static readonly FieldInfo _combatSyncCompletionSourceField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncCompletionSource");

        public static bool RestorePollutedLocalContextBeforeBarrier(
            ulong currentLocalNetId,
            ulong hostNetId,
            Func<ulong, bool> isBot,
            Action<ulong> setLocalNetId)
        {
            if (hostNetId == 0UL || isBot == null || setLocalNetId == null) return false;
            if (currentLocalNetId != 0UL && isBot(currentLocalNetId) && currentLocalNetId != hostNetId)
            {
                setLocalNetId(hostNetId);
                return true;
            }
            return false;
        }

        internal static bool IsVirtualBotSyncedInCombatState(ulong botNetId, CombatStateSynchronizer overrideSynchronizer = null)
        {
            try
            {
                CombatStateSynchronizer css = overrideSynchronizer;
                if (css == null && LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null)
                {
                    css = RunManager.Instance.CombatStateSynchronizer;
                }
                if (css == null || _combatSyncDataField == null) return false;
                IDictionary syncData = _combatSyncDataField.GetValue(css) as IDictionary;
                return syncData != null && syncData.Contains(botNetId);
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] IsVirtualBotSyncedInCombatState error: " + ex.Message);
                return false;
            }
        }

        internal static bool IsCombatSyncCurrentlyCompletedOrInactive(CombatStateSynchronizer overrideSynchronizer = null)
        {
            try
            {
                CombatStateSynchronizer css = overrideSynchronizer;
                if (css == null && LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null)
                {
                    css = RunManager.Instance.CombatStateSynchronizer;
                }
                if (css == null || _combatSyncCompletionSourceField == null) return false;
                TaskCompletionSource tcs = _combatSyncCompletionSourceField.GetValue(css) as TaskCompletionSource;
                return tcs == null || tcs.Task.IsCompleted;
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] IsCombatSyncCurrentlyCompletedOrInactive error: " + ex.Message);
                return false;
            }
        }

        public static void MapSelectionMoveToMapCoordPrefix()
        {
            try
            {
                if (!HybridRoomRoster.HasHybridRealMultiplayerBots() || ObserverMode.IsObserverOnlyActive()) return;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                ulong hostId = (hostSvc != null && hostSvc.IsConnected) ? hostSvc.NetId : 0UL;
                ulong local = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0UL;
                if (RestorePollutedLocalContextBeforeBarrier(local, hostId, HybridRoomRoster.IsHybridRealMultiplayerBot,
                    delegate(ulong id) { LocalContext.NetId = id; }))
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Restored polluted LocalContext before MoveToMapCoord ({0} -> {1})",
                        local, hostId));
                }
            }
            catch { }
        }

        public static void CombatStateStartSyncPrefix(CombatStateSynchronizer __instance)
        {
            try
            {
                if (!HybridRoomRoster.HasHybridRealMultiplayerBots() || ObserverMode.IsObserverOnlyActive()) return;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                ulong hostId = (hostSvc != null && hostSvc.IsConnected) ? hostSvc.NetId : 0UL;
                ulong local = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0UL;
                if (RestorePollutedLocalContextBeforeBarrier(local, hostId, HybridRoomRoster.IsHybridRealMultiplayerBot,
                    delegate(ulong id) { LocalContext.NetId = id; }))
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Restored polluted LocalContext before StartSync ({0} -> {1})",
                        local, hostId));
                }
                if (hostId != 0UL)
                {
                    long newRoundId = Interlocked.Increment(ref _combatSyncRoundId);
                    _pendingCombatSyncRetries.Clear();
                    if (__instance != null && _combatSyncCompletionSourceField != null && _combatSyncDataField != null)
                    {
                        object tcsObj = _combatSyncCompletionSourceField.GetValue(__instance);
                        if (tcsObj == null)
                        {
                            IDictionary syncData = _combatSyncDataField.GetValue(__instance) as IDictionary;
                            if (syncData != null && syncData.Count > 0)
                            {
                                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                                for (int i = 0; i < bots.Count; i++)
                                {
                                    ulong botId = bots[i];
                                    if (syncData.Contains(botId))
                                    {
                                        syncData.Remove(botId);
                                        HybridRoomRoster.LogBridgeInfo(string.Format(
                                            "[AiTeammate][Hybrid] Warning: Removed stale _syncData entry for virtual Bot {0} before StartSync (round={1})",
                                            botId, newRoundId));
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] CombatStateStartSyncPrefix error: " + ex.Message);
            }
        }

        public static void CombatStateStartSyncPostfix(CombatStateSynchronizer __instance)
        {
            try
            {
                if (__instance == null || !HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return;

                IDictionary syncData = _combatSyncDataField != null ? (_combatSyncDataField.GetValue(__instance) as IDictionary) : null;
                double nowSec = (double)Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                for (int i = 0; i < bots.Count; i++)
                {
                    ulong botId = bots[i];
                    if (syncData != null && syncData.Contains(botId)) continue;
                    if (HybridVirtualPeerPump.HasQueuedPacketWithTag(botId, "combat-sync")
                        || HybridVirtualPeerPump.HasQueuedPacketWithTag(botId, "combat-sync-retry")) continue;
                    TryReplyCombatSyncForVirtualBot(hostSvc, botId, nowSec);
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] CombatStateStartSyncPostfix error: " + ex.Message);
            }
        }

        private static Player ResolveVirtualBotPlayer(RunState runState, ulong botNetId)
        {
            if (runState == null || runState.Players == null) return null;
            for (int i = 0; i < runState.Players.Count; i++)
            {
                Player p = runState.Players[i];
                if (p != null && p.NetId == botNetId) return p;
            }
            return null;
        }

        /// <summary>
        /// Directive #5.282 (A) & v1.6.1-PR1: Immediately replies to Host's SyncPlayerDataMessage barrier
        /// strictly once per _combatSyncRoundId if botPlayer is hydrated in RunState, otherwise schedules
        /// a 150ms retry in PendingCombatSyncRetryQueue with CapturedSyncRoundId.
        /// </summary>
        public static bool TryReplyCombatSyncForVirtualBot(
            NetHostGameService hostSvc,
            ulong botNetId,
            double nowSec,
            RunState overrideRunState = null)
        {
            try
            {
                if (hostSvc == null) hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;

                long roundId = Interlocked.Read(ref _combatSyncRoundId);
                if (roundId > 0L)
                {
                    lock (_barrierReplyLock)
                    {
                        long lastRound;
                        if (_lastRepliedCombatSyncRound.TryGetValue(botNetId, out lastRound) && lastRound == roundId)
                        {
                            return false;
                        }
                    }
                }

                RunState runState = overrideRunState;
                if (runState == null && RunManager.Instance != null)
                {
                    runState = RunManager.Instance.DebugOnlyGetState();
                }
                Player botPlayer = ResolveVirtualBotPlayer(runState, botNetId);
                if (runState == null || botPlayer == null)
                {
                    int runGen = ReloadGenerationWatchdog5_262.RunGen;
                    int roomGen = ReloadGenerationWatchdog5_262.RoomGen;
                    bool alreadyPending = _pendingCombatSyncRetries.HasPending(botNetId);
                    _pendingCombatSyncRetries.EnqueueOrKeep(botNetId, runGen, roomGen, nowSec, roundId);
                    if (!alreadyPending)
                    {
                        HybridRoomRoster.LogBridgeInfo(string.Format(
                            "[AiTeammate][Hybrid] Queued delayed SyncPlayerDataMessage retry for Bot {0} (runStateNull={1}, runGen={2}, roomGen={3}, round={4})",
                            botNetId, runState == null ? 1 : 0, runGen, roomGen, roundId));
                    }
                    return false;
                }

                _pendingCombatSyncRetries.Remove(botNetId);
                SyncPlayerDataMessage reply = new SyncPlayerDataMessage();
                reply.player = botPlayer.ToSerializable();
                bool queued = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, reply, "combat-sync");
                if (queued)
                {
                    if (roundId > 0L)
                    {
                        lock (_barrierReplyLock)
                        {
                            _lastRepliedCombatSyncRound[botNetId] = roundId;
                        }
                    }
                    int safeFloor = 0;
                    try { safeFloor = runState.TotalFloor; }
                    catch (Exception floorEx)
                    {
                        HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TotalFloor read error: " + floorEx.Message);
                    }
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Bot {0} replied SyncPlayerDataMessage for floor={1} (round={2})",
                        botNetId, safeFloor, roundId));
                }
                return queued;
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReplyCombatSyncForVirtualBot error: " + ex.Message);
                return false;
            }
        }

        public static void TryDrainPendingCombatSyncRetries(
            double nowSec,
            RunState overrideRunState = null,
            NetHostGameService overrideHostSvc = null,
            CombatStateSynchronizer overrideSynchronizer = null)
        {
            if (_pendingCombatSyncRetries.Count == 0) return;
            try
            {
                NetHostGameService hostSvc = overrideHostSvc ?? HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected)
                {
                    _pendingCombatSyncRetries.Clear();
                    return;
                }

                List<ulong> expiredBotIds;
                List<ulong> staleRunGenBotIds;
                int currentRunGen = ReloadGenerationWatchdog5_262.RunGen;
                int currentRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
                long currentRoundId = Interlocked.Read(ref _combatSyncRoundId);
                List<PendingCombatSyncRetryItem> due = _pendingCombatSyncRetries.CollectDueAndPrune(
                    nowSec, currentRunGen, out expiredBotIds, out staleRunGenBotIds);
                for (int i = 0; i < expiredBotIds.Count; i++)
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Warning: SyncPlayerDataMessage retry timed out after 15.0s for Bot {0}",
                        expiredBotIds[i]));
                }
                if (due.Count == 0) return;

                RunState runState = overrideRunState ?? (RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null);
                bool syncInactive = IsCombatSyncCurrentlyCompletedOrInactive(overrideSynchronizer);

                for (int i = 0; i < due.Count; i++)
                {
                    PendingCombatSyncRetryItem item = due[i];
                    if (item.CapturedRoomGen != currentRoomGen)
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    if (item.CapturedSyncRoundId > 0L && item.CapturedSyncRoundId != currentRoundId)
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    if (syncInactive)
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    bool alreadyRepliedThisRound = false;
                    if (currentRoundId > 0L)
                    {
                        lock (_barrierReplyLock)
                        {
                            long lastRound;
                            if (_lastRepliedCombatSyncRound.TryGetValue(item.BotNetId, out lastRound) && lastRound == currentRoundId)
                            {
                                alreadyRepliedThisRound = true;
                            }
                        }
                    }
                    if (alreadyRepliedThisRound
                        || IsVirtualBotSyncedInCombatState(item.BotNetId, overrideSynchronizer)
                        || HybridVirtualPeerPump.HasQueuedPacketWithTag(item.BotNetId, "combat-sync")
                        || HybridVirtualPeerPump.HasQueuedPacketWithTag(item.BotNetId, "combat-sync-retry"))
                    {
                        _pendingCombatSyncRetries.Remove(item.BotNetId);
                        continue;
                    }
                    if (runState == null) continue;
                    Player botPlayer = ResolveVirtualBotPlayer(runState, item.BotNetId);
                    if (botPlayer == null) continue;
                    _pendingCombatSyncRetries.Remove(item.BotNetId);
                    SyncPlayerDataMessage reply = new SyncPlayerDataMessage();
                    reply.player = botPlayer.ToSerializable();
                    bool queued = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, item.BotNetId, reply, "combat-sync-retry");
                    if (queued)
                    {
                        if (currentRoundId > 0L)
                        {
                            lock (_barrierReplyLock)
                            {
                                _lastRepliedCombatSyncRound[item.BotNetId] = currentRoundId;
                            }
                        }
                        int safeFloor = 0;
                        try { safeFloor = runState.TotalFloor; }
                        catch (Exception floorEx)
                        {
                            HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TotalFloor read error: " + floorEx.Message);
                        }
                        HybridRoomRoster.LogBridgeInfo(string.Format(
                            "[AiTeammate][Hybrid] Bot {0} replied SyncPlayerDataMessage (retry #{1}) for floor={2} (round={3})",
                            item.BotNetId, item.AttemptCount, safeFloor, currentRoundId));
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryDrainPendingCombatSyncRetries error: " + ex.Message);
            }
        }

        private static readonly FieldInfo _restSitesListField = AccessTools.Field(typeof(RestSiteSynchronizer), "_restSites");
        private static readonly FieldInfo _restPlayerCollField = AccessTools.Field(typeof(RestSiteSynchronizer), "_playerCollection");
        private static readonly FieldInfo _rewardStatesListField = AccessTools.Field(typeof(RewardsSetSynchronizer), "_rewardStates");
        private static readonly FieldInfo _rewardPlayerCollField = AccessTools.Field(typeof(RewardsSetSynchronizer), "_playerCollection");
        private static readonly FieldInfo _actReadyPlayersField = AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
        private static readonly FieldInfo _loadLobbyConnectingField = AccessTools.Field(typeof(LoadRunLobby), "_connectingPlayers");
        private static readonly MethodInfo _mHandshakeSucceeded = AccessTools.Method(typeof(NetHostGameService), "HandshakeSucceeded", new Type[] { typeof(ulong), typeof(PeerVersionInfo) });
        private static readonly MethodInfo _mLoadLobbyOnConn = AccessTools.Method(typeof(LoadRunLobby), "OnConnectedToClientAsHost", new Type[] { typeof(ulong) });
        private static readonly ConcurrentDictionary<Type, FieldInfo> _cachedTypeFields = new ConcurrentDictionary<Type, FieldInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _cachedTypeProps = new ConcurrentDictionary<Type, PropertyInfo>();

        internal static FieldInfo GetCachedField(Type t, string fieldName, BindingFlags flags)
        {
            if (t == null) return null;
            FieldInfo fi;
            if (_cachedTypeFields.TryGetValue(t, out fi) && fi != null && fi.Name == fieldName) return fi;
            FieldInfo found = t.GetField(fieldName, flags);
            if (found != null) _cachedTypeFields[t] = found;
            return found;
        }

        private static PropertyInfo GetCachedProp(Type t, string propName, BindingFlags flags)
        {
            if (t == null) return null;
            PropertyInfo pi;
            if (_cachedTypeProps.TryGetValue(t, out pi) && pi != null && pi.Name == propName) return pi;
            PropertyInfo found = t.GetProperty(propName, flags);
            if (found != null) _cachedTypeProps[t] = found;
            return found;
        }

        private static bool IsPlayerRestSiteIncomplete(RestSiteSynchronizer sync, ulong botNetId)
        {
            try
            {
                if (sync == null || _restSitesListField == null || _restPlayerCollField == null) return true;
                IList restSites = _restSitesListField.GetValue(sync) as IList;
                IPlayerCollection coll = _restPlayerCollField.GetValue(sync) as IPlayerCollection;
                if (restSites == null || coll == null) return true;
                Player bot = coll.GetPlayer(botNetId);
                if (bot == null) return false;
                int slot = coll.GetPlayerSlotIndex(bot);
                if (slot < 0 || slot >= restSites.Count) return false;
                object prs = restSites[slot];
                if (prs == null) return false;
                FieldInfo fTcs = GetCachedField(prs.GetType(), "completionTaskSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (fTcs == null) return true;
                TaskCompletionSource tcs = fTcs.GetValue(prs) as TaskCompletionSource;
                return tcs != null && !tcs.Task.IsCompleted;
            }
            catch
            {
                return true;
            }
        }

        public static bool HasInFlightRestSiteWorkForBot(ulong botNetId)
        {
            if (botNetId == 0UL) return false;
            return HybridVirtualPeerPump.HasLocationSettledPacketWithTag(botNetId, "RestSiteOptionChosen")
                || HybridVirtualPeerPump.HasQueuedPacketWithTag(botNetId, "RestSiteOptionChosen")
                || HybridVirtualPeerPump.HasQueuedPlayerChoicePacket(botNetId)
                || LocalDuoHost.HasPendingChoiceForBotWithSourcePrefix(botNetId, "FromDeckForUpgrade");
        }

        public static bool TryReplyRestSiteSkippedForVirtualBot(
            NetHostGameService hostSvc,
            ulong botNetId,
            RunLocation location)
        {
            try
            {
                if (hostSvc == null) hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;

                if (HasInFlightRestSiteWorkForBot(botNetId))
                {
                    int settled = HybridVirtualPeerPump.FlushLocationSettledMessages();
                    int choices = HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier(16, "restsite-inflight-before-skip");
                    int barriers = HybridVirtualPeerPump.FlushHighPriorityBarrierMessagesNow(16, "restsite-inflight-before-skip");
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Deferred RestSiteSkippedMessage for bot=P{0}: in-flight rest/upgrade choice active (settled={1}, choices={2}, barriers={3})",
                        botNetId, settled, choices, barriers));
                    return false;
                }

                if (LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null && RunManager.Instance.RestSiteSynchronizer != null)
                {
                    if (!IsPlayerRestSiteIncomplete(RunManager.Instance.RestSiteSynchronizer, botNetId))
                    {
                        return false;
                    }
                }

                RestSiteSkippedMessage reply = new RestSiteSkippedMessage();
                reply.Location = location;
                bool ok = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, reply, "restsite-skip");
                if (ok)
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Bot {0} replied RestSiteSkippedMessage",
                        botNetId));
                }
                return ok;
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReplyRestSiteSkippedForVirtualBot error: " + ex.Message);
                return false;
            }
        }

        public static void RestSiteBeforeLocalExitedPostfix(RestSiteSynchronizer __instance)
        {
            try
            {
                if (__instance == null || !HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return;

                RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                for (int i = 0; i < bots.Count; i++)
                {
                    ulong botId = bots[i];
                    if (HasInFlightRestSiteWorkForBot(botId))
                    {
                        HybridVirtualPeerPump.FlushLocationSettledMessages();
                        HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier(16, "restsite-before-exit");
                        HybridVirtualPeerPump.FlushHighPriorityBarrierMessagesNow(16, "restsite-before-exit");
                        continue;
                    }
                    if (IsPlayerRestSiteIncomplete(__instance, botId))
                    {
                        TryReplyRestSiteSkippedForVirtualBot(hostSvc, botId, loc);
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] RestSiteBeforeLocalExitedPostfix error: " + ex.Message);
            }
        }

        public static bool ShouldAutoReplyRewardSetSkip(bool botHasActiveSetWithMatchingId, bool botHasRemainingUnclaimedRewards)
        {
            return botHasActiveSetWithMatchingId && !botHasRemainingUnclaimedRewards;
        }

        private static void ProbeBotRewardSetState(
            RewardsSetSynchronizer rssSync,
            ulong botNetId,
            int setId,
            out bool hasActiveMatchingSet,
            out bool hasRemainingUnclaimedRewards)
        {
            hasActiveMatchingSet = false;
            hasRemainingUnclaimedRewards = false;
            try
            {
                if (rssSync == null || _rewardStatesListField == null || _rewardPlayerCollField == null) return;
                IList rewardStates = _rewardStatesListField.GetValue(rssSync) as IList;
                IPlayerCollection coll = _rewardPlayerCollField.GetValue(rssSync) as IPlayerCollection;
                if (rewardStates == null || coll == null) return;
                Player bot = coll.GetPlayer(botNetId);
                if (bot == null) return;
                int slot = coll.GetPlayerSlotIndex(bot);
                if (slot < 0 || slot >= rewardStates.Count) return;
                object prs = rewardStates[slot];
                if (prs == null) return;
                FieldInfo fStack = GetCachedField(prs.GetType(), "rewardsStack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                IList stack = fStack != null ? (fStack.GetValue(prs) as IList) : null;
                if (stack == null || stack.Count == 0) return;

                for (int si = 0; si < stack.Count; si++)
                {
                    object rss = stack[si];
                    if (rss == null) continue;
                    FieldInfo fTcs = GetCachedField(rss.GetType(), "completionSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    TaskCompletionSource tcs = fTcs != null ? (fTcs.GetValue(rss) as TaskCompletionSource) : null;
                    if (tcs != null && tcs.Task.IsCompleted) continue;

                    FieldInfo fSet = rss.GetType().GetField("set", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    MegaCrit.Sts2.Core.Rewards.RewardsSet setObj = fSet != null ? (fSet.GetValue(rss) as MegaCrit.Sts2.Core.Rewards.RewardsSet) : null;
                    if (setObj == null || setObj.Id != setId) continue;

                    hasActiveMatchingSet = true;
                    bool allSelected = setObj.AllRewardsSuccessfullySelected;
                    int remCount = setObj.Rewards != null ? setObj.Rewards.Count : 0;
                    hasRemainingUnclaimedRewards = !allSelected && remCount > 0;
                    return;
                }
            }
            catch { }
        }

        public static bool TryReplyRewardSetSkippedForVirtualBot(
            NetHostGameService hostSvc,
            ulong botNetId,
            RunLocation location,
            int setId,
            bool? overrideHasMatchingSet = null,
            bool? overrideHasRemainingRewards = null)
        {
            try
            {
                if (hostSvc == null) hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;

                if (overrideHasMatchingSet.HasValue && overrideHasRemainingRewards.HasValue)
                {
                    if (!ShouldAutoReplyRewardSetSkip(overrideHasMatchingSet.Value, overrideHasRemainingRewards.Value))
                    {
                        return false;
                    }
                }
                else if (LocalDuoHost.IsGodotNativeLoaded() && RunManager.Instance != null && RunManager.Instance.RewardsSetSynchronizer != null)
                {
                    bool hasMatchingSet;
                    bool hasRemainingRewards;
                    ProbeBotRewardSetState(RunManager.Instance.RewardsSetSynchronizer, botNetId, setId, out hasMatchingSet, out hasRemainingRewards);
                    if (!ShouldAutoReplyRewardSetSkip(hasMatchingSet, hasRemainingRewards))
                    {
                        return false;
                    }
                }

                RewardSetSkippedMessage reply = new RewardSetSkippedMessage();
                reply.location = location;
                reply.setId = setId;
                bool ok = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, reply, "rewardset-skip");
                if (ok)
                {
                    HybridRoomRoster.LogBridgeInfo(string.Format(
                        "[AiTeammate][Hybrid] Bot {0} replied RewardSetSkippedMessage setId={1}",
                        botNetId, setId));
                }
                return ok;
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReplyRewardSetSkippedForVirtualBot error: " + ex.Message);
                return false;
            }
        }

        public static bool ShouldReleaseResidualBotRewardSetForShopExit(bool isShopExitContext, bool hasActiveUncompletedSet)
        {
            return isShopExitContext && hasActiveUncompletedSet;
        }

        /// <summary>
        /// Releases any residual uncompleted RewardsSet attached to a managed bot strictly during
        /// merchant shop exit (e.g. triggered by a third-party shop relic), sending standard
        /// RewardSetSkippedMessage over hybrid pump or local loopback so room exit never hangs.
        /// Never invoked during combat/boss reward screens.
        /// </summary>
        public static int ReleaseResidualShopRewardsForBots(string reason)
        {
            int released = 0;
            try
            {
                if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
                {
                    return 0;
                }
                RunManager rm = RunManager.Instance;
                if (rm == null || rm.RewardsSetSynchronizer == null) return 0;
                RewardsSetSynchronizer rssSync = rm.RewardsSetSynchronizer;
                RunState rs = rm.DebugOnlyGetState();
                if (rs == null) return 0;

                bool loopback = LocalDuoHost.IsLocalDuoHostActive;
                bool hybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
                if (!loopback && !hybrid) return 0;

                if (_rewardStatesListField == null || _rewardPlayerCollField == null) return 0;
                IList rewardStates = _rewardStatesListField.GetValue(rssSync) as IList;
                IPlayerCollection coll = _rewardPlayerCollField.GetValue(rssSync) as IPlayerCollection;
                if (rewardStates == null || coll == null) return 0;

                List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(rs);
                if (bots == null || bots.Count == 0) return 0;

                NetHostGameService hostSvc = hybrid ? HybridRoomRoster.GetActiveHostService() : null;
                if (hybrid && (hostSvc == null || !hostSvc.IsConnected)) return 0;

                RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                for (int bi = 0; bi < bots.Count; bi++)
                {
                    Player bot = bots[bi];
                    if (bot == null || bot.NetId == 0UL) continue;
                    int slot = coll.GetPlayerSlotIndex(bot);
                    if (slot < 0 || slot >= rewardStates.Count) continue;
                    object prs = rewardStates[slot];
                    if (prs == null) continue;
                    FieldInfo fStack = GetCachedField(prs.GetType(), "rewardsStack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    IList stack = fStack != null ? (fStack.GetValue(prs) as IList) : null;
                    if (stack == null || stack.Count == 0) continue;

                    for (int si = stack.Count - 1; si >= 0; si--)
                    {
                        object rss = stack[si];
                        if (rss == null) continue;
                        FieldInfo fTcs = GetCachedField(rss.GetType(), "completionSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        TaskCompletionSource tcs = fTcs != null ? (fTcs.GetValue(rss) as TaskCompletionSource) : null;
                        bool tcsPending = tcs == null || !tcs.Task.IsCompleted;

                        FieldInfo fSet = rss.GetType().GetField("set", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        MegaCrit.Sts2.Core.Rewards.RewardsSet setObj = fSet != null ? (fSet.GetValue(rss) as MegaCrit.Sts2.Core.Rewards.RewardsSet) : null;
                        if (setObj == null) continue;
                        bool activeUncompleted = tcsPending && !rssSync.IsRewardsSetCompleted(setObj);
                        if (!ShouldReleaseResidualBotRewardSetForShopExit(true, activeUncompleted)) continue;

                        RewardSetSkippedMessage msg = new RewardSetSkippedMessage();
                        msg.location = loc;
                        msg.setId = setObj.Id;
                        bool sent = false;
                        string channelName = "none";
                        if (hybrid)
                        {
                            sent = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, bot.NetId, msg, "shop-exit-rewardset-skip");
                            channelName = sent ? "hybrid-pump" : "hybrid-failed";
                        }
                        else if (loopback)
                        {
                            sent = LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(bot.NetId, msg);
                            if (!sent || !rssSync.IsRewardsSetCompleted(setObj))
                            {
                                try
                                {
                                    MethodInfo mSkipTop = AccessTools.Method(typeof(RewardsSetSynchronizer), "SkipRewardsSetOnStackTopForPlayer", new Type[] { typeof(Player) });
                                    if (mSkipTop != null)
                                    {
                                        mSkipTop.Invoke(rssSync, new object[] { bot });
                                        sent = true;
                                    }
                                }
                                catch { }
                            }
                            channelName = sent ? "loopback" : "loopback-failed";
                        }
                        if (sent)
                        {
                            released++;
                            BattleTraceRecorder.SafePrint(string.Format(
                                "[AiTeammate][Shop] Released residual shop RewardsSet bot=P{0} setId={1} channel={2} reason={3}",
                                bot.NetId, setObj.Id, channelName, reason ?? "shop-exit"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] ReleaseResidualShopRewardsForBots exception: " + ex.Message);
            }
            return released;
        }

        public static void RewardsSetBeforeLeavingRoomPostfix(RewardsSetSynchronizer __instance)
        {
            try
            {
                if (__instance == null || !HybridRoomRoster.HasHybridRealMultiplayerBots()) return;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return;
                if (_rewardStatesListField == null || _rewardPlayerCollField == null) return;

                IList rewardStates = _rewardStatesListField.GetValue(__instance) as IList;
                IPlayerCollection coll = _rewardPlayerCollField.GetValue(__instance) as IPlayerCollection;
                if (rewardStates == null || coll == null) return;

                RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                for (int bi = 0; bi < bots.Count; bi++)
                {
                    ulong botId = bots[bi];
                    Player bot = coll.GetPlayer(botId);
                    if (bot == null) continue;
                    int slot = coll.GetPlayerSlotIndex(bot);
                    if (slot < 0 || slot >= rewardStates.Count) continue;
                    object prs = rewardStates[slot];
                    if (prs == null) continue;
                    FieldInfo fStack = GetCachedField(prs.GetType(), "rewardsStack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    IList stack = fStack != null ? (fStack.GetValue(prs) as IList) : null;
                    if (stack == null || stack.Count == 0) continue;

                    for (int si = 0; si < stack.Count; si++)
                    {
                        object rss = stack[si];
                        if (rss == null) continue;
                        FieldInfo fTcs = GetCachedField(rss.GetType(), "completionSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        TaskCompletionSource tcs = fTcs != null ? (fTcs.GetValue(rss) as TaskCompletionSource) : null;
                        if (tcs != null && tcs.Task.IsCompleted) continue;

                        FieldInfo fSet = rss.GetType().GetField("set", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        object setObj = fSet != null ? fSet.GetValue(rss) : null;
                        if (setObj == null) continue;
                        PropertyInfo pId = GetCachedProp(setObj.GetType(), "Id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pId == null) continue;
                        int setId = (int)pId.GetValue(setObj, null);
                        TryReplyRewardSetSkippedForVirtualBot(hostSvc, botId, loc, setId);
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] RewardsSetBeforeLeavingRoomPostfix error: " + ex.Message);
            }
        }

        public static void ActChangeMoveToNextActPostfix()
        {
            lock (_barrierReplyLock)
            {
                _repliedActVoteKeys.Clear();
            }
        }

        public static bool TryVoteActChangeForAllHybridBots(int actIndex, NetHostGameService overrideHostSvc = null)
        {
            try
            {
                NetHostGameService hostSvc = overrideHostSvc ?? HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                if (bots.Count == 0) return false;

                RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
                bool any = false;
                for (int i = 0; i < bots.Count; i++)
                {
                    ulong botId = bots[i];
                    string actKey = botId + ":act_vote_" + actIndex;
                    bool shouldSend;
                    lock (_barrierReplyLock)
                    {
                        shouldSend = _repliedActVoteKeys.Add(actKey);
                    }
                    if (!shouldSend) continue;

                    RequestEnqueueActionMessage req = new RequestEnqueueActionMessage();
                    req.action = new NetVoteToMoveToNextActAction { currentActIndex = actIndex };
                    req.location = loc;
                    if (HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botId, req, "act-vote"))
                    {
                        any = true;
                        HybridRoomRoster.LogBridgeInfo(string.Format(
                            "[AiTeammate][Hybrid] Bot {0} voted NetVoteToMoveToNextActAction(act={1})",
                            botId, actIndex));
                    }
                }
                return any;
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryVoteActChangeForAllHybridBots error: " + ex.Message);
                return false;
            }
        }

        private static bool AreAllHumansReadyForActChange()
        {
            try
            {
                if (!LocalDuoHost.IsGodotNativeLoaded() || RunManager.Instance == null) return true;
                ActChangeSynchronizer sync = RunManager.Instance.ActChangeSynchronizer;
                RunState rs = RunManager.Instance.DebugOnlyGetState();
                if (sync == null || rs == null || rs.Players == null || _actReadyPlayersField == null) return true;
                IList readyList = _actReadyPlayersField.GetValue(sync) as IList;
                if (readyList == null) return false;
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    Player p = rs.Players[i];
                    if (p == null) continue;
                    if (HybridRoomRoster.IsVirtualBotReservedRange(p.NetId) || HybridRoomRoster.IsRegisteredVirtualBot(p.NetId)) continue;
                    int slot = rs.GetPlayerSlotIndex(p);
                    if (slot < 0 || slot >= readyList.Count) return false;
                    if (!(readyList[slot] is bool) || !(bool)readyList[slot]) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryReplyHostActionBarrierForVirtualBot(
            NetHostGameService hostSvc,
            ulong botNetId,
            ActionEnqueuedMessage aem,
            bool isHostSender = true)
        {
            try
            {
                if (aem.action is NetReadyToBeginEnemyTurnAction)
                {
                    bool shouldSend = false;
                    string dedupKey;
                    lock (_barrierReplyLock)
                    {
                        _lastEnemyTurnReadyLoc = aem.location;
                        _hasLastEnemyTurnReadyLoc = true;
                        dedupKey = BuildEnemyTurnReadyDedupKey(botNetId, aem.location);
                        shouldSend = _repliedReadyEnemyTurnKeys.Add(dedupKey);
                    }
                    if (shouldSend)
                    {
                        RequestEnqueueActionMessage req = new RequestEnqueueActionMessage();
                        req.action = new NetReadyToBeginEnemyTurnAction();
                        req.location = aem.location;
                        bool ok = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, req, "ready-enemy-turn");
                        if (ok)
                        {
                            HybridRoomRoster.LogBridgeInfo(string.Format(
                                "[AiTeammate][Hybrid] Bot {0} replied RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) loc={1} key={2}",
                                botNetId, aem.location, dedupKey));
                        }
                        return ok;
                    }
                    return false;
                }

                if (aem.action is NetVoteToMoveToNextActAction)
                {
                    if (!isHostSender && !AreAllHumansReadyForActChange())
                    {
                        return false;
                    }
                    NetVoteToMoveToNextActAction nva = (NetVoteToMoveToNextActAction)aem.action;
                    int actIdx = nva.currentActIndex;
                    string actKey = botNetId + ":act_vote_" + actIdx;
                    bool shouldSendAct = false;
                    lock (_barrierReplyLock)
                    {
                        shouldSendAct = _repliedActVoteKeys.Add(actKey);
                    }
                    if (shouldSendAct)
                    {
                        RequestEnqueueActionMessage req = new RequestEnqueueActionMessage();
                        req.action = new NetVoteToMoveToNextActAction { currentActIndex = actIdx };
                        req.location = aem.location;
                        bool okAct = HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, req, "act-vote");
                        if (okAct)
                        {
                            HybridRoomRoster.LogBridgeInfo(string.Format(
                                "[AiTeammate][Hybrid] Bot {0} mirrored NetVoteToMoveToNextActAction(act={1})",
                                botNetId, actIdx));
                        }
                        return okAct;
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReplyHostActionBarrierForVirtualBot error: " + ex.Message);
            }
            return false;
        }

        public static bool ForceResendEnemyTurnReadyIfPending()
        {
            try
            {
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;
                RunLocation loc;
                lock (_barrierReplyLock)
                {
                    if (!_hasLastEnemyTurnReadyLoc) return false;
                    _repliedReadyEnemyTurnKeys.Clear();
                    loc = _lastEnemyTurnReadyLoc;
                }
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();
                bool any = false;
                for (int i = 0; i < bots.Count; i++)
                {
                    ulong botId = bots[i];
                    string dedupKey;
                    lock (_barrierReplyLock)
                    {
                        dedupKey = BuildEnemyTurnReadyDedupKey(botId, loc);
                        _repliedReadyEnemyTurnKeys.Add(dedupKey);
                    }
                    RequestEnqueueActionMessage req = new RequestEnqueueActionMessage();
                    req.action = new NetReadyToBeginEnemyTurnAction();
                    req.location = loc;
                    if (HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botId, req, "watchdog-ready-enemy-turn"))
                    {
                        any = true;
                        HybridRoomRoster.LogBridgeInfo(string.Format(
                            "[AiTeammate][Hybrid] Watchdog resent RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) bot={0} key={1}",
                            botId, dedupKey));
                    }
                }
                return any;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryForceSendEnemyTurnReadyForBot(ulong botId, string reason)
        {
            try
            {
                if (botId == 0UL) return false;
                NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
                if (hostSvc == null || !hostSvc.IsConnected) return false;
                if (!HybridRoomRoster.IsRegisteredVirtualBot(botId)) return false;

                RunLocation loc;
                lock (_barrierReplyLock)
                {
                    loc = _hasLastEnemyTurnReadyLoc ? _lastEnemyTurnReadyLoc : LocalLoopbackTestNetHost.GetCurrentActionLocation();
                }

                RequestEnqueueActionMessage req = new RequestEnqueueActionMessage();
                req.action = new NetReadyToBeginEnemyTurnAction();
                req.location = loc;
                if (HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botId, req, "watchdog-ready-enemy-turn"))
                {
                    string dedupKey = BuildEnemyTurnReadyDedupKey(botId, loc);
                    lock (_barrierReplyLock)
                    {
                        _repliedReadyEnemyTurnKeys.Add(dedupKey);
                    }
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][Hybrid] Watchdog force-sent RequestEnqueueActionMessage(NetReadyToBeginEnemyTurnAction) bot={0} reason={1} key={2}",
                        botId, reason ?? "flush-watchdog", dedupKey));
                    return true;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Hybrid] TryForceSendEnemyTurnReadyForBot error: " + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// Frame ticker invoked from LocalDuoHost.Tick():
        /// 1) Pumps queued virtual bot packets into NetHostGameService.OnPacketReceived (deferred, main-thread).
        /// 2) Retries delayed SyncPlayerDataMessage replies until RunState.Players[bot] finishes hydrating.
        /// 3) Completes newly joined virtual bots' Character + Ready messages once admitted into StartRunLobby.Players.
        /// 4) Drives combat / room automation when a real multiplayer hybrid room has active managed AI bots.
        /// </summary>
        public static void TickFrame(double nowSec)
        {
            try
            {
                if (!HybridRoomRoster.HasHybridRealMultiplayerBots()) return;

                HybridVirtualPeerPump.FlushLocationSettledMessages();
                HybridVirtualPeerPump.FlushPendingBotMessages(16);
                TryDrainPendingCombatSyncRetries(nowSec);

                if (nowSec - _lastLobbySyncCheckAt >= 0.05)
                {
                    _lastLobbySyncCheckAt = nowSec;
                    TickPendingLobbyBotProfiles(false);
                }

                // Inside active run (Host + >=1 hybrid AI bot, non-headless): drive bot combat & room watchdogs.
                if (RunManager.Instance != null && RunManager.Instance.IsInProgress && !RunManager.Instance.IsGameOver)
                {
                    HybridBlackScreenDiagWatchdog.TickCheck(nowSec);
                    if ((nowSec - _lastHybridCombatTickAt) >= 0.02)
                    {
                        _lastHybridCombatTickAt = nowSec;
                        LocalDuoHost.TickHybridManagedBots(nowSec);
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TickFrame warning: " + ex.Message);
            }
        }

        private static readonly FieldInfo _fStartRunLobbyIsBeginningRun = AccessTools.Field(typeof(StartRunLobby), "_isBeginningRun");

        public static bool IsStartLobbyBeginningRun(StartRunLobby lobby)
        {
            if (lobby == null) return false;
            try
            {
                if (_fStartRunLobbyIsBeginningRun != null)
                {
                    object val = _fStartRunLobbyIsBeginningRun.GetValue(lobby);
                    if (val is bool) return (bool)val;
                }
            }
            catch { }
            return false;
        }

        public static CharacterModel ResolveHybridUiDisplayCharacter(ulong botNetId, StartRunLobby lobby)
        {
            CharacterModel targetChar;
            bool pendingSync;
            HybridRoomRoster.GetBotCharacterAndSyncState(botNetId, out targetChar, out pendingSync);

            CharacterModel lobbyChar = null;
            if (lobby != null && lobby.Players != null)
            {
                for (int pi = 0; pi < lobby.Players.Count; pi++)
                {
                    if (lobby.Players[pi].id == botNetId)
                    {
                        lobbyChar = lobby.Players[pi].character;
                        break;
                    }
                }
            }

            if (lobbyChar != null && !pendingSync)
            {
                return lobbyChar;
            }
            return targetChar != null ? targetChar : lobbyChar;
        }

        public static void StartRunLobbyBeginRunForAllPlayersPrefix(StartRunLobby __instance)
        {
            try
            {
                if (ObserverMode.ObserverOnlyModeRaw) return;
                if (HybridRoomRoster.GetRegisteredBotCount() <= 0 || LocalDuoHost.IsLocalDuoHostActive) return;
                if (__instance == null || __instance.NetService == null || __instance.NetService.Type != NetGameType.Host) return;

                NetHostGameService hostSvc = __instance.NetService as NetHostGameService;
                if (hostSvc != null && hostSvc.IsConnected)
                {
                    HybridRoomRoster.SetActiveLobbyContext(hostSvc, __instance, HybridRoomRoster.GetActiveCharSelectScreen());
                }
                HybridVirtualPeerPump.FlushPendingBotMessages(32);
                TickPendingLobbyBotProfiles(true);
                HybridVirtualPeerPump.FlushPendingBotMessages(32);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Hybrid] StartRunLobbyBeginRunForAllPlayersPrefix error: " + ex.Message);
            }
        }

        private static void TickPendingLobbyBotProfiles()
        {
            TickPendingLobbyBotProfiles(false);
        }

        public static void TickPendingLobbyBotProfiles(bool forceImmediate)
        {
            if (ObserverMode.ObserverOnlyModeRaw) return;
            NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
            if (hostSvc == null || !hostSvc.IsConnected) return;

            StartRunLobby lobby = HybridRoomRoster.GetActiveStartLobby();
            if (lobby != null && lobby.Players != null)
            {
                bool lobbyBeginning = IsStartLobbyBeginningRun(lobby);
                bool anyUpdated = false;
                List<ulong> botIds = HybridRoomRoster.GetRegisteredBotNetIds();
                for (int i = 0; i < botIds.Count; i++)
                {
                    ulong botNetId = botIds[i];
                    bool inLobbyPlayers = false;
                    StartRunLobbyPlayer lobbyPlayer = default(StartRunLobbyPlayer);
                    for (int pi = 0; pi < lobby.Players.Count; pi++)
                    {
                        if (lobby.Players[pi].id == botNetId)
                        {
                            inLobbyPlayers = true;
                            lobbyPlayer = lobby.Players[pi];
                            break;
                        }
                    }
                    if (!inLobbyPlayers) continue;

                    CharacterModel desiredChar;
                    if (!HybridRoomRoster.TryPeekPendingProfileSync(botNetId, out desiredChar))
                    {
                        continue;
                    }

                    bool charMatches = desiredChar == null
                        || (lobbyPlayer.character != null && lobbyPlayer.character.Id != null
                            && desiredChar.Id != null && lobbyPlayer.character.Id == desiredChar.Id);
                    if (charMatches && lobbyPlayer.isReady)
                    {
                        HybridRoomRoster.MarkPendingProfileSync(botNetId, false);
                        anyUpdated = true;
                        continue;
                    }

                    if (lobbyBeginning)
                    {
                        continue;
                    }

                    if (desiredChar != null && !charMatches
                        && (forceImmediate || !HybridVirtualPeerPump.HasQueuedPacketWithTag(botNetId, "HybridLobbyCharSync")))
                    {
                        LobbyPlayerChangedCharacterMessage chMsg = new LobbyPlayerChangedCharacterMessage();
                        chMsg.character = desiredChar;
                        chMsg.isRotatingDread = false;
                        HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, chMsg, "HybridLobbyCharSync");
                    }
                    if (!lobbyPlayer.isReady
                        && (forceImmediate || !HybridVirtualPeerPump.HasQueuedPacketWithTag(botNetId, "HybridLobbyReady")))
                    {
                        LobbyPlayerSetReadyMessage readyMsg = new LobbyPlayerSetReadyMessage();
                        readyMsg.ready = true;
                        HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, readyMsg, "HybridLobbyReady");
                    }
                    anyUpdated = true;
                }
                if (anyUpdated)
                {
                    RefreshHybridLobbyUiControls();
                }
                return;
            }

            LoadRunLobby loadLobby = HybridRoomRoster.GetActiveLoadLobby();
            if (loadLobby != null && loadLobby.Players != null)
            {
                List<ulong> botIds = HybridRoomRoster.GetRegisteredBotNetIds();
                for (int i = 0; i < botIds.Count; i++)
                {
                    ulong botNetId = botIds[i];
                    bool inLoadPlayers = false;
                    for (int pi = 0; pi < loadLobby.Players.Count; pi++)
                    {
                        if (loadLobby.Players[pi].id == botNetId)
                        {
                            inLoadPlayers = true;
                            break;
                        }
                    }
                    if (!inLoadPlayers) continue;

                    CharacterModel unusedChar;
                    if (HybridRoomRoster.TryMarkPendingProfileSyncConsumed(botNetId, out unusedChar))
                    {
                        LobbyPlayerSetReadyMessage readyMsg = new LobbyPlayerSetReadyMessage();
                        readyMsg.ready = true;
                        HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, readyMsg, "HybridLoadReady");
                        HybridRoomRoster.LogBridgeInfo(string.Format(
                            "[AiTeammate][Hybrid] Reconnected & readied virtual AI bot P{0} in LoadRunLobby",
                            botNetId));
                    }
                }
            }
        }

        // =========================================================================
        // Live Lobby Management (+ Add AI / - Remove AI / Cycle Bot Character)
        // =========================================================================

        public static SerializableUnlockState BuildHostSerializableUnlockState(out int maxStdAsc, out int maxBlitzAsc)
        {
            maxStdAsc = 20;
            maxBlitzAsc = 0;
            try
            {
                if (SaveManager.Instance != null && SaveManager.Instance.Progress != null)
                {
                    maxStdAsc = SaveManager.Instance.Progress.MaxMultiplayerAscension;
                    maxBlitzAsc = SaveManager.Instance.Progress.MaxBlitzAscension;
                    UnlockState us = new UnlockState(SaveManager.Instance.Progress);
                    return us.ToSerializable();
                }
            }
            catch { }
            return UnlockState.none.ToSerializable();
        }

        public static bool TryAddVirtualBotToLiveLobby(StartRunLobby lobby, CharacterModel requestedCharacter, out ulong assignedNetId, out string failReason)
        {
            assignedNetId = 0UL;
            failReason = null;
            if (lobby == null)
            {
                failReason = "lobby-null";
                return false;
            }
            NetHostGameService hostSvc = lobby.NetService as NetHostGameService;
            if (hostSvc == null || !hostSvc.IsConnected)
            {
                failReason = "not-real-host-service";
                return false;
            }
            if (LocalDuoHost.IsLocalDuoHostActive)
            {
                failReason = "local-loopback-active";
                return false;
            }
            if (lobby.IsAboutToBeginGame())
            {
                failReason = "run-starting";
                return false;
            }
            int currentCount = lobby.Players != null ? lobby.Players.Count : 0;
            if (currentCount >= 4)
            {
                failReason = "lobby-full";
                return false;
            }

            int chosenSlot = 0;
            for (int slot = 1; slot <= HybridRoomRoster.MaxVirtualBotSlots; slot++)
            {
                ulong candId = HybridRoomRoster.GetVirtualBotNetIdForSlot(slot);
                if (!HybridRoomRoster.IsRegisteredVirtualBot(candId))
                {
                    bool usedInLobby = false;
                    if (lobby.Players != null)
                    {
                        for (int pi = 0; pi < lobby.Players.Count; pi++)
                        {
                            if (lobby.Players[pi].id == candId) { usedInLobby = true; break; }
                        }
                    }
                    if (!usedInLobby)
                    {
                        chosenSlot = slot;
                        assignedNetId = candId;
                        break;
                    }
                }
            }
            if (chosenSlot == 0 || assignedNetId == 0UL)
            {
                failReason = "no-free-virtual-slot";
                return false;
            }

            CharacterModel pickedChar = requestedCharacter;
            if (pickedChar == null)
            {
                pickedChar = PickDefaultBotCharacterForSlot(chosenSlot, HybridRoomRoster.GetActiveCharSelectScreen());
            }

            HybridRoomRoster.SetActiveLobbyContext(hostSvc, lobby, HybridRoomRoster.GetActiveCharSelectScreen());
            HybridRoomRoster.RegisterVirtualBot(assignedNetId, chosenSlot, pickedChar, hostSvc, true);
            ObserverMode.InvalidateCache();

            // Step 1: Admit virtual peer via NetHostGameService.HandshakeSucceeded -> populates _connectedPeers,
            // registers _qualityTracker, fires ClientConnected -> StartRunLobby sends InitialGameInfoMessage (safely intercepted).
            try
            {
                MethodInfo mHandshakeOk = AccessTools.Method(typeof(NetHostGameService), "HandshakeSucceeded",
                    new Type[] { typeof(ulong), typeof(PeerVersionInfo) });
                if (mHandshakeOk == null)
                {
                    HybridRoomRoster.UnregisterVirtualBot(assignedNetId);
                    failReason = "missing-HandshakeSucceeded";
                    return false;
                }
                RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(hostSvc, assignedNetId);
                mHandshakeOk.Invoke(hostSvc, new object[] { assignedNetId, hostSvc.LocalVersion });
            }
            catch (Exception exHs)
            {
                HybridRoomRoster.UnregisterVirtualBot(assignedNetId);
                failReason = "handshake-ex:" + exHs.Message;
                return false;
            }

            // Step 2: Enqueue ClientLobbyJoinRequestMessage through HybridVirtualPeerPump, flush immediately so bot
            // joins StartRunLobby.Players, then immediately enqueue + flush character & ready sync on the same call.
            int maxStdAsc, maxBlitzAsc;
            ClientLobbyJoinRequestMessage joinMsg = new ClientLobbyJoinRequestMessage();
            joinMsg.unlockState = BuildHostSerializableUnlockState(out maxStdAsc, out maxBlitzAsc);
            joinMsg.maxStandardAscension = maxStdAsc;
            joinMsg.maxBlitzAscension = maxBlitzAsc;

            HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, assignedNetId, joinMsg, "HybridLobbyJoinRequest");
            HybridVirtualPeerPump.FlushPendingBotMessages(16);
            TickPendingLobbyBotProfiles(true);
            HybridVirtualPeerPump.FlushPendingBotMessages(16);
            TickPendingLobbyBotProfiles(true);

            BattleTraceRecorder.SafePrint(string.Format(
                "[AiTeammate][Hybrid] Added virtual AI slot={0} netId={1} char={2} playersNow={3}",
                chosenSlot, assignedNetId,
                (pickedChar != null && pickedChar.Id != null) ? pickedChar.Id.Entry : "default",
                lobby.Players != null ? lobby.Players.Count : (currentCount + 1)));
            return true;
        }

        public static bool TryRemoveLastVirtualBotFromLiveLobby(out ulong removedNetId)
        {
            removedNetId = 0UL;
            List<ulong> ids = HybridRoomRoster.GetRegisteredBotNetIds();
            if (ids.Count == 0) return false;
            removedNetId = ids[ids.Count - 1];
            return TryRemoveVirtualBotFromLiveLobby(removedNetId);
        }

        private static string FormatRemoteHumanIdsInLobby(StartRunLobby lobby, ulong hostId)
        {
            if (lobby == null || lobby.Players == null) return "none";
            List<string> remotes = new List<string>();
            for (int i = 0; i < lobby.Players.Count; i++)
            {
                ulong id = lobby.Players[i].id;
                if (id != 0UL && id != hostId && !HybridRoomRoster.IsRegisteredVirtualBot(id))
                {
                    remotes.Add(id.ToString());
                }
            }
            return remotes.Count > 0 ? string.Join(",", remotes.ToArray()) : "none";
        }

        public static bool TryRemoveVirtualBotFromLiveLobby(ulong botNetId)
        {
            if (botNetId == 0UL || !HybridRoomRoster.IsRegisteredVirtualBot(botNetId)) return false;
            NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
            StartRunLobby lobby = HybridRoomRoster.GetActiveStartLobby();
            ulong hostId = hostSvc != null ? hostSvc.NetId : 0UL;
            string remoteHumans = FormatRemoteHumanIdsInLobby(lobby, hostId);
            if (hostSvc != null && hostSvc.IsConnected)
            {
                hostSvc.DisconnectClient(botNetId, NetError.Quit, true, "host-removed-ai");
            }
            else
            {
                HybridRoomRoster.UnregisterVirtualBot(botNetId);
                if (lobby != null && lobby.Players != null)
                {
                    for (int i = lobby.Players.Count - 1; i >= 0; i--)
                    {
                        if (lobby.Players[i].id == botNetId)
                        {
                            StartRunLobbyPlayer p = lobby.Players[i];
                            lobby.Players.RemoveAt(i);
                            if (lobby.LobbyListener != null)
                            {
                                try { lobby.LobbyListener.RemotePlayerDisconnected(p); } catch { }
                            }
                        }
                    }
                }
            }
            HybridRoomRoster.LogBridgeInfo(string.Format("[AiTeammate][Hybrid] Removed virtual AI netId={0} remoteHumans=[{1}]", botNetId, remoteHumans));
            return true;
        }

        public static bool CycleHybridBotCharacter(ulong botNetId, NCharacterSelectScreen screen)
        {
            if (ObserverMode.ObserverOnlyModeRaw) return false;
            if (!HybridRoomRoster.IsRegisteredVirtualBot(botNetId)) return false;
            StartRunLobby lobby = HybridRoomRoster.GetActiveStartLobby();
            if (IsStartLobbyBeginningRun(lobby))
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][Hybrid] Ignored CycleHybridBotCharacter netId={0}: StartRunLobby already beginning run.",
                    botNetId));
                return false;
            }

            List<CharacterModel> chars = LocalDuoHost.GetHybridCharactersInScreenOrder(screen);
            if (chars == null || chars.Count == 0) chars = LocalDuoHost.GetAllPlayableCharacters(true);
            if (chars == null || chars.Count == 0) return false;

            CharacterModel current = ResolveHybridUiDisplayCharacter(botNetId, lobby);
            if (current == null) current = HybridRoomRoster.GetBotCharacter(botNetId);
            int idx = LocalDuoHost.ComputeNextCycledCharacterIndex(chars, current);
            if (idx < 0 || idx >= chars.Count) idx = 0;
            CharacterModel nextChar = chars[idx];

            HybridRoomRoster.SetBotCharacter(botNetId, nextChar);
            ObserverMode.InvalidateCache();

            NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
            ulong hostId = hostSvc != null ? hostSvc.NetId : 0UL;
            string remoteHumans = FormatRemoteHumanIdsInLobby(lobby, hostId);
            if (hostSvc != null && hostSvc.IsConnected)
            {
                LobbyPlayerChangedCharacterMessage chMsg = new LobbyPlayerChangedCharacterMessage();
                chMsg.character = nextChar;
                chMsg.isRotatingDread = false;
                HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, chMsg, "HybridCycleChar");

                LobbyPlayerSetReadyMessage readyMsg = new LobbyPlayerSetReadyMessage();
                readyMsg.ready = true;
                HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, readyMsg, "HybridCycleReady");

                HybridVirtualPeerPump.FlushPendingBotMessages(16);
                TickPendingLobbyBotProfiles(true);
            }
            RefreshHybridLobbyUiControls();
            BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Hybrid] Cycled AI netId={0} -> {1} remoteHumans=[{2}]",
                botNetId, (nextChar != null && nextChar.Id != null) ? nextChar.Id.Entry : "unknown", remoteHumans));
            return true;
        }

        private static CharacterModel PickDefaultBotCharacterForSlot(int slotIndex, NCharacterSelectScreen screen)
        {
            List<CharacterModel> chars = LocalDuoHost.GetHybridCharactersInScreenOrder(screen);
            if (chars == null || chars.Count == 0) chars = LocalDuoHost.GetAllPlayableCharacters(true);
            if (chars == null || chars.Count == 0) return null;
            return chars[Math.Abs(slotIndex) % chars.Count];
        }

        // =========================================================================
        // Lobby UI Injection (NCharacterSelectScreen.InitializeMultiplayerAsHost)
        // & Load-Run Incompatible Save Banner (NMultiplayerLoadGameScreen)
        // =========================================================================

        private static string _lastLobbySkipDiagKey = "";
        private static long _lastLobbySkipDiagTicks = 0;

        private static void LogHybridLobbySkipThrottled(string reason)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (reason == _lastLobbySkipDiagKey && (nowTicks - _lastLobbySkipDiagTicks) < TimeSpan.TicksPerSecond * 10)
            {
                return;
            }
            _lastLobbySkipDiagKey = reason;
            _lastLobbySkipDiagTicks = nowTicks;
            BattleTraceRecorder.SafePrint("[AiTeammate][Hybrid] lobby-ui-skipped reason=" + reason);
        }

        public static void OnCharacterSelectInitMultiplayerAsHostPostfix(NCharacterSelectScreen __instance, INetGameService gameService, StartRunLobby lobby)
        {
            try
            {
                if (ObserverMode.ObserverOnlyModeRaw)
                {
                    LogHybridLobbySkipThrottled("ObserverOnlyModeRaw=true");
                    return;
                }
                if (__instance == null || gameService == null || lobby == null)
                {
                    LogHybridLobbySkipThrottled(string.Format("null-arg screen={0} svc={1} lobby={2}",
                        __instance != null, gameService != null, lobby != null));
                    return;
                }
                // Strict boundary: ONLY inject on real Steam/ENet Host (NOT Client, NOT LocalDuoHost loopback, NOT Singleplayer).
                if (gameService.Type != NetGameType.Host)
                {
                    LogHybridLobbySkipThrottled("NetGameType=" + gameService.Type.ToString());
                    return;
                }
                NetHostGameService hostSvc = gameService as NetHostGameService;
                if (hostSvc == null)
                {
                    LogHybridLobbySkipThrottled("gameService-not-NetHostGameService:" + gameService.GetType().Name);
                    return;
                }
                if (LocalDuoHost.IsLocalLoopbackNetService(hostSvc))
                {
                    LogHybridLobbySkipThrottled("local-loopback-net-service");
                    return;
                }
                if (LocalDuoHost.IsLocalDuoHostActive)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][Hybrid] Stale LocalDuoHost state detected on real NetHostGameService lobby entry -> self-healing deactivation.");
                    LocalDuoHost.DeactivateForRealMultiplayerOrMenu("OnCharacterSelectInitMultiplayerAsHostPostfix");
                }

                LocalDuoHost.EnsureTickerAttached();

                // Fresh lobby start: clear any stale bots from previous runs.
                HybridVirtualPeerPump.Clear();
                HybridRoomRoster.Clear("NCharacterSelectScreen.InitializeMultiplayerAsHost");
                HybridRoomRoster.SetActiveLobbyContext(hostSvc, lobby, __instance);

                lobby.PlayerConnected += delegate(StartRunLobbyPlayer _) { RefreshHybridLobbyUiDeferred(); };
                lobby.PlayerDisconnected += delegate(StartRunLobbyPlayer _) { RefreshHybridLobbyUiDeferred(); };

                InjectHybridLobbyUi(__instance, lobby);
                BattleTraceRecorder.SafePrint("[AiTeammate][Hybrid] Initialized real multiplayer lobby Host controls.");
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Hybrid] OnCharacterSelectInitMultiplayerAsHostPostfix error: " + ex);
            }
        }

        private static void RefreshHybridLobbyUiDeferred()
        {
            try
            {
                Callable.From(delegate { RefreshHybridLobbyUiControls(); }).CallDeferred();
            }
            catch { }
        }

        private static void InjectHybridLobbyUi(NCharacterSelectScreen screen, StartRunLobby lobby)
        {
            if (screen == null || !GodotObject.IsInstanceValid(screen)) return;
            Control existing = screen.GetNodeOrNull<Control>(HybridLobbyPanelName);
            if (existing != null && GodotObject.IsInstanceValid(existing))
            {
                existing.QueueFree();
            }

            _botSlotRows.Clear();
            _botCharButtons.Clear();
            _botNameEdits.Clear();
            _botCharButtonIds.Clear();

            PanelContainer panel = new PanelContainer();
            panel.Name = HybridLobbyPanelName;
            panel.ZIndex = 100;
            panel.ZAsRelative = false;

            float safeInsetRight = 0f;
            float safeInsetTop = 0f;
            try
            {
                Viewport vp = screen.GetViewport();
                Vector2 vpSize = (vp != null) ? vp.GetVisibleRect().Size : new Vector2(1920f, 1080f);
                Rect2I safeArea = DisplayServer.GetDisplaySafeArea();
                Vector2I winSize = DisplayServer.WindowGetSize();
                if (safeArea.Size.X > 0 && safeArea.Size.Y > 0 && winSize.X > 0 && winSize.Y > 0 && vpSize.X > 0f && vpSize.Y > 0f)
                {
                    float scaleX = vpSize.X / (float)winSize.X;
                    float scaleY = vpSize.Y / (float)winSize.Y;
                    float safeTop = Math.Max(0f, (float)safeArea.Position.Y * scaleY);
                    float safeRight = Math.Min(vpSize.X, (float)(safeArea.Position.X + safeArea.Size.X) * scaleX);
                    safeInsetTop = Math.Max(0f, safeTop);
                    safeInsetRight = Math.Max(0f, vpSize.X - safeRight);
                }
            }
            catch { }

            // Directive #5.282 (B) + Sprint 2 safe-area: Top-right anchor below AI [+] pill, respecting display safe area.
            float rightMargin = 24f + safeInsetRight;
            float topMargin = 108f + safeInsetTop;
            float panelWidth = 368f;
            panel.AnchorLeft = 1f;
            panel.AnchorRight = 1f;
            panel.AnchorTop = 0f;
            panel.AnchorBottom = 0f;
            panel.OffsetLeft = -(rightMargin + panelWidth);
            panel.OffsetRight = -rightMargin;
            panel.OffsetTop = topMargin;
            panel.OffsetBottom = topMargin;
            panel.GrowHorizontal = Control.GrowDirection.Begin;
            panel.GrowVertical = Control.GrowDirection.End;
            panel.CustomMinimumSize = new Vector2(340f, 0f);

            VBoxContainer vbox = new VBoxContainer();
            vbox.AddThemeConstantOverride("separation", 6);
            panel.AddChild(vbox);

            Label header = new Label();
            header.Text = "联机 AI 队友 (M2 · 客机免装Mod)";
            vbox.AddChild(header);

            HBoxContainer row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 6);
            vbox.AddChild(row);

            Button addBtn = new Button();
            addBtn.Text = "+ 添加 AI 队友";
            addBtn.Pressed += delegate
            {
                ulong newId;
                string err;
                if (!TryAddVirtualBotToLiveLobby(lobby, null, out newId, out err))
                {
                    HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] Add AI failed: " + (err ?? "unknown"));
                }
                RefreshHybridLobbyUiControls();
            };
            row.AddChild(addBtn);
            _addBotBtn = addBtn;

            Button removeBtn = new Button();
            removeBtn.Text = "- 移除 AI";
            removeBtn.Pressed += delegate
            {
                ulong remId;
                TryRemoveLastVirtualBotFromLiveLobby(out remId);
                RefreshHybridLobbyUiControls();
            };
            row.AddChild(removeBtn);
            _removeBotBtn = removeBtn;

            for (int slot = 1; slot <= HybridRoomRoster.MaxVirtualBotSlots; slot++)
            {
                ulong slotNetId = HybridRoomRoster.GetVirtualBotNetIdForSlot(slot);
                HBoxContainer slotRow = new HBoxContainer();
                slotRow.AddThemeConstantOverride("separation", 4);
                slotRow.Visible = false;

                Button charBtn = new Button();
                charBtn.Text = string.Format("AI #{0}: -", slot);
                charBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                ulong capturedId = slotNetId;
                charBtn.Pressed += delegate
                {
                    CycleHybridBotCharacter(capturedId, screen);
                };
                slotRow.AddChild(charBtn);

                LineEdit nameEdit = new LineEdit();
                nameEdit.CustomMinimumSize = new Vector2(118f, 0f);
                nameEdit.MaxLength = BotCustomNameStore.MaxNameLength;
                nameEdit.PlaceholderText = string.Format("AI #{0}", slot);
                nameEdit.Text = BotCustomNameStore.GetCustomName(slot);
                int capturedSlot = slot;
                LineEdit capturedEdit = nameEdit;
                Action commitSlotName = delegate
                {
                    if (capturedEdit == null || !GodotObject.IsInstanceValid(capturedEdit)) return;
                    BotNameplateRefresher.CommitCustomNameAndRefresh(capturedSlot, capturedEdit.Text, "hybrid-lobby-name");
                    capturedEdit.Text = BotCustomNameStore.GetCustomName(capturedSlot);
                    RefreshHybridLobbyUiControls();
                };
                nameEdit.TextSubmitted += delegate(string submittedText)
                {
                    commitSlotName();
                };
                nameEdit.FocusExited += delegate
                {
                    commitSlotName();
                };
                slotRow.AddChild(nameEdit);

                vbox.AddChild(slotRow);
                _botSlotRows.Add(slotRow);
                _botCharButtons.Add(charBtn);
                _botNameEdits.Add(nameEdit);
                _botCharButtonIds.Add(slotNetId);
            }

            Label status = new Label();
            status.Text = "当前房间: 0 AI 队友";
            vbox.AddChild(status);
            _statusLabel = status;

            screen.AddChild(panel);
            RefreshHybridLobbyUiControls();
        }

        private static void RefreshHybridLobbyUiControls()
        {
            try
            {
                StartRunLobby lobby = HybridRoomRoster.GetActiveStartLobby();
                int playerCount = (lobby != null && lobby.Players != null) ? lobby.Players.Count : 0;
                List<ulong> bots = HybridRoomRoster.GetRegisteredBotNetIds();

                if (_addBotBtn != null && GodotObject.IsInstanceValid(_addBotBtn))
                {
                    _addBotBtn.Disabled = (playerCount >= 4) || (bots.Count >= HybridRoomRoster.MaxVirtualBotSlots);
                }
                if (_removeBotBtn != null && GodotObject.IsInstanceValid(_removeBotBtn))
                {
                    _removeBotBtn.Disabled = (bots.Count == 0);
                    _removeBotBtn.Visible = (bots.Count > 0);
                }
                if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel))
                {
                    _statusLabel.Text = string.Format("房间人数 {0}/4 (AI {1})", playerCount, bots.Count);
                }
                for (int i = 0; i < _botCharButtons.Count; i++)
                {
                    Button btn = _botCharButtons[i];
                    HBoxContainer slotRow = i < _botSlotRows.Count ? _botSlotRows[i] : null;
                    LineEdit nameEdit = i < _botNameEdits.Count ? _botNameEdits[i] : null;
                    if (btn == null || !GodotObject.IsInstanceValid(btn)) continue;
                    ulong netId = _botCharButtonIds[i];
                    bool registered = HybridRoomRoster.IsRegisteredVirtualBot(netId);
                    if (registered)
                    {
                        CharacterModel ch = ResolveHybridUiDisplayCharacter(netId, lobby);
                        btn.Text = LocalDuoHost.GetBotCharacterButtonLabel(netId, ch);
                        btn.Visible = true;
                        if (slotRow != null && GodotObject.IsInstanceValid(slotRow)) slotRow.Visible = true;
                        if (nameEdit != null && GodotObject.IsInstanceValid(nameEdit) && !nameEdit.HasFocus())
                        {
                            nameEdit.Text = BotCustomNameStore.GetCustomName(i + 1);
                        }
                    }
                    else
                    {
                        btn.Visible = false;
                        if (slotRow != null && GodotObject.IsInstanceValid(slotRow)) slotRow.Visible = false;
                    }
                }
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] RefreshHybridLobbyUiControls error: " + ex.Message);
            }
        }

        public static void LoadRunLobbyCleanUpPostfix(bool disconnectSession)
        {
            try
            {
                if (disconnectSession)
                {
                    if (LocalDuoHost.HasLingeringHostWithoutRun())
                    {
                        LocalDuoHost.DeactivateForRealMultiplayerOrMenu("LoadRunLobby.CleanUp(disconnectSession=true)");
                    }
                    if (HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        ResetForCleanRunOrMenu("LoadRunLobby.CleanUp(disconnectSession=true)");
                    }
                    else
                    {
                        HybridRoomRoster.ClearActiveLoadLobbyOnly();
                    }
                }
                else
                {
                    // Transitioning into NGame.LoadRun -> preserve registered bots for seamless in-run takeover.
                    HybridRoomRoster.ClearActiveLoadLobbyOnly();
                }
            }
            catch { }
        }

        public static void LoadGameInitHostPostfix(NMultiplayerLoadGameScreen __instance, INetGameService gameService, SerializableRun run)
        {
            TryReconnectVirtualBotsInLoadLobby(__instance, gameService, run, "_runLobby");
        }

        public static void CustomRunLoadInitHostPostfix(Control __instance, INetGameService gameService, SerializableRun run)
        {
            TryReconnectVirtualBotsInLoadLobby(__instance, gameService, run, "_lobby");
        }

        public static void TryReconnectVirtualBotsInLoadLobby(Control screen, INetGameService gameService, SerializableRun run, string lobbyFieldName)
        {
            try
            {
                if (screen == null || gameService == null || gameService.Type != NetGameType.Host) return;

                NetHostGameService hostSvc = gameService as NetHostGameService;
                if (hostSvc == null || !hostSvc.IsConnected) return;
                if (LocalDuoHost.IsLocalLoopbackNetService(hostSvc)) return;
                if (LocalDuoHost.IsLocalDuoHostActive)
                {
                    HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] Stale LocalDuoHost state detected on real NetHostGameService LoadRunLobby entry -> self-healing deactivation.");
                    LocalDuoHost.DeactivateForRealMultiplayerOrMenu("TryReconnectVirtualBotsInLoadLobby");
                }

                List<SerializablePlayer> botSaves = HybridRoomRoster.ExtractVirtualBotPlayersFromSave(run);
                if (botSaves.Count == 0) return;

                ResetBarrierState();
                HybridVirtualPeerPump.Clear();
                HybridRoomRoster.Clear("LoadRunLobby.Init");

                LoadRunLobby loadLobby = null;
                try
                {
                    FieldInfo fLobby = GetCachedField(screen.GetType(), lobbyFieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (fLobby != null) loadLobby = fLobby.GetValue(screen) as LoadRunLobby;
                }
                catch { }
                if (loadLobby == null)
                {
                    HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReconnectVirtualBotsInLoadLobby: LoadRunLobby field null (" + lobbyFieldName + ")");
                    return;
                }

                HybridRoomRoster.SetActiveLoadLobbyContext(hostSvc, loadLobby);
                MethodInfo mHandshakeOk = _mHandshakeSucceeded;

                int reconnectedCount = 0;
                for (int i = 0; i < botSaves.Count; i++)
                {
                    SerializablePlayer sp = botSaves[i];
                    if (sp == null) continue;
                    ulong botNetId = sp.NetId;
                    int slotIndex = HybridRoomRoster.GetBotSlotNumber(botNetId);
                    if (slotIndex <= 0) slotIndex = i + 1;

                    CharacterModel charModel = null;
                    try
                    {
                        if (sp.CharacterId != null)
                        {
                            charModel = ModelDb.GetById<CharacterModel>(sp.CharacterId);
                        }
                    }
                    catch { }

                    HybridRoomRoster.RegisterVirtualBot(botNetId, slotIndex, charModel, hostSvc, true);

                    if (mHandshakeOk != null)
                    {
                        try
                        {
                            RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(hostSvc, botNetId);
                            mHandshakeOk.Invoke(hostSvc, new object[] { botNetId, hostSvc.LocalVersion });
                        }
                        catch (Exception exHs)
                        {
                            HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] LoadLobby HandshakeSucceeded error bot=" + botNetId + ": " + exHs.Message);
                        }
                    }

                    // Ensure OnConnectedToClientAsHost ran if HandshakeSucceeded didn't already add bot to connecting/players.
                    try
                    {
                        bool alreadyKnown = false;
                        if (loadLobby.Players != null)
                        {
                            for (int pi = 0; pi < loadLobby.Players.Count; pi++)
                            {
                                if (loadLobby.Players[pi].id == botNetId) { alreadyKnown = true; break; }
                            }
                        }
                        if (!alreadyKnown)
                        {
                            IList connList = _loadLobbyConnectingField != null ? (_loadLobbyConnectingField.GetValue(loadLobby) as IList) : null;
                            if (connList != null)
                            {
                                for (int ci = 0; ci < connList.Count; ci++)
                                {
                                    object cp = connList[ci];
                                    if (cp == null) continue;
                                    FieldInfo fId = GetCachedField(cp.GetType(), "id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                    if (fId != null && fId.GetValue(cp) is ulong && (ulong)fId.GetValue(cp) == botNetId)
                                    {
                                        alreadyKnown = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (!alreadyKnown && _mLoadLobbyOnConn != null)
                        {
                            _mLoadLobbyOnConn.Invoke(loadLobby, new object[] { botNetId });
                        }
                    }
                    catch (Exception exConn)
                    {
                        HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] LoadLobby OnConnectedToClientAsHost warning: " + exConn.Message);
                    }

                    ClientLoadJoinRequestMessage joinReq = new ClientLoadJoinRequestMessage();
                    if (HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, botNetId, joinReq, "HybridLoadJoinReq"))
                    {
                        reconnectedCount++;
                    }
                }

                Control oldBanner = screen.GetNodeOrNull<Control>(HybridLoadWarningName);
                if (oldBanner != null && GodotObject.IsInstanceValid(oldBanner))
                {
                    oldBanner.QueueFree();
                }

                PanelContainer banner = new PanelContainer();
                banner.Name = HybridLoadWarningName;
                banner.Position = new Vector2(24f, 24f);
                banner.CustomMinimumSize = new Vector2(460f, 0f);

                Label lbl = new Label();
                lbl.Text = string.Format("[AiTeammate] 已自动重连 {0} 名 AI 队友（等待真人玩家确认继续）", reconnectedCount);
                lbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
                banner.AddChild(lbl);
                screen.AddChild(banner);

                HybridRoomRoster.LogBridgeInfo(string.Format(
                    "[AiTeammate][Hybrid] LoadRunLobby auto-reconnected {0} virtual AI bot(s).",
                    reconnectedCount));
            }
            catch (Exception ex)
            {
                HybridRoomRoster.LogBridgeInfo("[AiTeammate][Hybrid] TryReconnectVirtualBotsInLoadLobby error: " + ex);
            }
        }
    }

    /// <summary>
    /// Directive v1.2.0-M2.1 (Task 5): Automated black-screen / barrier stall diagnostic watchdog.
    /// Polls every 0.5s, triggers when any barrier stalls >= 3.0s (or ScopeDepth leak >= 2.0s),
    /// throttles logs to once per 5.0s, and is pure C# 5 unit-testable without Godot runtime.
    /// </summary>
    public static class HybridBlackScreenDiagWatchdog
    {
        public sealed class BarrierDiagSnapshot
        {
            public int ActIndex;
            public int TotalFloor;
            public string CurrentRoomName;
            public bool IsChangingRooms;
            public bool IsInCombat;
            public ulong LocalNetId;
            public ulong HostNetId;
            public int ScopeDepth;
            public string LeakedActionType;

            public bool CombatSyncPending;
            public bool RestSiteExitPending;
            public bool ActChangeHumanReadyBotMissing;

            public string StuckSynchronizerName;
            public List<ulong> ReadyNetIds = new List<ulong>();
            public List<ulong> MissingNetIds = new List<ulong>();

            public int PumpPendingCount;
            public int LocBufPendingCount;
            public string ActionQueueHead;
            public string PendingChoicesSummary;
            public List<string> RecentHostToBot = new List<string>();
            public List<string> RecentBotToHost = new List<string>();
            public List<string> RecentExceptions = new List<string>();
        }

        private static readonly FieldInfo _combatTcsField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncCompletionSource");
        private static readonly FieldInfo _combatSyncDataField = AccessTools.Field(typeof(CombatStateSynchronizer), "_syncData");
        private static readonly FieldInfo _restSitesField = AccessTools.Field(typeof(RestSiteSynchronizer), "_restSites");
        private static readonly FieldInfo _actReadyField = AccessTools.Field(typeof(ActChangeSynchronizer), "_readyPlayers");
        private static readonly FieldInfo _locBufWaitingField = AccessTools.Field(typeof(RunLocationTargetedMessageBuffer), "_messagesWaitingOnLocationChange");
        private static readonly FieldInfo _choiceIdsField = AccessTools.Field(typeof(PlayerChoiceSynchronizer), "_choiceIds");

        public static void ClassifyCombatSyncPlayers(
            IList<ulong> allPlayerNetIds,
            ICollection<ulong> syncedKeys,
            out List<ulong> readyNetIds,
            out List<ulong> missingNetIds)
        {
            readyNetIds = new List<ulong>();
            missingNetIds = new List<ulong>();
            if (allPlayerNetIds == null) return;
            for (int i = 0; i < allPlayerNetIds.Count; i++)
            {
                ulong id = allPlayerNetIds[i];
                if (syncedKeys != null && syncedKeys.Contains(id))
                {
                    if (!readyNetIds.Contains(id)) readyNetIds.Add(id);
                }
                else
                {
                    if (!missingNetIds.Contains(id)) missingNetIds.Add(id);
                }
            }
        }

        private static double _lastCheckAt = -1.0;
        private static double _lastDiagLogAt = -999.0;
        private static double _combatSyncSince = -1.0;
        private static double _changingRoomsSince = -1.0;
        private static double _restSiteSince = -1.0;
        private static double _actChangeSince = -1.0;
        private static double _scopeLeakSince = -1.0;

        public static void Reset()
        {
            _lastCheckAt = -1.0;
            _lastDiagLogAt = -999.0;
            _combatSyncSince = -1.0;
            _changingRoomsSince = -1.0;
            _restSiteSince = -1.0;
            _actChangeSince = -1.0;
            _scopeLeakSince = -1.0;
        }

        private static double UpdateStallTimer(bool active, ref double since, double nowSec)
        {
            if (!active)
            {
                since = -1.0;
                return 0.0;
            }
            if (since < 0.0) since = nowSec;
            return nowSec - since;
        }

        public static string EvaluateAndBuildDiagnostic(BarrierDiagSnapshot snap, double nowSec)
        {
            if (snap == null) return null;

            double combatDur = UpdateStallTimer(snap.CombatSyncPending, ref _combatSyncSince, nowSec);
            double changingDur = UpdateStallTimer(snap.IsChangingRooms, ref _changingRoomsSince, nowSec);
            double restDur = UpdateStallTimer(snap.RestSiteExitPending && snap.IsChangingRooms, ref _restSiteSince, nowSec);
            double actDur = UpdateStallTimer(snap.ActChangeHumanReadyBotMissing, ref _actChangeSince, nowSec);
            bool scopeLeakActive = snap.ScopeDepth > 0 && (!snap.IsInCombat || snap.IsChangingRooms);
            double scopeDur = UpdateStallTimer(scopeLeakActive, ref _scopeLeakSince, nowSec);

            List<string> triggers = new List<string>();
            if (combatDur >= 3.0) triggers.Add("CombatStateSync(" + combatDur.ToString("F1") + "s)");
            if (changingDur >= 3.0) triggers.Add("IsChangingRooms(" + changingDur.ToString("F1") + "s)");
            if (restDur >= 3.0) triggers.Add("RestSiteExit(" + restDur.ToString("F1") + "s)");
            if (actDur >= 3.0) triggers.Add("ActChange(" + actDur.ToString("F1") + "s)");
            if (scopeDur >= 2.0) triggers.Add("ScopeDepthLeak(" + scopeDur.ToString("F1") + "s,action=" + (snap.LeakedActionType ?? "unknown") + ")");

            if (triggers.Count == 0) return null;
            if ((nowSec - _lastDiagLogAt) < 5.0) return null;
            _lastDiagLogAt = nowSec;

            string readyStr = snap.ReadyNetIds != null && snap.ReadyNetIds.Count > 0 ? string.Join(",", snap.ReadyNetIds.ToArray()) : "none";
            string missingStr = snap.MissingNetIds != null && snap.MissingNetIds.Count > 0 ? string.Join(",", snap.MissingNetIds.ToArray()) : "none";
            string h2bStr = snap.RecentHostToBot != null && snap.RecentHostToBot.Count > 0 ? string.Join(" | ", snap.RecentHostToBot.ToArray()) : "none";
            string b2hStr = snap.RecentBotToHost != null && snap.RecentBotToHost.Count > 0 ? string.Join(" | ", snap.RecentBotToHost.ToArray()) : "none";
            string exStr = snap.RecentExceptions != null && snap.RecentExceptions.Count > 0 ? string.Join(" | ", snap.RecentExceptions.ToArray()) : "none";

            return string.Format(
                "[AiTeammate][HybridBlackScreenDiag] triggers=[{0}] act={1} floor={2} room={3} changing={4} localNetId={5} hostNetId={6} scopeDepth={7} sync={8} ready=[{9}] missing=[{10}] pumpPending={11} locBufPending={12} actionQueueHead={13} pendingChoices={14} recentH2B=[{15}] recentB2H=[{16}] recentErr=[{17}]",
                string.Join(",", triggers.ToArray()),
                snap.ActIndex,
                snap.TotalFloor,
                snap.CurrentRoomName ?? "null",
                snap.IsChangingRooms,
                snap.LocalNetId,
                snap.HostNetId,
                snap.ScopeDepth,
                snap.StuckSynchronizerName ?? "unknown",
                readyStr,
                missingStr,
                snap.PumpPendingCount,
                snap.LocBufPendingCount,
                snap.ActionQueueHead ?? "none",
                snap.PendingChoicesSummary ?? "none",
                h2bStr,
                b2hStr,
                exStr);
        }

        public static void TickCheck(double nowSec)
        {
            try
            {
                if (_lastCheckAt >= 0.0 && (nowSec - _lastCheckAt) < 0.5) return;
                _lastCheckAt = nowSec;
                if (!LocalDuoHost.IsGodotNativeLoaded() || RunManager.Instance == null) return;
                if (!HybridRoomRoster.HasHybridRealMultiplayerBots()) return;

                BarrierDiagSnapshot snap = CaptureLiveSnapshot();
                string diag = EvaluateAndBuildDiagnostic(snap, nowSec);
                if (!string.IsNullOrEmpty(diag))
                {
                    HybridRoomRoster.LogBridgeInfo(diag);
                }
            }
            catch { }
        }

        private static BarrierDiagSnapshot CaptureLiveSnapshot()
        {
            BarrierDiagSnapshot snap = new BarrierDiagSnapshot();
            RunManager rm = RunManager.Instance;
            RunState rs = rm != null ? rm.DebugOnlyGetState() : null;
            NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();

            snap.ActIndex = rs != null ? rs.CurrentActIndex : -1;
            snap.TotalFloor = rs != null ? rs.TotalFloor : -1;
            try
            {
                object curRoom = rs != null ? (object)rs.CurrentRoom : null;
                snap.CurrentRoomName = curRoom != null ? curRoom.GetType().Name : "null";
            }
            catch { snap.CurrentRoomName = "err"; }
            try { snap.IsChangingRooms = rm != null && rm.IsChangingRooms; } catch { }
            try { snap.IsInCombat = TurnCoordinator.IsInCombat(); } catch { }
            snap.LocalNetId = LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0UL;
            snap.HostNetId = (hostSvc != null) ? hostSvc.NetId : 0UL;
            snap.ScopeDepth = TurnCoordinator.P2ActionSenderScopeDepth;
            if (TurnCoordinator.CurrentExecutingActionInstance != null)
            {
                snap.LeakedActionType = TurnCoordinator.CurrentExecutingActionInstance.GetType().Name;
            }

            // 1. CombatStateSynchronizer
            CombatStateSynchronizer css = rm != null ? rm.CombatStateSynchronizer : null;
            if (css != null && _combatTcsField != null)
            {
                TaskCompletionSource tcs = _combatTcsField.GetValue(css) as TaskCompletionSource;
                if (tcs != null && !tcs.Task.IsCompleted)
                {
                    snap.CombatSyncPending = true;
                    snap.StuckSynchronizerName = "CombatStateSynchronizer";
                    IDictionary syncData = _combatSyncDataField != null ? (_combatSyncDataField.GetValue(css) as IDictionary) : null;
                    if (rs != null && rs.Players != null)
                    {
                        var allIds = new List<ulong>(rs.Players.Count);
                        for (int i = 0; i < rs.Players.Count; i++)
                        {
                            if (rs.Players[i] != null) allIds.Add(rs.Players[i].NetId);
                        }
                        var syncedSet = new HashSet<ulong>();
                        if (syncData != null)
                        {
                            foreach (object k in syncData.Keys)
                            {
                                if (k is ulong) syncedSet.Add((ulong)k);
                            }
                        }
                        List<ulong> readyIds;
                        List<ulong> missingIds;
                        ClassifyCombatSyncPlayers(allIds, syncedSet, out readyIds, out missingIds);
                        snap.ReadyNetIds = readyIds;
                        snap.MissingNetIds = missingIds;
                    }
                }
            }

            // 2. RestSiteSynchronizer
            RestSiteSynchronizer rss = rm != null ? rm.RestSiteSynchronizer : null;
            if (rss != null && _restSitesField != null && rs != null && rs.Players != null)
            {
                IList restList = _restSitesField.GetValue(rss) as IList;
                if (restList != null)
                {
                    for (int i = 0; i < rs.Players.Count && i < restList.Count; i++)
                    {
                        Player p = rs.Players[i];
                        object prs = restList[i];
                        if (p == null || prs == null) continue;
                        FieldInfo fTcs = HybridMultiplayerHostBridge.GetCachedField(prs.GetType(), "completionTaskSource", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        TaskCompletionSource tcs = fTcs != null ? (fTcs.GetValue(prs) as TaskCompletionSource) : null;
                        if (tcs != null && !tcs.Task.IsCompleted)
                        {
                            snap.RestSiteExitPending = true;
                            if (string.IsNullOrEmpty(snap.StuckSynchronizerName)) snap.StuckSynchronizerName = "RestSiteSynchronizer";
                            if (!snap.MissingNetIds.Contains(p.NetId)) snap.MissingNetIds.Add(p.NetId);
                        }
                        else if (tcs != null && tcs.Task.IsCompleted)
                        {
                            if (!snap.ReadyNetIds.Contains(p.NetId)) snap.ReadyNetIds.Add(p.NetId);
                        }
                    }
                }
            }

            // 3. ActChangeSynchronizer
            ActChangeSynchronizer acs = rm != null ? rm.ActChangeSynchronizer : null;
            if (acs != null && acs.IsWaitingForOtherPlayers() && _actReadyField != null && rs != null && rs.Players != null)
            {
                IList readyList = _actReadyField.GetValue(acs) as IList;
                if (readyList != null)
                {
                    bool humanReady = false;
                    bool botMissing = false;
                    for (int i = 0; i < rs.Players.Count; i++)
                    {
                        Player p = rs.Players[i];
                        if (p == null) continue;
                        int slot = rs.GetPlayerSlotIndex(p);
                        bool r = (slot >= 0 && slot < readyList.Count && readyList[slot] is bool) ? (bool)readyList[slot] : false;
                        bool isBot = HybridRoomRoster.IsVirtualBotReservedRange(p.NetId) || HybridRoomRoster.IsRegisteredVirtualBot(p.NetId);
                        if (!isBot && r) humanReady = true;
                        if (isBot && !r) botMissing = true;
                    }
                    if (humanReady && botMissing)
                    {
                        snap.ActChangeHumanReadyBotMissing = true;
                        if (string.IsNullOrEmpty(snap.StuckSynchronizerName)) snap.StuckSynchronizerName = "ActChangeSynchronizer";
                    }
                }
            }

            snap.PumpPendingCount = HybridVirtualPeerPump.PendingCount;
            try
            {
                if (rm != null && rm.RunLocationTargetedBuffer != null && _locBufWaitingField != null)
                {
                    IList waitList = _locBufWaitingField.GetValue(rm.RunLocationTargetedBuffer) as IList;
                    if (waitList != null) snap.LocBufPendingCount = waitList.Count;
                }
            }
            catch { }
            try
            {
                if (rm != null && rm.ActionExecutor != null && rm.ActionExecutor.CurrentlyRunningAction != null)
                {
                    snap.ActionQueueHead = rm.ActionExecutor.CurrentlyRunningAction.GetType().Name;
                }
                else
                {
                    snap.ActionQueueHead = "none";
                }
            }
            catch { snap.ActionQueueHead = "none"; }
            try
            {
                if (rm != null && rm.PlayerChoiceSynchronizer != null && _choiceIdsField != null && rs != null && rs.Players != null)
                {
                    IList cids = _choiceIdsField.GetValue(rm.PlayerChoiceSynchronizer) as IList;
                    if (cids != null && cids.Count > 0)
                    {
                        List<string> parts = new List<string>();
                        for (int i = 0; i < rs.Players.Count && i < cids.Count; i++)
                        {
                            if (rs.Players[i] != null) parts.Add(rs.Players[i].NetId + ":" + cids[i]);
                        }
                        snap.PendingChoicesSummary = parts.Count > 0 ? string.Join(",", parts.ToArray()) : "none";
                    }
                }
            }
            catch { snap.PendingChoicesSummary = "none"; }
            snap.RecentHostToBot = HybridVirtualPeerPump.SnapshotRecentHostToBot();
            snap.RecentBotToHost = HybridVirtualPeerPump.SnapshotRecentBotToHost();
            snap.RecentExceptions = HybridVirtualPeerPump.SnapshotRecentExceptions();
            return snap;
        }
    }

    public static class HybridActionResumeAfterChoicePatch
    {
        private static readonly object _resumeLock = new object();
        private static readonly HashSet<uint> _inFlightResumeActionIds = new HashSet<uint>();

        public static bool WaitForResumePrefix(GameAction __instance)
        {
            if (ObserverMode.IsObserverOnlyActive()) return true;
            if (__instance == null || !__instance.Id.HasValue) return true;
            return WaitForResumeCore(__instance.OwnerId, __instance.Id.Value, __instance.GetType().Name);
        }

        public static bool WaitForResumeCore(ulong ownerId, uint actionId, string actionTypeName)
        {
            if (ObserverMode.IsObserverOnlyActive()) return true;
            if (!HybridRoomRoster.IsHybridRealMultiplayerBot(ownerId)) return true;

            bool shouldSend = false;
            lock (_resumeLock)
            {
                shouldSend = _inFlightResumeActionIds.Add(actionId);
            }
            if (shouldSend)
            {
                HybridVirtualPeerPump.EnqueueBotMessageToHost(
                    null,
                    ownerId,
                    new RequestResumeActionAfterPlayerChoiceMessage
                    {
                        actionId = actionId,
                        location = HybridVirtualPeerPump.GetSafeCurrentRunLocation()
                    },
                    "HybridResumeAfterChoice");
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][HybridChoiceWire] Sent RequestResumeActionAfterPlayerChoice bot=P{0} actionId={1} type={2}",
                    ownerId, actionId, actionTypeName ?? "GameAction"));
            }
            return true;
        }

        public static void ResumeAfterChoicePostfix([HarmonyArgument(0)] uint actionId)
        {
            lock (_resumeLock)
            {
                _inFlightResumeActionIds.Remove(actionId);
            }
        }

        public static void Clear()
        {
            lock (_resumeLock)
            {
                _inFlightResumeActionIds.Clear();
            }
        }

        public static int InFlightCountForTests
        {
            get
            {
                lock (_resumeLock)
                {
                    return _inFlightResumeActionIds.Count;
                }
            }
        }
    }
}
