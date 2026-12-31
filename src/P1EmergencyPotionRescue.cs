using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.274 Task 2:
    /// Emergency co-op rescue policy: when P1 has ended turn (or has 0 energy and no playable 0-cost defense)
    /// and faces lethal damage or an Elite/Boss heavy chunk, AI bots prioritize saving P1 via
    /// (1) ally survival/heal potions (GhostInAJar/LuckyTonic/BlockPotion/ShipInABottle/Fortifier/HeartOfIron/BloodPotion/Ambergris/RegenPotion), or
    /// (2) enemy finisher/weakening potions (FirePotion/PotionShapedRock/ExplosiveAmpoule or WeakPotion/BeetleJuice).
    /// Strict C# 5 compatible.
    /// </summary>
    public static class P1EmergencyPotionRescue
    {
        public const long DebounceMs = 600L;

        public sealed class PotionCandidateSnapshot
        {
            public int SlotIndex;
            public string PotionId;
            public bool TargetsAlly;
            public bool TargetsEnemy;
            public bool IsAllEnemies;
        }

        public sealed class EnemyThreatSnapshot
        {
            public int EnemyIndex;
            public string Name;
            public int EffectiveHp;
            public int IncomingDamageToP1;
            public bool HasWeak;
            public bool HasArtifact;
        }

        public sealed class RescueDecision
        {
            public bool ShouldAct;
            public int SlotIndex;
            public string PotionId;
            public bool TargetIsP1;
            public int TargetEnemyIndex;
            public string Reason;
        }

        public sealed class LiveRescuePlan
        {
            public Player Bot;
            public PotionModel Potion;
            public int SlotIndex;
            public string PotionId;
            public Creature TargetCreature;
            public string TargetLabel;
            public string Reason;
            public int P1Hp;
            public int P1MaxHp;
            public int P1Block;
            public int P1Incoming;
        }

        private static readonly object _guardLock = new object();
        private static readonly HashSet<string> _executedPotionKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> _executedUndoKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<ulong, long> _lastActionMsByBot = new Dictionary<ulong, long>();

        private static long NowMs()
        {
            return (Stopwatch.GetTimestamp() * 1000L) / Stopwatch.Frequency;
        }

        public static void ResetAll()
        {
            lock (_guardLock)
            {
                _executedPotionKeys.Clear();
                _executedUndoKeys.Clear();
                _lastActionMsByBot.Clear();
            }
        }

        public static bool CanBotExecuteRescuePotion(int combatGen, int roundNumber, ulong botNetId, long nowMs)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", combatGen, roundNumber, botNetId);
            bool bypassWallDebounce = HeadlessClimbRuntime.IsHeadlessActive;
            lock (_guardLock)
            {
                if (_executedPotionKeys.Contains(key)) return false;
                if (!bypassWallDebounce)
                {
                    long lastMs;
                    if (_lastActionMsByBot.TryGetValue(botNetId, out lastMs) && (nowMs - lastMs) < DebounceMs)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        public static void MarkRescuePotionExecuted(int combatGen, int roundNumber, ulong botNetId, long nowMs)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", combatGen, roundNumber, botNetId);
            lock (_guardLock)
            {
                _executedPotionKeys.Add(key);
                _lastActionMsByBot[botNetId] = nowMs;
            }
        }

        public static bool CanBotUndoForRescue(int combatGen, int roundNumber, ulong botNetId, long nowMs)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", combatGen, roundNumber, botNetId);
            bool bypassWallDebounce = HeadlessClimbRuntime.IsHeadlessActive;
            lock (_guardLock)
            {
                if (_executedPotionKeys.Contains(key) || _executedUndoKeys.Contains(key)) return false;
                if (!bypassWallDebounce)
                {
                    long lastMs;
                    if (_lastActionMsByBot.TryGetValue(botNetId, out lastMs) && (nowMs - lastMs) < DebounceMs)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        public static void MarkRescueUndoExecuted(int combatGen, int roundNumber, ulong botNetId, long nowMs)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", combatGen, roundNumber, botNetId);
            lock (_guardLock)
            {
                _executedUndoKeys.Add(key);
                _lastActionMsByBot[botNetId] = nowMs;
            }
        }

        // --- Pure Unit-Testable Timing & Crisis Logic ---

        public static bool CanTriggerRescueTiming(
            bool p1ReadyToEndTurn,
            int p1Energy,
            bool p1HasPlayableZeroCostDefenseCard)
        {
            if (p1ReadyToEndTurn) return true;
            return p1Energy <= 0 && !p1HasPlayableZeroCostDefenseCard;
        }

        public static bool IsP1InEmergencyCrisis(
            int p1CurrentHp,
            int p1MaxHp,
            int p1CurrentBlock,
            int p1IncomingDamage,
            bool isEliteOrBoss)
        {
            if (p1CurrentHp <= 0 || p1IncomingDamage <= 0) return false;
            int effectiveHp = p1CurrentHp + Math.Max(0, p1CurrentBlock);
            if (p1IncomingDamage >= effectiveHp) return true;

            int netHpLoss = p1IncomingDamage - Math.Max(0, p1CurrentBlock);
            if (!isEliteOrBoss || netHpLoss <= 0 || p1MaxHp <= 0) return false;

            int heavyDmgThreshold = Math.Max(18, (int)(p1MaxHp * 0.35));
            int postHp = p1CurrentHp - netHpLoss;
            int lowHpThreshold = Math.Max(15, (int)(p1MaxHp * 0.25));
            return netHpLoss >= heavyDmgThreshold && postHp <= lowHpThreshold;
        }

        public static bool ShouldAllowEmergencyRescueForTargetPure(
            bool isHeadless4P,
            bool targetIsHuman,
            int targetCurrentHp,
            int targetMaxHp,
            int targetCurrentBlock,
            int targetIncomingDamage,
            bool isEliteOrBoss,
            bool isAct3FirstOfDoubleBoss)
        {
            if (targetCurrentHp <= 0 || targetIncomingDamage <= 0) return false;
            if (!isHeadless4P && !targetIsHuman) return false;

            int effectiveHp = targetCurrentHp + Math.Max(0, targetCurrentBlock);
            bool isLethal = targetIncomingDamage >= effectiveHp;

            if (isAct3FirstOfDoubleBoss)
            {
                return isLethal;
            }

            if (isHeadless4P && !targetIsHuman)
            {
                return isLethal;
            }

            return IsP1InEmergencyCrisis(
                targetCurrentHp,
                targetMaxHp,
                targetCurrentBlock,
                targetIncomingDamage,
                isEliteOrBoss);
        }

        public static RescueDecision EvaluateRescueFromSnapshot(
            bool allowMode,
            bool p1Alive,
            bool p1ReadyToEndTurn,
            int p1Energy,
            bool p1HasPlayableZeroCostDefenseCard,
            int p1CurrentHp,
            int p1MaxHp,
            int p1CurrentBlock,
            bool p1AlreadyIntangible,
            int p1BufferStacks,
            int p1IncomingDamage,
            bool isEliteOrBoss,
            IList<PotionCandidateSnapshot> potions,
            IList<EnemyThreatSnapshot> enemies)
        {
            RescueDecision none = new RescueDecision { ShouldAct = false, SlotIndex = -1, TargetEnemyIndex = -1, Reason = "none" };
            if (!allowMode || !p1Alive) { none.Reason = "mode-or-dead"; return none; }
            if (!CanTriggerRescueTiming(p1ReadyToEndTurn, p1Energy, p1HasPlayableZeroCostDefenseCard))
            {
                none.Reason = "p1-still-acting";
                return none;
            }
            if (!IsP1InEmergencyCrisis(p1CurrentHp, p1MaxHp, p1CurrentBlock, p1IncomingDamage, isEliteOrBoss))
            {
                none.Reason = "no-crisis";
                return none;
            }
            if (potions == null || potions.Count == 0)
            {
                none.Reason = "no-potions";
                return none;
            }

            int ehp = p1CurrentHp + Math.Max(0, p1CurrentBlock);
            bool isLethal = p1IncomingDamage >= ehp;
            int deficit = Math.Max(0, p1IncomingDamage - ehp + 1);

            // Track 1: Ally survival/heal potions directly on P1
            int bestAllyRank = int.MaxValue;
            PotionCandidateSnapshot bestAllyPot = null;
            bool bestAllyBreaksLethal = false;

            for (int i = 0; i < potions.Count; i++)
            {
                PotionCandidateSnapshot p = potions[i];
                if (p == null || !p.TargetsAlly || string.IsNullOrEmpty(p.PotionId)) continue;
                string pid = LearnedValueStore.NormalizePotionKey(p.PotionId);

                int rank;
                int mitigation = EstimateAllyPotionMitigation(
                    pid, p1MaxHp, p1CurrentBlock, p1IncomingDamage,
                    p1AlreadyIntangible, p1BufferStacks, out rank);
                if (rank <= 0 || mitigation <= 0) continue;

                bool savesLethal = !isLethal || mitigation >= deficit;
                if (isLethal && !savesLethal)
                {
                    // Still accept high-mitigation survival potions (e.g. >= 10) only if nothing better breaks lethal,
                    // but strictly reject low-impact potions that fail to keep P1 alive unless rank <= 2 (Intangible/Buffer).
                    if (rank > 2 && mitigation < 10) continue;
                }

                if (bestAllyPot == null
                    || (savesLethal && !bestAllyBreaksLethal)
                    || (savesLethal == bestAllyBreaksLethal && rank < bestAllyRank))
                {
                    bestAllyPot = p;
                    bestAllyRank = rank;
                    bestAllyBreaksLethal = savesLethal;
                }
            }

            if (bestAllyPot != null)
            {
                return new RescueDecision
                {
                    ShouldAct = true,
                    SlotIndex = bestAllyPot.SlotIndex,
                    PotionId = LearnedValueStore.NormalizePotionKey(bestAllyPot.PotionId),
                    TargetIsP1 = true,
                    TargetEnemyIndex = -1,
                    Reason = isLethal ? "ally-potion-save-lethal" : "ally-potion-elite-chunk"
                };
            }

            // Track 2: Threatening enemy finisher OR Weak/Damage-reduction potion
            if (enemies == null || enemies.Count == 0)
            {
                none.Reason = "no-threat-enemies";
                return none;
            }

            EnemyThreatSnapshot topThreat = null;
            for (int i = 0; i < enemies.Count; i++)
            {
                EnemyThreatSnapshot en = enemies[i];
                if (en == null || en.EffectiveHp <= 0 || en.IncomingDamageToP1 <= 0) continue;
                if (topThreat == null || en.IncomingDamageToP1 > topThreat.IncomingDamageToP1)
                {
                    topThreat = en;
                }
            }
            if (topThreat == null)
            {
                none.Reason = "no-attacking-threat";
                return none;
            }

            // 2A: Direct-damage finisher potion killing threatEnemy (or wiping AOE threat) cleanly
            PotionCandidateSnapshot bestFinisher = null;
            int bestFinisherDmg = -1;
            for (int i = 0; i < potions.Count; i++)
            {
                PotionCandidateSnapshot p = potions[i];
                if (p == null || !p.TargetsEnemy || string.IsNullOrEmpty(p.PotionId)) continue;
                string pid = LearnedValueStore.NormalizePotionKey(p.PotionId);
                int directDmg = EstimateDirectDamagePotionDamage(pid);
                if (directDmg <= 0) continue;

                // Can kill topThreat directly and drop incoming danger below lethal threshold
                if (directDmg >= topThreat.EffectiveHp)
                {
                    int postKillIncoming = Math.Max(0, p1IncomingDamage - topThreat.IncomingDamageToP1);
                    if (!isLethal || postKillIncoming < ehp)
                    {
                        if (bestFinisher == null || directDmg > bestFinisherDmg)
                        {
                            bestFinisher = p;
                            bestFinisherDmg = directDmg;
                        }
                    }
                }
            }

            if (bestFinisher != null)
            {
                return new RescueDecision
                {
                    ShouldAct = true,
                    SlotIndex = bestFinisher.SlotIndex,
                    PotionId = LearnedValueStore.NormalizePotionKey(bestFinisher.PotionId),
                    TargetIsP1 = false,
                    TargetEnemyIndex = topThreat.EnemyIndex,
                    Reason = isLethal ? "enemy-finisher-save-lethal" : "enemy-finisher-chunk"
                };
            }

            // 2B: Weak / Damage-reduction potion against unweakened, non-artifact topThreat
            if (!topThreat.HasWeak && !topThreat.HasArtifact)
            {
                PotionCandidateSnapshot bestWeakPot = null;
                int bestWeakReduction = 0;
                for (int i = 0; i < potions.Count; i++)
                {
                    PotionCandidateSnapshot p = potions[i];
                    if (p == null || !p.TargetsEnemy || string.IsNullOrEmpty(p.PotionId)) continue;
                    string pid = LearnedValueStore.NormalizePotionKey(p.PotionId);
                    int saved = EstimateEnemyMitigationOnWeak(pid, topThreat.IncomingDamageToP1);
                    if (saved <= 0) continue;

                    bool breaksLethal = isLethal && (p1IncomingDamage - saved) < ehp;
                    if (!breaksLethal && saved < 6) continue;

                    if (bestWeakPot == null || saved > bestWeakReduction)
                    {
                        bestWeakPot = p;
                        bestWeakReduction = saved;
                    }
                }

                if (bestWeakPot != null)
                {
                    return new RescueDecision
                    {
                        ShouldAct = true,
                        SlotIndex = bestWeakPot.SlotIndex,
                        PotionId = LearnedValueStore.NormalizePotionKey(bestWeakPot.PotionId),
                        TargetIsP1 = false,
                        TargetEnemyIndex = topThreat.EnemyIndex,
                        Reason = isLethal ? "enemy-weak-save-lethal" : "enemy-weak-mitigate"
                    };
                }
            }

            none.Reason = "no-qualifying-rescue-potion";
            return none;
        }

        private static int EstimateAllyPotionMitigation(
            string pid,
            int p1MaxHp,
            int p1CurrentBlock,
            int p1IncomingDamage,
            bool p1AlreadyIntangible,
            int p1BufferStacks,
            out int rank)
        {
            rank = 0;
            if (pid == "GHOST_IN_A_JAR")
            {
                if (p1AlreadyIntangible) return 0;
                rank = 1;
                return Math.Max(1, p1IncomingDamage - 2);
            }
            if (pid == "LUCKY_TONIC")
            {
                if (p1BufferStacks >= 2) return 0;
                rank = 2;
                return Math.Max(1, Math.Min(p1IncomingDamage, Math.Max(8, p1IncomingDamage / 2)));
            }
            if (pid == "BLOCK_POTION")
            {
                rank = 3;
                return 12;
            }
            if (pid == "SHIP_IN_A_BOTTLE")
            {
                rank = 4;
                return 10;
            }
            if (pid == "FORTIFIER")
            {
                if (p1CurrentBlock <= 0) return 0;
                rank = 5;
                return p1CurrentBlock * 2;
            }
            if (pid == "HEART_OF_IRON")
            {
                rank = 6;
                return 7;
            }
            if (pid == "AMBERGRIS")
            {
                rank = 7;
                return Math.Max(1, (int)(p1MaxHp * 0.50));
            }
            if (pid == "BLOOD_POTION")
            {
                rank = 8;
                return Math.Max(1, (int)(p1MaxHp * 0.20));
            }
            if (pid == "REGEN_POTION")
            {
                rank = 9;
                return 5;
            }
            return 0;
        }

        private static int EstimateDirectDamagePotionDamage(string pid)
        {
            if (pid == "FIRE_POTION") return 20;
            if (pid == "POTION_SHAPED_ROCK") return 15;
            if (pid == "EXPLOSIVE_AMPOULE") return 10;
            return 0;
        }

        private static int EstimateEnemyMitigationOnWeak(string pid, int threatDamage)
        {
            if (threatDamage <= 0) return 0;
            if (pid == "BEETLE_JUICE") return Math.Max(1, (int)Math.Floor(threatDamage * 0.30));
            if (pid == "WEAK_POTION" || pid == "POTION_OF_BINDING") return Math.Max(1, (int)Math.Floor(threatDamage * 0.25));
            return 0;
        }

        // --- Live Game Integration ---

        public static bool TryFindLiveRescuePlan(CombatManager cm, CombatState cs, out LiveRescuePlan plan)
        {
            plan = null;
            if (cm == null || cs == null || cs.Players == null || cs.Players.Count < 2) return false;
            if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return false;

            try
            {
                bool isHeadlessCoop = HeadlessClimbRuntime.IsHeadlessActive && cs.Players.Count >= 2;
                List<Player> candidateTargets;
                if (isHeadlessCoop)
                {
                    // v1.7.0-alpha5a M2: Headless 2P-4P symmetric emergency rescue covers all living players (P1..P4).
                    candidateTargets = new List<Player>(cs.Players.Count);
                    for (int pi = 0; pi < cs.Players.Count; pi++)
                    {
                        Player p = cs.Players[pi];
                        if (p != null && p.Creature != null && p.Creature.IsAlive && p.Creature.CurrentHp > 0)
                        {
                            candidateTargets.Add(p);
                        }
                    }
                }
                else
                {
                    // M2 Module 3: Evaluate ALL living human players (Host P1 + remote humans),
                    // picking the human in the most critical danger instead of hardcoding Players[0].
                    candidateTargets = LocalSquadManager5_209.GetLivingHumanPlayers(cs);
                    if (candidateTargets.Count == 0 && cs.Players[0] != null && cs.Players[0].Creature != null && cs.Players[0].Creature.IsAlive && !LocalSquadManager5_209.IsAiBot(cs.Players[0]))
                    {
                        candidateTargets.Add(cs.Players[0]);
                    }
                }
                if (candidateTargets.Count == 0) return false;

                bool isEliteOrBoss = IsCurrentRoomEliteOrBoss();
                bool isAct3FirstOfDoubleBoss = IsCurrentRoomAct3FirstOfDoubleBoss();
                Player endangeredHuman = null;
                bool endangeredReady = false;
                int endangeredEnergy = 0;
                bool endangeredZeroDef = false;
                bool endangeredIntangible = false;
                int endangeredBuffer = 0;
                int endangeredHp = 0;
                int endangeredMaxHp = 1;
                int endangeredBlk = 0;
                int endangeredIncoming = 0;
                List<Creature> bestLiveEnemies = null;
                List<EnemyThreatSnapshot> bestEnemySnaps = null;
                int worstNetLoss = int.MinValue;

                for (int hi = 0; hi < candidateTargets.Count; hi++)
                {
                    Player h = candidateTargets[hi];
                    if (h == null || h.Creature == null || !h.Creature.IsAlive || h.Creature.CurrentHp <= 0) continue;

                    bool hReady = cm.IsPlayerReadyToEndTurn(h);
                    int hEnergy = (h.PlayerCombatState != null) ? h.PlayerCombatState.Energy : 0;
                    bool hZeroCostDef = !hReady && hEnergy <= 0 && HasPlayableZeroCostDefenseCard(h, cs);
                    if (!CanTriggerRescueTiming(hReady, hEnergy, hZeroCostDef)) continue;

                    List<Creature> liveEnemies = new List<Creature>();
                    List<EnemyThreatSnapshot> enemySnaps = new List<EnemyThreatSnapshot>();
                    int totalIncomingToH = 0;
                    if (cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            Creature e = cs.Enemies[ei];
                            if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                            int dmgToH = (int)Math.Round(Math.Max(0.0, LearnedValueStore.GetEnemyIntentIncoming(cs, e, h)));
                            totalIncomingToH += dmgToH;
                            int idx = liveEnemies.Count;
                            liveEnemies.Add(e);
                            enemySnaps.Add(new EnemyThreatSnapshot
                            {
                                EnemyIndex = idx,
                                Name = e.Name ?? ("Enemy" + idx),
                                EffectiveHp = Math.Max(0, e.CurrentHp + Math.Max(0, e.Block)),
                                IncomingDamageToP1 = dmgToH,
                                HasWeak = LearnedValueStore.HasPowerEntry(e, "WEAK"),
                                HasArtifact = LearnedValueStore.HasPowerExact(e, "ARTIFACT_POWER", "ArtifactPower")
                            });
                        }
                    }

                    int hHp = h.Creature.CurrentHp;
                    int hMaxHp = Math.Max(1, h.Creature.MaxHp);
                    int hBlk = Math.Max(0, h.Creature.Block);
                    bool targetIsHuman = !LocalSquadManager5_209.IsAiBot(h);
                    if (!ShouldAllowEmergencyRescueForTargetPure(
                        isHeadlessCoop,
                        targetIsHuman,
                        hHp,
                        hMaxHp,
                        hBlk,
                        totalIncomingToH,
                        isEliteOrBoss,
                        isAct3FirstOfDoubleBoss))
                    {
                        continue;
                    }

                    int unblocked = Math.Max(0, totalIncomingToH - hBlk);
                    int severity = (unblocked >= hHp ? 10000 : 0) + unblocked - hHp;
                    if (endangeredHuman == null || severity > worstNetLoss)
                    {
                        worstNetLoss = severity;
                        endangeredHuman = h;
                        endangeredReady = hReady;
                        endangeredEnergy = hEnergy;
                        endangeredZeroDef = hZeroCostDef;
                        endangeredIntangible = LearnedValueStore.HasPowerExact(h.Creature, "INTANGIBLE_POWER", "IntangiblePower");
                        endangeredBuffer = LearnedValueStore.GetPowerAmountExact(h.Creature, "BUFFER_POWER", "BufferPower");
                        endangeredHp = hHp;
                        endangeredMaxHp = hMaxHp;
                        endangeredBlk = hBlk;
                        endangeredIncoming = totalIncomingToH;
                        bestLiveEnemies = liveEnemies;
                        bestEnemySnaps = enemySnaps;
                    }
                }

                if (endangeredHuman == null)
                {
                    return false;
                }

                int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
                long nowMs = NowMs();

                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    Player bot = cs.Players[pi];
                    if (bot == null || bot.Creature == null || !bot.Creature.IsAlive) continue;
                    if (!isHeadlessCoop && !LocalSquadManager5_209.IsAiBot(bot)) continue;
                    if (bot.NetId == endangeredHuman.NetId) continue;
                    if (bot.PotionSlots == null || bot.PotionSlots.Count == 0) continue;

                    bool botReady = cm.IsPlayerReadyToEndTurn(bot);
                    if (botReady)
                    {
                        if (!CanBotUndoForRescue(combatGen, cs.RoundNumber, bot.NetId, nowMs)) continue;
                        bool canUnEnd = false;
                        try { canUnEnd = cm.CanUnEndTurn(bot); } catch { canUnEnd = false; }
                        if (!canUnEnd) continue;
                    }
                    else
                    {
                        if (!CanBotExecuteRescuePotion(combatGen, cs.RoundNumber, bot.NetId, nowMs)) continue;
                    }

                    List<PotionModel> slotModels = new List<PotionModel>();
                    List<PotionCandidateSnapshot> potSnaps = new List<PotionCandidateSnapshot>();
                    for (int si = 0; si < bot.PotionSlots.Count; si++)
                    {
                        PotionModel pot = bot.PotionSlots[si];
                        if (pot == null || pot.Id == null || pot.HasBeenRemovedFromState || pot.IsQueued) continue;
                        if (pot.Usage != PotionUsage.CombatOnly && pot.Usage != PotionUsage.AnyTime) continue;
                        if (pot.TargetType == TargetType.Self) continue;
                        try { if (!pot.PassesCustomUsabilityCheck) continue; } catch { }

                        bool allyCapable = (pot.TargetType == TargetType.AnyPlayer || pot.TargetType == TargetType.AnyAlly || pot.TargetType == TargetType.AllAllies);
                        bool enemyCapable = (pot.TargetType == TargetType.AnyEnemy || pot.TargetType == TargetType.AllEnemies);

                        if (allyCapable)
                        {
                            try { if (!pot.IsValidTarget(endangeredHuman.Creature)) allyCapable = false; } catch { allyCapable = false; }
                        }

                        slotModels.Add(pot);
                        potSnaps.Add(new PotionCandidateSnapshot
                        {
                            SlotIndex = si,
                            PotionId = pot.Id.Entry ?? pot.Id.ToString(),
                            TargetsAlly = allyCapable,
                            TargetsEnemy = enemyCapable,
                            IsAllEnemies = pot.TargetType == TargetType.AllEnemies
                        });
                    }

                    if (potSnaps.Count == 0) continue;

                    RescueDecision dec = EvaluateRescueFromSnapshot(
                        true,
                        true,
                        endangeredReady,
                        endangeredEnergy,
                        endangeredZeroDef,
                        endangeredHp,
                        endangeredMaxHp,
                        endangeredBlk,
                        endangeredIntangible,
                        endangeredBuffer,
                        endangeredIncoming,
                        isEliteOrBoss,
                        potSnaps,
                        bestEnemySnaps);

                    if (!dec.ShouldAct || dec.SlotIndex < 0 || dec.SlotIndex >= bot.PotionSlots.Count) continue;

                    PotionModel chosenPot = bot.PotionSlots[dec.SlotIndex];
                    if (chosenPot == null) continue;

                    Creature targetCreature = null;
                    string targetLabel = "P" + endangeredHuman.NetId;
                    if (dec.TargetIsP1)
                    {
                        targetCreature = (chosenPot.TargetType == TargetType.AllAllies) ? null : endangeredHuman.Creature;
                        bool endangeredIsHuman = !LocalSquadManager5_209.IsAiBot(endangeredHuman);
                        targetLabel = (endangeredHuman.NetId == 1UL || endangeredHuman == cs.Players[0])
                            ? "P1"
                            : (endangeredIsHuman ? ("Human_P" + endangeredHuman.NetId) : ("P" + endangeredHuman.NetId));
                    }
                    else
                    {
                        if (dec.TargetEnemyIndex < 0 || dec.TargetEnemyIndex >= bestLiveEnemies.Count) continue;
                        Creature threat = bestLiveEnemies[dec.TargetEnemyIndex];
                        if (threat == null || !threat.IsAlive) continue;
                        try
                        {
                            if (chosenPot.TargetType == TargetType.AnyEnemy && !chosenPot.IsValidTarget(threat)) continue;
                        }
                        catch { continue; }
                        targetCreature = (chosenPot.TargetType == TargetType.AllEnemies) ? null : threat;
                        targetLabel = threat.Name ?? ("Enemy" + dec.TargetEnemyIndex);
                    }

                    plan = new LiveRescuePlan
                    {
                        Bot = bot,
                        Potion = chosenPot,
                        SlotIndex = dec.SlotIndex,
                        PotionId = dec.PotionId,
                        TargetCreature = targetCreature,
                        TargetLabel = targetLabel,
                        Reason = dec.Reason,
                        P1Hp = endangeredHp,
                        P1MaxHp = endangeredMaxHp,
                        P1Block = endangeredBlk,
                        P1Incoming = endangeredIncoming
                    };
                    return true;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][CoopRescue] TryFindLiveRescuePlan error: " + ex.Message);
            }
            return false;
        }

        private static bool HasPlayableZeroCostDefenseCard(Player p1, CombatState cs)
        {
            try
            {
                if (p1 == null || p1.PlayerCombatState == null || p1.PlayerCombatState.Hand == null
                    || p1.PlayerCombatState.Hand.Cards == null)
                {
                    return false;
                }
                var cards = p1.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    CardModel c = cards[i];
                    if (c == null) continue;
                    int cost = 1;
                    try { if (c.EnergyCost != null) cost = c.EnergyCost.GetAmountToSpend(); } catch { cost = 1; }
                    if (cost > 0) continue;

                    bool playable = false;
                    try
                    {
                        MegaCrit.Sts2.Core.Entities.Cards.UnplayableReason reason;
                        AbstractModel prev;
                        playable = c.CanPlay(out reason, out prev);
                    }
                    catch { playable = true; }
                    if (!playable) continue;

                    double blk = LearnedValueStore.EstimateCardEffectiveBlock(c, p1, null);
                    if (blk > 0.0 || c.GainsBlock) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsCurrentRoomEliteOrBoss()
        {
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                if (rs == null || rs.CurrentRoom == null) return false;
                CombatRoom cr = rs.CurrentRoom as CombatRoom;
                if (cr != null)
                {
                    return cr.RoomType == RoomType.Elite || cr.RoomType == RoomType.Boss;
                }
                string name = rs.CurrentRoom.GetType().Name;
                return name.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool IsCurrentRoomAct3FirstOfDoubleBoss()
        {
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                if (rs == null || rs.CurrentRoom == null) return false;
                CombatRoom cr = rs.CurrentRoom as CombatRoom;
                bool isBossRoom = (cr != null)
                    ? (cr.RoomType == RoomType.Boss)
                    : (rs.CurrentRoom.GetType().Name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!isBossRoom) return false;
                return PotionRoomPolicy5_190.IsAct3FirstOfDoubleBoss(rs);
            }
            catch { return false; }
        }
    }
}
