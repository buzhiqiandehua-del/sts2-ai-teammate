using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.209: Multi-AI Squad Manager supporting 2P / 3P / 4P local games
    /// (Host NetId=1, AI teammates NetId=2..partySize) with serialized bot turn
    /// execution and strict zero-intrusion in remote ObserverMode.
    /// </summary>
    public static class LocalSquadManager5_209
    {
        public const int MinSquadSize = 2;
        public const int MaxSquadSize = 4;

        private static int _configuredSquadSize = 2;
        private static ulong _activeCombatBotNetId = 0UL;
        private static ulong _lastActedBotNetId = 0UL;
        // #5.213: the serialized pipeline used to survive turn/combat boundaries. When a
        // previous battle ended with Bot 4 active, the NEXT battle's first EndTurn also came
        // from Bot 4. Bound the cursor to (combat generation, round) and rewind to Bot 2.
        private static int _activeCombatRound = -1;
        private static int _activeCombatGeneration = -1;

        public struct BotTurnSnapshot
        {
            public ulong NetId;
            public bool IsAlive;
            public bool IsReadyToEndTurn;
        }

        public static int ConfiguredSquadSize
        {
            get { return _configuredSquadSize; }
            set { _configuredSquadSize = ClampSquadSize(value); }
        }

        public static int ClampSquadSize(int size)
        {
            if (size < MinSquadSize) return MinSquadSize;
            if (size > MaxSquadSize) return MaxSquadSize;
            return size;
        }

        public static int CycleConfiguredSquadSize()
        {
            _configuredSquadSize = (_configuredSquadSize >= MaxSquadSize) ? MinSquadSize : (_configuredSquadSize + 1);
            return _configuredSquadSize;
        }

        public static int ResolveSquadSize()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_PARTY_SIZE");
                int parsed;
                if (!string.IsNullOrEmpty(env) && int.TryParse(env.Trim(), out parsed))
                {
                    return ClampSquadSize(parsed);
                }
            }
            catch { }
            return ClampSquadSize(_configuredSquadSize);
        }

        public static int ResolveActivePartySize()
        {
            try
            {
                if (RunManager.Instance != null)
                {
                    RunState rs = RunManager.Instance.DebugOnlyGetState();
                    if (rs != null && rs.Players != null && rs.Players.Count >= MinSquadSize)
                    {
                        return ClampSquadSize(rs.Players.Count);
                    }
                }
            }
            catch { }
            return ResolveSquadSize();
        }

        public static ulong[] GetBotNetIds(int squadSize)
        {
            int sz = ClampSquadSize(squadSize);
            ulong[] ids = new ulong[sz - 1];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = (ulong)(i + 2);
            }
            return ids;
        }

        public static bool IsLoopbackManagedBotNetId(ulong netId, int squadSize)
        {
            int sz = ClampSquadSize(squadSize);
            return netId >= 2UL && netId <= (ulong)sz;
        }

        public static bool IsManagedBotNetId(ulong netId, int squadSize, bool isLocalDuoHostActive, bool isObserverActive)
        {
            if (isObserverActive || !isLocalDuoHostActive) return false;
            return IsLoopbackManagedBotNetId(netId, squadSize);
        }

        public static bool IsAiBotNetId(ulong netId)
        {
            return HybridRoomRoster.IsHostManagedBot(netId);
        }

        public static bool IsAiBot(Player p)
        {
            return p != null && IsAiBotNetId(p.NetId);
        }

        public static bool IsMultiAiSquad()
        {
            if (ObserverMode.IsObserverOnlyActive()) return false;
            if (LocalDuoHost.IsLocalDuoHostActive) return ResolveActivePartySize() >= 3;
            return HybridRoomRoster.GetRegisteredBotCount() >= 2 && HybridRoomRoster.HasHybridRealMultiplayerBots();
        }

        public static void RecordCombatBotActed(ulong botNetId)
        {
            if (IsAiBotNetId(botNetId)) _lastActedBotNetId = botNetId;
        }

        public static ulong ActiveCombatBotNetId
        {
            get { return _activeCombatBotNetId; }
            set { _activeCombatBotNetId = value; }
        }

        public static void ResetCombatTurnPipeline()
        {
            _activeCombatBotNetId = 0UL;
            _lastActedBotNetId = 0UL;
            _activeCombatRound = -1;
            _activeCombatGeneration = -1;
            CoopPhaseScheduler5_232.ResetAll();
            CoopIntentBlackboard5_320.ResetAll();
        }

        /// <summary>
        /// #5.213: called from SetupPlayerTurnPostfix so every new round starts at the lowest
        /// living bot again, regardless of which bot happened to be active when the last round
        /// ended (a stale cursor was the reason Bot 4 could overtake Bot 2).
        /// </summary>
        public static void ResetCombatTurnPipelineForNewRound(int round)
        {
            if (_activeCombatRound != round || _activeCombatGeneration != TurnCoordinator.CombatGeneration)
            {
                _activeCombatBotNetId = 0UL;
                _lastActedBotNetId = 0UL;
                _activeCombatRound = round;
                _activeCombatGeneration = TurnCoordinator.CombatGeneration;
            }
            CoopPhaseScheduler5_232.ResetForNewRound(round);
            CoopIntentBlackboard5_320.ResetForNewRound(round, TurnCoordinator.CombatGeneration);
        }

        /// <summary>
        /// #5.215 Task 4: Round-Robin bot turn selector for rendered 3P/4P play:
        /// picks the next living non-ready bot with NetId > lastActedBotId, wrapping
        /// around to the lowest living non-ready bot (e.g. P2 -> P3 -> P4 -> P2).
        /// </summary>
        public static ulong PickNextActiveBotRoundRobin(IList<BotTurnSnapshot> bots, ulong lastActedBotId)
        {
            if (bots == null || bots.Count == 0) return 0UL;
            ulong nextGreater = 0UL;
            ulong lowest = 0UL;
            for (int i = 0; i < bots.Count; i++)
            {
                if (!bots[i].IsAlive || bots[i].IsReadyToEndTurn) continue;
                ulong nid = bots[i].NetId;
                if (lowest == 0UL || nid < lowest) lowest = nid;
                if (nid > lastActedBotId && (nextGreater == 0UL || nid < nextGreater))
                {
                    nextGreater = nid;
                }
            }
            return nextGreater != 0UL ? nextGreater : lowest;
        }

        /// <summary>
        /// Serialized bot turn selector: keeps currentActiveBotId until it finishes
        /// (or dies), then advances strictly in BotNetIds order (2 -> 3 -> 4).
        /// Returns 0 when all bots are dead or ready to end turn.
        /// </summary>
        public static ulong PickNextActiveBot(IList<BotTurnSnapshot> bots, ulong currentActiveBotId)
        {
            if (bots == null || bots.Count == 0) return 0UL;
            if (currentActiveBotId != 0UL)
            {
                for (int i = 0; i < bots.Count; i++)
                {
                    if (bots[i].NetId == currentActiveBotId && bots[i].IsAlive && !bots[i].IsReadyToEndTurn)
                    {
                        return currentActiveBotId;
                    }
                }
            }
            ulong best = 0UL;
            for (int i = 0; i < bots.Count; i++)
            {
                if (!bots[i].IsAlive || bots[i].IsReadyToEndTurn) continue;
                if (best == 0UL || bots[i].NetId < best)
                {
                    best = bots[i].NetId;
                }
            }
            return best;
        }

        /// <summary>
        /// v1.3.0: Strict deterministic slot selector for headless mode.
        /// Always selects the living, non-ready player with the lowest NetId (P1 -> P2 -> P3 -> P4)
        /// so multi-process CPU jitter never swaps play order across slots.
        /// </summary>
        public static ulong PickNextHeadlessSlot(IList<BotTurnSnapshot> slots)
        {
            if (slots == null || slots.Count == 0) return 0UL;
            ulong best = 0UL;
            for (int i = 0; i < slots.Count; i++)
            {
                if (!slots[i].IsAlive || slots[i].IsReadyToEndTurn) continue;
                ulong nid = slots[i].NetId;
                if (nid == 0UL) continue;
                if (best == 0UL || nid < best)
                {
                    best = nid;
                }
            }
            return best;
        }

        public static bool IsHeadlessLegacyOrderEnabled()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_HEADLESS_LEGACY_ORDER");
                return !string.IsNullOrEmpty(env) && env.Trim() == "1";
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] read AITEAMMATE_HEADLESS_LEGACY_ORDER failed: " + ex.Message);
                return false;
            }
        }

        public static CoopPhaseScheduler5_232.CoopScheduleDecision LastPhaseDecision { get; set; }

        public static Player PickNextActiveCombatBot(CombatState cs, CombatManager cm)
        {
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cm == null || cs.Players == null || cs.Players.Count < 2) return null;
            if (!HybridRoomRoster.HasAnyManagedAiBot()) return null;

            // Defensive backstop: even if SetupPlayerTurnPostfix was skipped, never carry a bot
            // cursor across a round or combat boundary.
            ResetCombatTurnPipelineForNewRound(cs.RoundNumber);

            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                if (IsHeadlessLegacyOrderEnabled())
                {
                    var botSnaps = new List<BotTurnSnapshot>();
                    for (int i = 0; i < cs.Players.Count; i++)
                    {
                        Player bp = cs.Players[i];
                        if (bp == null || !IsAiBot(bp)) continue;
                        bool alive = bp.Creature != null && bp.Creature.IsAlive && bp.Creature.CurrentHp > 0;
                        bool ready = true;
                        try { ready = cm.IsPlayerReadyToEndTurn(bp); }
                        catch (Exception ex)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] IsPlayerReadyToEndTurn failed: " + ex.Message);
                            ready = true;
                        }
                        botSnaps.Add(new BotTurnSnapshot
                        {
                            NetId = bp.NetId,
                            IsAlive = alive,
                            IsReadyToEndTurn = ready
                        });
                    }
                    ulong detBotId = PickNextHeadlessSlot(botSnaps);
                    LastPhaseDecision = new CoopPhaseScheduler5_232.CoopScheduleDecision
                    {
                        ChosenNetId = detBotId,
                        Phase = detBotId != 0UL ? CoopPhaseScheduler5_232.CoopTurnPhase.DamageOrBlock : CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn,
                        ShouldDeferEndTurn = false,
                        Reason = "headless_sequential"
                    };
                    if (detBotId != _activeCombatBotNetId)
                    {
                        BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] bot-turn-pipeline round={0} owner=P{1} previous={2} mode=legacy",
                            cs.RoundNumber, detBotId, _activeCombatBotNetId));
                    }
                    _activeCombatBotNetId = detBotId;
                    if (detBotId == 0UL) return null;
                    for (int i = 0; i < cs.Players.Count; i++)
                    {
                        if (cs.Players[i] != null && cs.Players[i].NetId == detBotId) return cs.Players[i];
                    }
                    return null;
                }

                var detDecision = CoopPhaseScheduler5_232.PickNextCombatBot(cs, cm, _activeCombatBotNetId, _lastActedBotNetId, 0L, true);
                LastPhaseDecision = detDecision;
                if (detDecision.ShouldDeferEndTurn)
                {
                    return null;
                }
                ulong nextDetId = detDecision.ChosenNetId;
                if (nextDetId != _activeCombatBotNetId)
                {
                    BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] bot-turn-pipeline round={0} owner=P{1} previous={2} mode=det_phase",
                        cs.RoundNumber, nextDetId, _activeCombatBotNetId));
                }
                _activeCombatBotNetId = nextDetId;
                if (nextDetId == 0UL) return null;
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    if (cs.Players[i] != null && cs.Players[i].NetId == nextDetId) return cs.Players[i];
                }
                return null;
            }

            // Directive #5.232: unified phase-aware cooperative scheduler for rendered mode.
            long nowMs = (long)Godot.Time.GetTicksMsec();
            var decision = CoopPhaseScheduler5_232.PickNextCombatBot(cs, cm, _activeCombatBotNetId, _lastActedBotNetId, nowMs);
            LastPhaseDecision = decision;
            if (decision.ShouldDeferEndTurn)
            {
                return null;
            }
            ulong nextId = decision.ChosenNetId;
            if (nextId != _activeCombatBotNetId)
            {
                Godot.GD.Print(string.Format("[AiTeammate][Coord] bot-turn-pipeline round={0} owner=P{1} previous={2}",
                    cs.RoundNumber, nextId == 0UL ? 0UL : nextId, _activeCombatBotNetId == 0UL ? 0UL : _activeCombatBotNetId));
            }
            _activeCombatBotNetId = nextId;
            if (nextId == 0UL) return null;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                if (cs.Players[i] != null && cs.Players[i].NetId == nextId) return cs.Players[i];
            }
            return null;
        }

        private static List<Player> FilterManagedBotPlayers(IReadOnlyList<Player> players)
        {
            var list = new List<Player>();
            if (players == null) return list;
            if (ObserverMode.IsObserverOnlyActive() || !HybridRoomRoster.HasAnyManagedAiBot()) return list;
            for (int i = 0; i < players.Count; i++)
            {
                Player p = players[i];
                if (p != null && IsAiBotNetId(p.NetId)) list.Add(p);
            }
            return list;
        }

        public static List<Player> GetManagedBotPlayers(IRunState rs)
        {
            return FilterManagedBotPlayers(rs != null ? rs.Players : null);
        }

        public static List<Player> GetManagedBotPlayers(CombatState cs)
        {
            return FilterManagedBotPlayers(cs != null ? cs.Players : null);
        }

        /// <summary>
        /// M2 Module 3 / v1.5.0-Mobile-Phase1: Zero-allocation overload that populates a reusable list
        /// with all living human players in combat (!IsAiBot).
        /// </summary>
        public static List<Player> FillLivingHumanPlayers(CombatState cs, List<Player> target)
        {
            if (target == null)
            {
                target = new List<Player>();
            }
            else
            {
                target.Clear();
            }
            if (cs == null || cs.Players == null) return target;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player p = cs.Players[i];
                if (p != null && !IsAiBot(p) && p.Creature != null && p.Creature.IsAlive && p.Creature.CurrentHp > 0)
                {
                    target.Add(p);
                }
            }
            return target;
        }

        /// <summary>
        /// M2 Module 3: Returns all living human players in combat (!IsAiBot),
        /// used across multi-human co-op gates so remote humans are treated first-class alongside Host P1.
        /// </summary>
        public static List<Player> GetLivingHumanPlayers(CombatState cs)
        {
            return FillLivingHumanPlayers(cs, new List<Player>());
        }

        /// <summary>
        /// M2 Module 3: Returns all human players in the current run state (!IsAiBot).
        /// </summary>
        public static List<Player> GetHumanPlayers(IRunState rs)
        {
            var list = new List<Player>();
            if (rs == null || rs.Players == null) return list;
            for (int i = 0; i < rs.Players.Count; i++)
            {
                Player p = rs.Players[i];
                if (p != null && !IsAiBot(p))
                {
                    list.Add(p);
                }
            }
            return list;
        }

        private static readonly object _charRngLock = new object();
        private static readonly Random _charRng = new Random();

        public static List<CharacterModel> PickDistinctCharacters(IReadOnlyList<CharacterModel> allChars, CharacterModel hostChar, int botCount, CharacterModel pinnedFirstBot)
        {
            var pinned = new List<CharacterModel>();
            if (pinnedFirstBot != null) pinned.Add(pinnedFirstBot);
            return PickDistinctCharacters(allChars, hostChar, botCount, pinned, null);
        }

        public static List<CharacterModel> PickDistinctCharacters(
            IReadOnlyList<CharacterModel> allChars,
            CharacterModel hostChar,
            int botCount,
            IList<CharacterModel> pinnedBots,
            Random rngOverride)
        {
            var result = new List<CharacterModel>();
            if (allChars == null || allChars.Count == 0 || botCount <= 0) return result;

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (hostChar != null && hostChar.Id != null) used.Add(hostChar.Id.Entry ?? "");

            if (pinnedBots != null)
            {
                int pinLimit = Math.Min(botCount, pinnedBots.Count);
                for (int i = 0; i < pinLimit; i++)
                {
                    CharacterModel pb = pinnedBots[i];
                    if (pb != null && pb.Id != null)
                    {
                        used.Add(pb.Id.Entry ?? "");
                    }
                }
            }

            var remaining = new List<CharacterModel>();
            for (int i = 0; i < allChars.Count; i++)
            {
                CharacterModel c = allChars[i];
                if (c == null || c.Id == null) continue;
                bool isPlayable = false;
                try { isPlayable = c.IsPlayable; }
                catch { isPlayable = false; }
                if (!isPlayable) continue;
                string entry = c.Id.Entry ?? "";
                if (entry.Length == 0) continue;
                if (!used.Contains(entry)) remaining.Add(c);
            }
            if (rngOverride != null)
            {
                for (int i = remaining.Count - 1; i > 0; i--)
                {
                    int j = rngOverride.Next(i + 1);
                    CharacterModel tmp = remaining[i];
                    remaining[i] = remaining[j];
                    remaining[j] = tmp;
                }
            }
            else
            {
                lock (_charRngLock)
                {
                    for (int i = remaining.Count - 1; i > 0; i--)
                    {
                        int j = _charRng.Next(i + 1);
                        CharacterModel tmp = remaining[i];
                        remaining[i] = remaining[j];
                        remaining[j] = tmp;
                    }
                }
            }

            int remIdx = 0;
            for (int slot = 0; slot < botCount; slot++)
            {
                CharacterModel pinned = (pinnedBots != null && slot < pinnedBots.Count) ? pinnedBots[slot] : null;
                CharacterModel picked = null;
                if (pinned != null)
                {
                    picked = pinned;
                }
                else if (remIdx < remaining.Count)
                {
                    picked = remaining[remIdx++];
                }
                else
                {
                    picked = allChars[slot % allChars.Count];
                }
                result.Add(picked);
            }
            return result;
        }
    }
}
