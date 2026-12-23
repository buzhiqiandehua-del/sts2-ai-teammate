using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.205 Task 1: Read-only Co-op Turn Synergy.
    /// Evaluates team-aware debuff value (Vulnerable, Weak, StrengthLoss) and
    /// shared Joint Lethal focus targets without mutating game state or interfering
    /// with remote ObserverMode.
    /// </summary>
    public static class CoopTurnSynergy5_205
    {
        // Multi-ally (3P/4P) diminishing-returns weights and caps to prevent 3x score blowup
        // drowning vanilla damage/block and NNUE evaluation.
        //   Sorted descending: best*1.00 + 2nd*0.55 + 3rd+*0.35 (Vuln / Weak-StrLoss)
        //   Joint lethal follow-up: best*1.00 + 2nd*0.85 + 3rd+*0.70 (mild targeting-friction discount)
        public const double TeamVulnSingleAllyCap = 16.0;
        public const double TeamVulnMultiAllyCap = 22.0;
        public const double TeamWeakSingleAllyCap = 20.0;
        public const double TeamWeakMultiAllyCap = 28.0;
        public const double SingleCardSynergyTotalCap = 36.0;
        public const double TerminalSynergyTotalCap = 18.0;

        public static double AggregateDiminishingDescending(
            IList<double> values,
            double w1,
            double w2,
            double w3Plus,
            out int positiveCount)
        {
            positiveCount = 0;
            if (values == null || values.Count == 0) return 0.0;
            var positives = new List<double>(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] > 0.0) positives.Add(values[i]);
            }
            positiveCount = positives.Count;
            if (positiveCount == 0) return 0.0;
            positives.Sort();
            positives.Reverse();
            double sum = 0.0;
            for (int i = 0; i < positives.Count; i++)
            {
                double w = (i == 0) ? w1 : ((i == 1) ? w2 : w3Plus);
                sum += positives[i] * w;
            }
            return sum;
        }

        public static double EvaluateTeamVulnerableBonus(
            double allyPotentialDmg,
            double enemyEffHp,
            bool enemyAlreadyVulnerable)
        {
            if (allyPotentialDmg <= 0.0 || enemyEffHp <= 0.0) return 0.0;
            double bonus = 0.25 * Math.Min(allyPotentialDmg, enemyEffHp);
            if (enemyAlreadyVulnerable) bonus *= 0.25;
            return Math.Min(TeamVulnSingleAllyCap, bonus);
        }

        public static double EvaluateTeamVulnerableBonusMulti(
            IList<double> allyPotentialDmgs,
            double enemyEffHp,
            bool enemyAlreadyVulnerable)
        {
            if (enemyEffHp <= 0.0) return 0.0;
            int positiveCount;
            double aggDmg = AggregateDiminishingDescending(allyPotentialDmgs, 1.0, 0.55, 0.35, out positiveCount);
            if (aggDmg <= 0.0) return 0.0;
            double bonus = 0.25 * Math.Min(aggDmg, enemyEffHp);
            if (enemyAlreadyVulnerable) bonus *= 0.25;
            double cap = positiveCount <= 1 ? TeamVulnSingleAllyCap : TeamVulnMultiAllyCap;
            return Math.Min(cap, bonus);
        }

        public static double EvaluateTeamWeakOrStrLossBonus(
            double allyDmgSaved,
            double enemyRawIncomingToAlly)
        {
            if (allyDmgSaved <= 0.0 || enemyRawIncomingToAlly <= 0.0) return 0.0;
            return Math.Min(TeamWeakSingleAllyCap, 0.55 * allyDmgSaved);
        }

        public static double EvaluateTeamWeakOrStrLossBonusMulti(IList<double> allyDmgsSaved)
        {
            int positiveCount;
            double aggSaved = AggregateDiminishingDescending(allyDmgsSaved, 1.0, 0.55, 0.35, out positiveCount);
            if (aggSaved <= 0.0) return 0.0;
            double cap = positiveCount <= 1 ? TeamWeakSingleAllyCap : TeamWeakMultiAllyCap;
            return Math.Min(cap, 0.55 * aggSaved);
        }

        public static bool IsJointLethalTarget(
            double selfMaxBurst,
            double allyPotentialDmg,
            double enemyEffHp)
        {
            if (enemyEffHp <= 0.0 || allyPotentialDmg <= 0.0) return false;
            return selfMaxBurst < enemyEffHp && (selfMaxBurst + allyPotentialDmg) >= enemyEffHp;
        }

        public static bool IsJointLethalTargetMulti(
            double selfMaxBurst,
            IList<double> allyPotentialDmgs,
            double enemyEffHp)
        {
            int positiveCount;
            double aggFollowup = AggregateDiminishingDescending(allyPotentialDmgs, 1.0, 0.85, 0.70, out positiveCount);
            return IsJointLethalTarget(selfMaxBurst, aggFollowup, enemyEffHp);
        }

        public static double EvaluateJointLethalFocusBonus(
            double effectiveDamageToTarget,
            bool isJointLethalTarget)
        {
            if (!isJointLethalTarget || effectiveDamageToTarget <= 0.0) return 0.0;
            double scale = effectiveDamageToTarget >= 4.0 ? 1.0 : (effectiveDamageToTarget / 4.0);
            return 10.0 * scale;
        }

        public static Player FindLivingAlly(CombatState cs, Player actor)
        {
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2 || actor == null) return null;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player p = cs.Players[i];
                if (p == null || p == actor) continue;
                if (p.Creature != null && p.Creature.IsAlive && p.Creature.CurrentHp > 0)
                {
                    return p;
                }
            }
            return null;
        }

        public static List<Player> FindLivingAllies(CombatState cs, Player actor)
        {
            var allies = new List<Player>();
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2 || actor == null)
            {
                return allies;
            }
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player p = cs.Players[i];
                if (p == null || p == actor) continue;
                if (p.Creature != null && p.Creature.IsAlive && p.Creature.CurrentHp > 0)
                {
                    allies.Add(p);
                }
            }
            return allies;
        }

        public static bool CanAllyStillAct(Player ally)
        {
            if (ally == null || ally.Creature == null || !ally.Creature.IsAlive || ally.Creature.CurrentHp <= 0)
                return false;
            try
            {
                if (CombatManager.Instance != null && CombatManager.Instance.IsPlayerReadyToEndTurn(ally))
                    return false;
            }
            catch { }
            return true;
        }

        /// <summary>
        /// Pure read-only estimate of playable attack damage in ally's current hand within their energy.
        /// </summary>
        public static double EstimateAllyPotentialDamage(CombatState cs, Player ally)
        {
            if (!CanAllyStillAct(ally) || ally.PlayerCombatState == null) return 0.0;
            var hand = ally.PlayerCombatState.Hand != null ? ally.PlayerCombatState.Hand.Cards : null;
            if (hand == null || hand.Count == 0) return 0.0;

            int energy = Math.Max(0, ally.PlayerCombatState.Energy);
            int str = 0;
            try { str = LearnedValueStore.GetPowerAmountExact(ally.Creature, "STRENGTH_POWER", "StrengthPower"); } catch { }

            // Collect up to 8 playable attack estimates without heap-heavy allocations
            double total = 0.0;
            int remEnergy = energy;
            // Greedy pass over highest damage-per-cost cards (up to 4 cards)
            bool[] used = new bool[hand.Count];
            for (int pick = 0; pick < 4; pick++)
            {
                int bestIdx = -1;
                double bestDmg = 0.0;
                int bestCost = 0;
                for (int i = 0; i < hand.Count; i++)
                {
                    if (used[i]) continue;
                    CardModel c = hand[i];
                    if (c == null || c.Type != CardType.Attack) continue;
                    int cost = 1;
                    try { cost = Math.Max(0, c.EnergyCost.GetAmountToSpend()); } catch { }
                    if (cost > remEnergy) continue;
                    double d = 0.0;
                    try
                    {
                        if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Damage") && c.DynamicVars["Damage"] != null)
                        {
                            double perHit = Math.Max(0.0, (double)c.DynamicVars["Damage"].BaseValue + str);
                            int hits = ReadCardHitMultiplierSafe(c);
                            d = perHit * hits;
                        }
                    }
                    catch (Exception ex)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Coop] EstimateAllyPotentialDamage failed: " + ex.Message);
                    }
                    if (d > bestDmg)
                    {
                        bestDmg = d;
                        bestIdx = i;
                        bestCost = cost;
                    }
                }
                if (bestIdx < 0 || bestDmg <= 0.0) break;
                used[bestIdx] = true;
                total += bestDmg;
                remEnergy -= bestCost;
            }
            return total;
        }

        public static double EstimateSelfMaxBurst(Player actor)
        {
            return EstimateAllyPotentialDamage(null, actor);
        }

        /// <summary>
        /// Pure read-only estimate of raw incoming attack damage to ally from living enemies this turn.
        /// </summary>
        public static double EstimateEnemyIncomingToAlly(CombatState cs, Player ally, Creature specificEnemy)
        {
            if (cs == null || cs.Enemies == null || ally == null || ally.Creature == null || !ally.Creature.IsAlive)
                return 0.0;
            try
            {
                if (LearnedValueStore.HasPowerExact(ally.Creature, "INTANGIBLE_POWER", "IntangiblePower"))
                    return 0.0;
            }
            catch { }

            Creature[] allyTargets = new Creature[] { ally.Creature };
            double total = 0.0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature en = cs.Enemies[i];
                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                if (specificEnemy != null && en != specificEnemy) continue;
                if (en.Monster == null || en.Monster.NextMove == null || en.Monster.NextMove.Intents == null) continue;
                var intents = en.Monster.NextMove.Intents;
                for (int j = 0; j < intents.Count; j++)
                {
                    var atk = intents[j] as AttackIntent;
                    if (atk == null) continue;
                    int r = atk.Repeats > 0 ? atk.Repeats : 1;
                    double perHit = 0.0;
                    try { perHit = atk.GetSingleDamage(allyTargets, en); } catch { }
                    if (perHit > 0.0) total += perHit * r;
                }
            }
            return total;
        }

        public static int ReadCardHitMultiplierSafe(CardModel card)
        {
            if (card == null || card.DynamicVars == null) return 1;
            try
            {
                if (card.DynamicVars.ContainsKey("Hits") && card.DynamicVars["Hits"] != null)
                    return Math.Max(1, (int)card.DynamicVars["Hits"].BaseValue);
                if (card.DynamicVars.ContainsKey("HitCount") && card.DynamicVars["HitCount"] != null)
                    return Math.Max(1, (int)card.DynamicVars["HitCount"].BaseValue);
                if (card.DynamicVars.ContainsKey("Repeat") && card.DynamicVars["Repeat"] != null)
                    return Math.Max(1, (int)card.DynamicVars["Repeat"].BaseValue);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coop] ReadCardHitMultiplierSafe failed: " + ex.Message);
            }
            return 1;
        }

        public static int AggregateTeammatePlayableDamagePure(IList<double> dmgByAlly, IList<bool> canActByAlly)
        {
            if (dmgByAlly == null || canActByAlly == null || dmgByAlly.Count == 0) return 0;
            int n = Math.Min(dmgByAlly.Count, canActByAlly.Count);
            var active = new List<double>(n);
            for (int i = 0; i < n; i++)
            {
                if (canActByAlly[i] && dmgByAlly[i] > 0.0) active.Add(dmgByAlly[i]);
            }
            if (active.Count == 0) return 0;
            int posCnt;
            return (int)Math.Round(AggregateDiminishingDescending(active, 1.0, 0.55, 0.35, out posCnt));
        }

        public static bool ShouldCreditVulnerableTargetPure(
            bool targetIsNull,
            bool isAllEnemies,
            bool targetAlive,
            bool targetHasVulnerable,
            int targetArtifact,
            bool anyAliveUnvulnNoArtifactEnemy)
        {
            if (!targetIsNull)
            {
                return targetAlive && !targetHasVulnerable && targetArtifact <= 0;
            }
            return isAllEnemies && anyAliveUnvulnNoArtifactEnemy;
        }

        public static bool CardAppliesVulnerableIdPure(string cardId)
        {
            if (string.IsNullOrEmpty(cardId)) return false;
            string u = cardId.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u == "BASH"
                || u == "UPPERCUT"
                || u == "SHOCKWAVE"
                || u == "THUNDERCLAP"
                || u == "TREMBLE"
                || u == "TAUNT"
                || u == "BREAK"
                || u == "TERROR"
                || u == "BEAM_CELL"
                || u == "TRIP"
                || u == "CRUSH_UNDER"
                || u.IndexOf("VULNERABLE", StringComparison.Ordinal) >= 0;
        }

        public static bool CardAppliesVulnerable(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.DynamicVars != null)
                {
                    if (card.DynamicVars.ContainsKey("Vulnerable") && card.DynamicVars["Vulnerable"] != null && card.DynamicVars["Vulnerable"].BaseValue > 0)
                        return true;
                    if (card.DynamicVars.ContainsKey("VulnerablePower") && card.DynamicVars["VulnerablePower"] != null && card.DynamicVars["VulnerablePower"].BaseValue > 0)
                        return true;
                    foreach (var dvKey in card.DynamicVars.Keys)
                    {
                        if (dvKey != null && dvKey.IndexOf("VulnerablePower", StringComparison.OrdinalIgnoreCase) >= 0
                            && card.DynamicVars[dvKey] != null && card.DynamicVars[dvKey].BaseValue > 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coop] CardAppliesVulnerable probe failed: " + ex.Message);
            }
            return CardAppliesVulnerableIdPure(card.Id != null ? card.Id.Entry : null);
        }

        public static bool CardAppliesWeak(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.DynamicVars != null)
                {
                    if (card.DynamicVars.ContainsKey("Weak") && card.DynamicVars["Weak"] != null && card.DynamicVars["Weak"].BaseValue > 0)
                        return true;
                    if (card.DynamicVars.ContainsKey("WeakPower") && card.DynamicVars["WeakPower"] != null && card.DynamicVars["WeakPower"].BaseValue > 0)
                        return true;
                    foreach (var dvKey in card.DynamicVars.Keys)
                    {
                        if (dvKey != null && dvKey.IndexOf("WeakPower", StringComparison.OrdinalIgnoreCase) >= 0
                            && card.DynamicVars[dvKey] != null && card.DynamicVars[dvKey].BaseValue > 0)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][Coop] CardAppliesWeak probe failed: " + ex.Message);
            }
            string u = (card.Id != null && card.Id.Entry != null) ? card.Id.Entry.ToUpperInvariant() : "";
            return u.IndexOf("NEUTRALIZE", StringComparison.Ordinal) >= 0
                || u.IndexOf("SUCKER_PUNCH", StringComparison.Ordinal) >= 0
                || u.IndexOf("CLOTHESLINE", StringComparison.Ordinal) >= 0
                || u.IndexOf("UPPERCUT", StringComparison.Ordinal) >= 0
                || u.IndexOf("GO_FOR_THE_EYES", StringComparison.Ordinal) >= 0
                || u.IndexOf("LEG_SWEEP", StringComparison.Ordinal) >= 0;
        }

        private static int CardStrengthLossAmount(CardModel card)
        {
            if (card == null || card.Id == null) return 0;
            string u = card.Id.Entry.ToUpperInvariant();
            if (u.IndexOf("PIERCING_WAIL", StringComparison.Ordinal) >= 0) return 6;
            if (u.IndexOf("DARK_SHACKLES", StringComparison.Ordinal) >= 0) return 9;
            if (u.IndexOf("DISARM", StringComparison.Ordinal) >= 0) return 2;
            if (u.IndexOf("MALAISE", StringComparison.Ordinal) >= 0) return 2;
            return 0;
        }

        public static double ScoreCardPlayAdjustment(CombatState cs, Player actor, CardModel card, Creature target)
        {
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2 || actor == null || card == null) return 0.0;
            List<Player> allies = FindLivingAllies(cs, actor);
            if (allies.Count == 0) return 0.0;

            double adj = 0.0;
            var allyPotentialDmgs = new List<double>(allies.Count);
            bool anyAllyDmg = false;
            for (int ai = 0; ai < allies.Count; ai++)
            {
                double d = EstimateAllyPotentialDamage(cs, allies[ai]);
                if (d > 0.0)
                {
                    allyPotentialDmgs.Add(d);
                    anyAllyDmg = true;
                }
            }

            // 1. Team-Aware Vulnerable (all living teammates who can still act, diminishing returns + cap)
            if (CardAppliesVulnerable(card) && anyAllyDmg)
            {
                Creature vulnTgt = target;
                if (vulnTgt == null && card.TargetType == TargetType.AllEnemies && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        if (cs.Enemies[i] != null && cs.Enemies[i].IsAlive && cs.Enemies[i].CurrentHp > 0)
                        {
                            vulnTgt = cs.Enemies[i];
                            break;
                        }
                    }
                }
                if (vulnTgt != null && vulnTgt.IsAlive && vulnTgt.CurrentHp > 0
                    && !CoopIntentBlackboard5_320.IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, vulnTgt, false))
                {
                    bool alreadyVuln = LearnedValueStore.HasPowerExact(vulnTgt, "VULNERABLE_POWER", "VulnerablePower");
                    double effHp = vulnTgt.CurrentHp + vulnTgt.Block;
                    adj += EvaluateTeamVulnerableBonusMulti(allyPotentialDmgs, effHp, alreadyVuln);
                }
            }

            // 2. Team-Aware Weak / StrengthLoss (aggregate across all living teammates under attack)
            bool isWeak = CardAppliesWeak(card);
            int strLoss = CardStrengthLossAmount(card);
            if ((isWeak || strLoss > 0)
                && (card.TargetType == TargetType.AllEnemies || target == null || !CoopIntentBlackboard5_320.IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, target, true)))
            {
                Creature debuffTgt = (card.TargetType == TargetType.AllEnemies) ? null : target;
                var allySavedList = new List<double>(allies.Count);
                for (int ai = 0; ai < allies.Count; ai++)
                {
                    double allyRawInc = EstimateEnemyIncomingToAlly(cs, allies[ai], debuffTgt);
                    if (allyRawInc > 0.0)
                    {
                        double saved = 0.0;
                        if (isWeak) saved += allyRawInc * 0.25;
                        if (strLoss > 0) saved += Math.Min(allyRawInc, strLoss * 1.5);
                        if (saved > 0.0) allySavedList.Add(saved);
                    }
                }
                if (allySavedList.Count > 0)
                {
                    adj += EvaluateTeamWeakOrStrLossBonusMulti(allySavedList);
                }
            }

            // 3. Shared Focus & Joint Lethal (combined follow-up across all living teammates)
            if (card.Type == CardType.Attack && target != null && target.IsAlive && target.CurrentHp > 0 && anyAllyDmg
                && !CoopIntentBlackboard5_320.IsEnemyExpectedKilledByTeammate(cs, actor.NetId, target))
            {
                double effHp = target.CurrentHp + target.Block;
                double selfBurst = EstimateSelfMaxBurst(actor);
                if (IsJointLethalTargetMulti(selfBurst, allyPotentialDmgs, effHp))
                {
                    double estDmg = 0.0;
                    try
                    {
                        if (card.DynamicVars != null && card.DynamicVars.ContainsKey("Damage") && card.DynamicVars["Damage"] != null)
                            estDmg = (double)card.DynamicVars["Damage"].BaseValue;
                    }
                    catch (Exception ex)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][Coop] joint-lethal damage probe failed: " + ex.Message);
                    }
                    adj += EvaluateJointLethalFocusBonus(estDmg, true);
                }
            }

            return Math.Min(SingleCardSynergyTotalCap, adj);
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            double simDamage,
            bool boardCleared)
        {
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2 || actor == null || sim == null || boardCleared) return 0.0;
            List<Player> allies = FindLivingAllies(cs, actor);
            if (allies.Count == 0) return 0.0;

            double adj = 0.0;
            var allyPotentialDmgs = new List<double>(allies.Count);
            bool anyAllyDmg = false;
            for (int ai = 0; ai < allies.Count; ai++)
            {
                double d = EstimateAllyPotentialDamage(cs, allies[ai]);
                if (d > 0.0)
                {
                    allyPotentialDmgs.Add(d);
                    anyAllyDmg = true;
                }
            }

            // Team Vulnerable applied in this simulated sequence
            if (anyAllyDmg && sim.SimAddedVulnerable != null && sim.SimAddedVulnerable.Count > 0)
            {
                double maxEffHp = 0.0;
                foreach (Creature en in sim.SimAddedVulnerable)
                {
                    if (en != null && en.IsAlive && en.CurrentHp > 0
                        && !CoopIntentBlackboard5_320.IsEnemyDebuffCoveredByTeammate(cs, actor.NetId, en, false))
                    {
                        double ehp = en.CurrentHp + en.Block;
                        if (ehp > maxEffHp) maxEffHp = ehp;
                    }
                }
                if (maxEffHp > 0.0)
                {
                    adj += EvaluateTeamVulnerableBonusMulti(allyPotentialDmgs, maxEffHp, false) * 0.5;
                }
            }

            // Team Weak/StrengthLoss applied in this simulated sequence
            if (sim.SimEnemyStrengthDelta != null && sim.SimEnemyStrengthDelta.Count > 0)
            {
                var allySavedList = new List<double>(allies.Count);
                for (int ai = 0; ai < allies.Count; ai++)
                {
                    double allySaved = 0.0;
                    foreach (var kv in sim.SimEnemyStrengthDelta)
                    {
                        if (kv.Key == null || !kv.Key.IsAlive || kv.Value >= 0) continue;
                        double rawInc = EstimateEnemyIncomingToAlly(cs, allies[ai], kv.Key);
                        if (rawInc > 0.0)
                        {
                            allySaved += Math.Min(rawInc, Math.Abs(kv.Value) * 1.25);
                        }
                    }
                    if (allySaved > 0.0) allySavedList.Add(allySaved);
                }
                if (allySavedList.Count > 0)
                {
                    adj += EvaluateTeamWeakOrStrLossBonusMulti(allySavedList) * 0.5;
                }
            }

            return Math.Min(TerminalSynergyTotalCap, adj);
        }
    }
}
