using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// dev/v1.5.0 Sprint 2 (Pillar 1): Turn-scoped cooperative intent blackboard.
    /// Records each AI teammate's committed and already-dispatched intents for the current
    /// (CombatGeneration, RoundNumber) on the single-threaded main loop, exposing a monotonic
    /// BlackboardVersion to bust stale hitExact / CachedBotCombatPlan caches.
    /// Zero intrusion for 1P, ObserverMode, or pure-human multiplayer rooms.
    /// </summary>
    public static class CoopIntentBlackboard5_320
    {
        public sealed class ActorIntentEntry
        {
            public ulong ActorNetId;
            public bool HasEndedTurn;
            public HashSet<string> PlannedVulnerableEnemyKeys = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> PlannedWeakEnemyKeys = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> AppliedVulnerableEnemyKeys = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> AppliedWeakEnemyKeys = new HashSet<string>(StringComparer.Ordinal);
            public int TeamBlockSupply;
            public Dictionary<ulong, int> AllyBlockSupplyByNetId = new Dictionary<ulong, int>();
            public HashSet<string> ExpectedKillEnemyKeys = new HashSet<string>(StringComparer.Ordinal);
            public Dictionary<string, double> ExpectedDamageByEnemyKey = new Dictionary<string, double>(StringComparer.Ordinal);
        }

        private static readonly Dictionary<ulong, ActorIntentEntry> _entries = new Dictionary<ulong, ActorIntentEntry>();
        private static int _combatGen = -1;
        private static int _round = -1;
        private static long _version = 0L;

        public static long BlackboardVersion { get { return _version; } }
        public static int TrackedCombatGeneration { get { return _combatGen; } }
        public static int TrackedRound { get { return _round; } }

        public static bool IsActiveFor(CombatState cs)
        {
            return !ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2;
        }

        public static string GetEnemyKey(Creature enemy)
        {
            if (enemy == null) return "";
            return "E_" + RuntimeHelpers.GetHashCode(enemy);
        }

        public static bool HasReviveOrMultiPhaseProtection(Creature enemy)
        {
            if (enemy == null) return false;
            try
            {
                if (LearnedValueStore.HasPowerExact(enemy, "REBIRTH_POWER", "RebirthPower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "HALF_DEAD_POWER", "HalfDeadPower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "SPLIT_POWER", "SplitPower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "INVINCIBLE_POWER", "InvinciblePower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "CURIOSITY_POWER", "CuriosityPower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "UNAWAKENED_POWER", "UnawakenedPower")) return true;
                if (LearnedValueStore.HasPowerExact(enemy, "MINION_LEADER_POWER", "MinionLeaderPower")) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "REBIRTH") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "HALF_DEAD") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "SPLIT") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "INVINCIBLE") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "UNAWAKENED") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(enemy, "MINION_LEADER") > 0) return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] HasReviveOrMultiPhaseProtection failed: " + ex.Message);
            }
            return false;
        }

        public static void ResetAll()
        {
            _entries.Clear();
            _combatGen = -1;
            _round = -1;
            _version++;
        }

        public static void ResetForNewRound(int round, int combatGen)
        {
            if (_round != round || _combatGen != combatGen)
            {
                _entries.Clear();
                _round = round;
                _combatGen = combatGen;
                _version++;
            }
        }

        private static ActorIntentEntry GetOrCreateEntry(ulong actorNetId)
        {
            ActorIntentEntry entry;
            if (!_entries.TryGetValue(actorNetId, out entry) || entry == null)
            {
                entry = new ActorIntentEntry();
                entry.ActorNetId = actorNetId;
                _entries[actorNetId] = entry;
            }
            return entry;
        }

        private static void ClearPlannedFields(ActorIntentEntry entry)
        {
            if (entry == null) return;
            entry.PlannedVulnerableEnemyKeys.Clear();
            entry.PlannedWeakEnemyKeys.Clear();
            entry.TeamBlockSupply = 0;
            entry.AllyBlockSupplyByNetId.Clear();
            entry.ExpectedKillEnemyKeys.Clear();
            entry.ExpectedDamageByEnemyKey.Clear();
        }

        public static void PublishPlanIntent(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            IList<NativePlannedAction> steps)
        {
            if (!IsActiveFor(cs) || actor == null || actor.NetId == 0UL) return;
            try
            {
                ResetForNewRound(cs.RoundNumber, TurnCoordinator.CombatGeneration);
                ActorIntentEntry entry = GetOrCreateEntry(actor.NetId);
                ClearPlannedFields(entry);
                entry.HasEndedTurn = false;

                if (sim != null)
                {
                    if (sim.HasSimAddedVulnerable)
                    {
                        foreach (Creature en in sim.SimAddedVulnerable)
                        {
                            if (en != null && en.IsAlive && en.CurrentHp > 0)
                            {
                                string k = GetEnemyKey(en);
                                if (k.Length > 0) entry.PlannedVulnerableEnemyKeys.Add(k);
                            }
                        }
                    }
                    if (sim.HasSimAddedWeak)
                    {
                        foreach (Creature en in sim.SimAddedWeak)
                        {
                            if (en != null && en.IsAlive && en.CurrentHp > 0)
                            {
                                string k = GetEnemyKey(en);
                                if (k.Length > 0) entry.PlannedWeakEnemyKeys.Add(k);
                            }
                        }
                    }
                    entry.TeamBlockSupply = Math.Max(0, sim.SimTeamBlockGained);

                    if (sim.HasSimAllyAddedBlock && cs.Players != null)
                    {
                        foreach (KeyValuePair<Creature, int> kv in sim.SimAllyAddedBlock)
                        {
                            if (kv.Key == null || kv.Value <= 0) continue;
                            for (int pi = 0; pi < cs.Players.Count; pi++)
                            {
                                Player pl = cs.Players[pi];
                                if (pl != null && pl.Creature == kv.Key && pl.NetId != actor.NetId)
                                {
                                    int prev;
                                    entry.AllyBlockSupplyByNetId.TryGetValue(pl.NetId, out prev);
                                    entry.AllyBlockSupplyByNetId[pl.NetId] = prev + kv.Value;
                                    break;
                                }
                            }
                        }
                    }

                    if (sim.HasSimExtraDamage && cs.Enemies != null)
                    {
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            Creature en = cs.Enemies[ei];
                            if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                            int dmgInt;
                            if (!sim.SimExtraDamage.TryGetValue(en, out dmgInt) || dmgInt <= 0) continue;
                            string k = GetEnemyKey(en);
                            if (k.Length == 0) continue;
                            double dmg = (double)dmgInt;
                            entry.ExpectedDamageByEnemyKey[k] = dmg;
                            double effHp = en.CurrentHp + Math.Max(0, en.Block);
                            if (dmg >= effHp && !HasReviveOrMultiPhaseProtection(en))
                            {
                                entry.ExpectedKillEnemyKeys.Add(k);
                            }
                        }
                    }
                }
                _version++;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] PublishPlanIntent failed: " + ex.Message);
            }
        }

        public static void PublishIntentPure(
            int combatGen,
            int round,
            ulong actorNetId,
            IEnumerable<string> vulnKeys,
            IEnumerable<string> weakKeys,
            int teamBlockSupply,
            Dictionary<ulong, int> allyBlockSupply,
            IEnumerable<string> expectedKillKeys,
            Dictionary<string, double> expectedDamageByEnemy)
        {
            if (actorNetId == 0UL) return;
            ResetForNewRound(round, combatGen);
            ActorIntentEntry entry = GetOrCreateEntry(actorNetId);
            ClearPlannedFields(entry);
            entry.HasEndedTurn = false;
            if (vulnKeys != null)
            {
                foreach (string k in vulnKeys)
                {
                    if (!string.IsNullOrEmpty(k)) entry.PlannedVulnerableEnemyKeys.Add(k);
                }
            }
            if (weakKeys != null)
            {
                foreach (string k in weakKeys)
                {
                    if (!string.IsNullOrEmpty(k)) entry.PlannedWeakEnemyKeys.Add(k);
                }
            }
            entry.TeamBlockSupply = Math.Max(0, teamBlockSupply);
            if (allyBlockSupply != null)
            {
                foreach (KeyValuePair<ulong, int> kv in allyBlockSupply)
                {
                    if (kv.Value > 0) entry.AllyBlockSupplyByNetId[kv.Key] = kv.Value;
                }
            }
            if (expectedKillKeys != null)
            {
                foreach (string k in expectedKillKeys)
                {
                    if (!string.IsNullOrEmpty(k)) entry.ExpectedKillEnemyKeys.Add(k);
                }
            }
            if (expectedDamageByEnemy != null)
            {
                foreach (KeyValuePair<string, double> kv in expectedDamageByEnemy)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0.0)
                    {
                        entry.ExpectedDamageByEnemyKey[kv.Key] = kv.Value;
                    }
                }
            }
            _version++;
        }

        public static void MarkActorEndedTurnPure(ulong actorNetId)
        {
            if (actorNetId == 0UL) return;
            ActorIntentEntry entry = GetOrCreateEntry(actorNetId);
            ClearPlannedFields(entry);
            entry.HasEndedTurn = true;
            _version++;
        }

        public static void NotifyAppliedDebuffPure(ulong actorNetId, string enemyKey, bool isVuln, bool isWeak)
        {
            if (actorNetId == 0UL || string.IsNullOrEmpty(enemyKey)) return;
            ActorIntentEntry entry = GetOrCreateEntry(actorNetId);
            if (isVuln) entry.AppliedVulnerableEnemyKeys.Add(enemyKey);
            if (isWeak) entry.AppliedWeakEnemyKeys.Add(enemyKey);
            _version++;
        }

        private static bool CardAppliesVulnerable(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.DynamicVars != null && card.DynamicVars.Vulnerable != null && card.DynamicVars.Vulnerable.BaseValue > 0)
                    return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] CardAppliesVulnerable probe failed: " + ex.Message);
            }
            string u = (card.Id != null && card.Id.Entry != null) ? card.Id.Entry.ToUpperInvariant() : "";
            return u.IndexOf("BASH", StringComparison.Ordinal) >= 0
                || u.IndexOf("TERROR", StringComparison.Ordinal) >= 0
                || u.IndexOf("BEAM_CELL", StringComparison.Ordinal) >= 0
                || u.IndexOf("TRIP", StringComparison.Ordinal) >= 0
                || u.IndexOf("THUNDERCLAP", StringComparison.Ordinal) >= 0
                || u.IndexOf("SHOCKWAVE", StringComparison.Ordinal) >= 0;
        }

        private static bool CardAppliesWeak(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.DynamicVars != null && card.DynamicVars.Weak != null && card.DynamicVars.Weak.BaseValue > 0)
                    return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] CardAppliesWeak probe failed: " + ex.Message);
            }
            string u = (card.Id != null && card.Id.Entry != null) ? card.Id.Entry.ToUpperInvariant() : "";
            return u.IndexOf("NEUTRALIZE", StringComparison.Ordinal) >= 0
                || u.IndexOf("SUCKER_PUNCH", StringComparison.Ordinal) >= 0
                || u.IndexOf("CLOTHESLINE", StringComparison.Ordinal) >= 0
                || u.IndexOf("UPPERCUT", StringComparison.Ordinal) >= 0
                || u.IndexOf("GO_FOR_THE_EYES", StringComparison.Ordinal) >= 0
                || u.IndexOf("LEG_SWEEP", StringComparison.Ordinal) >= 0;
        }

        public static void NotifyActionDispatched(CombatState cs, ulong actorNetId, CardModel card, Creature target)
        {
            if (!IsActiveFor(cs) || actorNetId == 0UL) return;
            try
            {
                ResetForNewRound(cs.RoundNumber, TurnCoordinator.CombatGeneration);
                ActorIntentEntry entry = GetOrCreateEntry(actorNetId);
                if (card != null)
                {
                    bool vuln = CardAppliesVulnerable(card);
                    bool weak = CardAppliesWeak(card);
                    if (vuln || weak)
                    {
                        if (card.TargetType == TargetType.AllEnemies && cs.Enemies != null)
                        {
                            for (int ei = 0; ei < cs.Enemies.Count; ei++)
                            {
                                Creature en = cs.Enemies[ei];
                                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                                string k = GetEnemyKey(en);
                                if (k.Length == 0) continue;
                                if (vuln) entry.AppliedVulnerableEnemyKeys.Add(k);
                                if (weak) entry.AppliedWeakEnemyKeys.Add(k);
                            }
                        }
                        else if (target != null && target.IsAlive && target.CurrentHp > 0)
                        {
                            string k = GetEnemyKey(target);
                            if (k.Length > 0)
                            {
                                if (vuln) entry.AppliedVulnerableEnemyKeys.Add(k);
                                if (weak) entry.AppliedWeakEnemyKeys.Add(k);
                            }
                        }
                    }
                }
                ClearPlannedFields(entry);
                _version++;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] NotifyActionDispatched failed: " + ex.Message);
            }
        }

        public static void NotifyActorEndTurn(CombatState cs, ulong actorNetId)
        {
            if (!IsActiveFor(cs) || actorNetId == 0UL) return;
            try
            {
                ResetForNewRound(cs.RoundNumber, TurnCoordinator.CombatGeneration);
                ActorIntentEntry entry = GetOrCreateEntry(actorNetId);
                ClearPlannedFields(entry);
                entry.HasEndedTurn = true;
                _version++;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] NotifyActorEndTurn failed: " + ex.Message);
            }
        }

        public static void ClearActorIntent(ulong actorNetId, string reason)
        {
            if (actorNetId == 0UL) return;
            if (_entries.Remove(actorNetId))
            {
                _version++;
            }
        }

        public static string GetTeammateIntentSignaturePure(ulong selfNetId)
        {
            int h = 17;
            int otherCount = 0;
            var ids = new List<ulong>();
            foreach (KeyValuePair<ulong, ActorIntentEntry> kv in _entries)
            {
                if (kv.Key == selfNetId || kv.Value == null) continue;
                ids.Add(kv.Key);
            }
            ids.Sort();
            for (int i = 0; i < ids.Count; i++)
            {
                ActorIntentEntry e = _entries[ids[i]];
                if (e == null) continue;
                otherCount++;
                h = unchecked(h * 31 + ids[i].GetHashCode());
                h = unchecked(h * 31 + (e.HasEndedTurn ? 1 : 0));
                h = unchecked(h * 31 + e.TeamBlockSupply);
                h = unchecked(h * 31 + e.PlannedVulnerableEnemyKeys.Count * 13 + e.AppliedVulnerableEnemyKeys.Count * 17);
                h = unchecked(h * 31 + e.PlannedWeakEnemyKeys.Count * 19 + e.AppliedWeakEnemyKeys.Count * 23);
                h = unchecked(h * 31 + e.ExpectedKillEnemyKeys.Count * 29);
                h = unchecked(h * 31 + e.ExpectedDamageByEnemyKey.Count * 37);
                foreach (string k in e.ExpectedKillEnemyKeys)
                {
                    h = unchecked(h * 31 + k.GetHashCode());
                }
                foreach (string k in e.PlannedVulnerableEnemyKeys)
                {
                    h = unchecked(h * 31 + k.GetHashCode());
                }
                foreach (string k in e.PlannedWeakEnemyKeys)
                {
                    h = unchecked(h * 31 + k.GetHashCode());
                }
                foreach (string k in e.AppliedVulnerableEnemyKeys)
                {
                    h = unchecked(h * 31 + k.GetHashCode());
                }
                foreach (string k in e.AppliedWeakEnemyKeys)
                {
                    h = unchecked(h * 31 + k.GetHashCode());
                }
                int selfBlk;
                if (e.AllyBlockSupplyByNetId.TryGetValue(selfNetId, out selfBlk))
                {
                    h = unchecked(h * 31 + selfBlk);
                }
            }
            return "BB:" + _combatGen + ":" + _round + ":" + otherCount + ":" + _version + ":" + h;
        }

        public static string GetTeammateIntentVersionSignature(CombatState cs, ulong selfNetId)
        {
            if (!IsActiveFor(cs)) return "0";
            return GetTeammateIntentSignaturePure(selfNetId);
        }

        public static bool IsEnemyDebuffCoveredPure(ulong selfNetId, string enemyKey, bool isWeak)
        {
            if (string.IsNullOrEmpty(enemyKey)) return false;
            foreach (KeyValuePair<ulong, ActorIntentEntry> kv in _entries)
            {
                if (kv.Key == selfNetId || kv.Value == null) continue;
                ActorIntentEntry e = kv.Value;
                if (isWeak)
                {
                    if (e.AppliedWeakEnemyKeys.Contains(enemyKey)) return true;
                    if (!e.HasEndedTurn && e.PlannedWeakEnemyKeys.Contains(enemyKey)) return true;
                }
                else
                {
                    if (e.AppliedVulnerableEnemyKeys.Contains(enemyKey)) return true;
                    if (!e.HasEndedTurn && e.PlannedVulnerableEnemyKeys.Contains(enemyKey)) return true;
                }
            }
            return false;
        }

        public static bool IsEnemyDebuffCoveredByTeammate(CombatState cs, ulong selfNetId, Creature enemy, bool isWeak)
        {
            if (!IsActiveFor(cs) || enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) return false;
            string key = GetEnemyKey(enemy);
            if (IsEnemyDebuffCoveredPure(selfNetId, key, isWeak)) return true;
            try
            {
                int stacks = isWeak
                    ? LearnedValueStore.GetPowerAmountExact(enemy, "WEAK_POWER", "WeakPower")
                    : LearnedValueStore.GetPowerAmountExact(enemy, "VULNERABLE_POWER", "VulnerablePower");
                if (stacks >= 2) return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] debuff stack check failed: " + ex.Message);
            }
            return false;
        }

        public static bool IsEnemyExpectedKilledPure(ulong selfNetId, string enemyKey)
        {
            if (string.IsNullOrEmpty(enemyKey)) return false;
            foreach (KeyValuePair<ulong, ActorIntentEntry> kv in _entries)
            {
                if (kv.Key == selfNetId || kv.Value == null) continue;
                ActorIntentEntry e = kv.Value;
                if (!e.HasEndedTurn && e.ExpectedKillEnemyKeys.Contains(enemyKey))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsEnemyExpectedKilledByTeammate(CombatState cs, ulong selfNetId, Creature enemy)
        {
            if (!IsActiveFor(cs) || enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0) return false;
            if (HasReviveOrMultiPhaseProtection(enemy)) return false;
            return IsEnemyExpectedKilledPure(selfNetId, GetEnemyKey(enemy));
        }

        public static int GetExpectedTeammateBlockForActorPure(ulong selfNetId)
        {
            int total = 0;
            foreach (KeyValuePair<ulong, ActorIntentEntry> kv in _entries)
            {
                if (kv.Key == selfNetId || kv.Value == null || kv.Value.HasEndedTurn) continue;
                total += Math.Max(0, kv.Value.TeamBlockSupply);
                int singleBlk;
                if (kv.Value.AllyBlockSupplyByNetId.TryGetValue(selfNetId, out singleBlk) && singleBlk > 0)
                {
                    total += singleBlk;
                }
            }
            return total;
        }

        public static int GetExpectedTeammateBlockForActor(CombatState cs, ulong selfNetId)
        {
            if (!IsActiveFor(cs)) return 0;
            return GetExpectedTeammateBlockForActorPure(selfNetId);
        }

        public static double ScoreCardPlayAdjustment(
            CombatState cs,
            Player actor,
            CardModel card,
            Creature target,
            LearnedValueStore.SimCombatOverlay sim)
        {
            if (!IsActiveFor(cs) || actor == null || card == null) return 0.0;
            double adj = 0.0;
            try
            {
                // 1. Debuff deduplication (avoid 4 players dumping Vulnerable/Weak on the same enemy).
                if (target != null && target.IsAlive && target.CurrentHp > 0)
                {
                    if (CardAppliesVulnerable(card) && IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, target, false))
                    {
                        adj -= 6.0;
                    }
                    if (CardAppliesWeak(card) && IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, target, true))
                    {
                        adj -= 6.0;
                    }
                }

                // 2. Overkill suppression & focus redirect to surviving threat enemies.
                if (card.Type == CardType.Attack && target != null && target.IsAlive && target.CurrentHp > 0)
                {
                    if (IsEnemyExpectedKilledByTeammate(cs, actor.NetId, target))
                    {
                        double estDmg = 0.0;
                        try
                        {
                            if (card.DynamicVars != null && card.DynamicVars.Damage != null)
                                estDmg = Math.Max(0.0, (double)card.DynamicVars.Damage.BaseValue);
                        }
                        catch (Exception exDmg)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] attack damage probe failed: " + exDmg.Message);
                        }
                        adj -= Math.Min(22.0, Math.Max(4.0, estDmg * 0.85));
                    }
                    else if (cs.Enemies != null)
                    {
                        bool anyOtherDoomed = false;
                        for (int ei = 0; ei < cs.Enemies.Count; ei++)
                        {
                            Creature other = cs.Enemies[ei];
                            if (other == null || other == target || !other.IsAlive || other.CurrentHp <= 0) continue;
                            if (IsEnemyExpectedKilledByTeammate(cs, actor.NetId, other))
                            {
                                anyOtherDoomed = true;
                                break;
                            }
                        }
                        if (anyOtherDoomed)
                        {
                            adj += 4.0;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] ScoreCardPlayAdjustment failed: " + ex.Message);
            }
            return adj;
        }

        /// <summary>
        /// Conservative overblock trim when teammates promise unlanded block supply this turn.
        /// HARD SAFETY BOUNDARY: NEVER reduces score or exempts lethal when netHpLoss >= effectiveHp.
        /// </summary>
        public static double EvaluateTerminalOverblockWithSafetyPure(
            int baseBlk,
            int totalBlk,
            double remainingIncoming,
            double netHpLoss,
            int effectiveHp,
            int teammateBlockSupply,
            bool hasOverblockExemption,
            bool isSupportRole)
        {
            if (teammateBlockSupply <= 0 || hasOverblockExemption || isSupportRole) return 0.0;
            if (remainingIncoming <= 0.0) return 0.0;
            if (netHpLoss >= effectiveHp) return 0.0;

            double discountedSupply = teammateBlockSupply * 0.55;
            double safeNeededBlk = Math.Max(0.0, remainingIncoming - discountedSupply);
            int selfAddedBlk = Math.Max(0, totalBlk - baseBlk);
            if (selfAddedBlk > 0 && totalBlk > safeNeededBlk)
            {
                double excess = Math.Min(selfAddedBlk, totalBlk - safeNeededBlk);
                return -Math.Min(12.0, excess * 0.45);
            }
            return 0.0;
        }

        public static double EvaluateTerminalAdjustment(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            int baseBlk,
            int totalBlk,
            double remainingIncoming,
            double netHpLoss,
            int effectiveHp,
            bool boardCleared,
            bool hasOverblockExemption)
        {
            if (!IsActiveFor(cs) || actor == null || sim == null || boardCleared) return 0.0;
            double adj = 0.0;
            try
            {
                // 1. Debuff dedup penalty in terminal scoring.
                double debuffDedup = 0.0;
                if (sim.HasSimAddedVulnerable)
                {
                    foreach (Creature en in sim.SimAddedVulnerable)
                    {
                        if (en != null && IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, en, false))
                        {
                            debuffDedup -= 5.0;
                        }
                    }
                }
                if (sim.HasSimAddedWeak)
                {
                    foreach (Creature en in sim.SimAddedWeak)
                    {
                        if (en != null && IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, en, true))
                        {
                            debuffDedup -= 5.0;
                        }
                    }
                }
                if (debuffDedup < -16.0) debuffDedup = -16.0;
                adj += debuffDedup;

                // 2. Overkill suppression against enemies already expected-killed by teammates.
                if (sim.HasSimExtraDamage && cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature en = cs.Enemies[ei];
                        if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                        if (!IsEnemyExpectedKilledByTeammate(cs, actor.NetId, en)) continue;
                        int dmgInt;
                        if (sim.SimExtraDamage.TryGetValue(en, out dmgInt) && dmgInt > 0)
                        {
                            adj -= Math.Min(28.0, (double)dmgInt * 0.70);
                        }
                    }
                }

                // 3. Conservative overblock trim with hard safety boundary (never exempts lethal).
                int teammateBlk = GetExpectedTeammateBlockForActor(cs, actor.NetId);
                bool isSupportRole = sim.SimTeamBlockGained > 0;
                adj += EvaluateTerminalOverblockWithSafetyPure(
                    baseBlk, totalBlk, remainingIncoming, netHpLoss, effectiveHp,
                    teammateBlk, hasOverblockExemption, isSupportRole);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Blackboard] EvaluateTerminalAdjustment failed: " + ex.Message);
            }
            return adj;
        }
    }
}
