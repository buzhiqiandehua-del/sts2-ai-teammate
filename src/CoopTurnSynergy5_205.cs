using System;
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
        public static double EvaluateTeamVulnerableBonus(
            double allyPotentialDmg,
            double enemyEffHp,
            bool enemyAlreadyVulnerable)
        {
            if (allyPotentialDmg <= 0.0 || enemyEffHp <= 0.0) return 0.0;
            double bonus = 0.25 * Math.Min(allyPotentialDmg, enemyEffHp);
            if (enemyAlreadyVulnerable) bonus *= 0.25;
            return Math.Min(16.0, bonus);
        }

        public static double EvaluateTeamWeakOrStrLossBonus(
            double allyDmgSaved,
            double enemyRawIncomingToAlly)
        {
            if (allyDmgSaved <= 0.0 || enemyRawIncomingToAlly <= 0.0) return 0.0;
            return Math.Min(20.0, 0.55 * allyDmgSaved);
        }

        public static bool IsJointLethalTarget(
            double selfMaxBurst,
            double allyPotentialDmg,
            double enemyEffHp)
        {
            if (enemyEffHp <= 0.0 || allyPotentialDmg <= 0.0) return false;
            return selfMaxBurst < enemyEffHp && (selfMaxBurst + allyPotentialDmg) >= enemyEffHp;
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
            if (cs == null || cs.Players == null || actor == null) return null;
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
                        if (c.DynamicVars != null && c.DynamicVars.Damage != null)
                            d = Math.Max(0.0, (double)c.DynamicVars.Damage.BaseValue + str);
                    }
                    catch { }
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

        private static bool CardAppliesVulnerable(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.DynamicVars != null && card.DynamicVars.Vulnerable != null && card.DynamicVars.Vulnerable.BaseValue > 0)
                    return true;
            }
            catch { }
            string u = card.Id != null ? card.Id.Entry.ToUpperInvariant() : "";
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
            catch { }
            string u = card.Id != null ? card.Id.Entry.ToUpperInvariant() : "";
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
            if (cs == null || actor == null || card == null) return 0.0;
            Player ally = FindLivingAlly(cs, actor);
            if (ally == null) return 0.0;

            double adj = 0.0;
            double allyPotentialDmg = EstimateAllyPotentialDamage(cs, ally);

            // 1. Team-Aware Vulnerable
            if (CardAppliesVulnerable(card) && allyPotentialDmg > 0.0)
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
                if (vulnTgt != null && vulnTgt.IsAlive && vulnTgt.CurrentHp > 0)
                {
                    bool alreadyVuln = LearnedValueStore.HasPowerExact(vulnTgt, "VULNERABLE_POWER", "VulnerablePower");
                    double effHp = vulnTgt.CurrentHp + vulnTgt.Block;
                    adj += EvaluateTeamVulnerableBonus(allyPotentialDmg, effHp, alreadyVuln);
                }
            }

            // 2. Team-Aware Weak / StrengthLoss
            bool isWeak = CardAppliesWeak(card);
            int strLoss = CardStrengthLossAmount(card);
            if (isWeak || strLoss > 0)
            {
                Creature debuffTgt = (card.TargetType == TargetType.AllEnemies) ? null : target;
                double allyRawInc = EstimateEnemyIncomingToAlly(cs, ally, debuffTgt);
                if (allyRawInc > 0.0)
                {
                    double saved = 0.0;
                    if (isWeak) saved += allyRawInc * 0.25;
                    if (strLoss > 0) saved += Math.Min(allyRawInc, strLoss * 1.5);
                    adj += EvaluateTeamWeakOrStrLossBonus(saved, allyRawInc);
                }
            }

            // 3. Shared Focus & Joint Lethal
            if (card.Type == CardType.Attack && target != null && target.IsAlive && target.CurrentHp > 0 && allyPotentialDmg > 0.0)
            {
                double effHp = target.CurrentHp + target.Block;
                double selfBurst = EstimateSelfMaxBurst(actor);
                if (IsJointLethalTarget(selfBurst, allyPotentialDmg, effHp))
                {
                    double estDmg = 0.0;
                    try
                    {
                        if (card.DynamicVars != null && card.DynamicVars.Damage != null)
                            estDmg = (double)card.DynamicVars.Damage.BaseValue;
                    }
                    catch { }
                    adj += EvaluateJointLethalFocusBonus(estDmg, true);
                }
            }

            return adj;
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            double simDamage,
            bool boardCleared)
        {
            if (cs == null || actor == null || sim == null || boardCleared) return 0.0;
            Player ally = FindLivingAlly(cs, actor);
            if (ally == null) return 0.0;

            double adj = 0.0;
            double allyPotentialDmg = EstimateAllyPotentialDamage(cs, ally);

            // Team Vulnerable applied in this simulated sequence
            if (allyPotentialDmg > 0.0 && sim.SimAddedVulnerable != null && sim.SimAddedVulnerable.Count > 0)
            {
                double maxEffHp = 0.0;
                foreach (Creature en in sim.SimAddedVulnerable)
                {
                    if (en != null && en.IsAlive && en.CurrentHp > 0)
                    {
                        double ehp = en.CurrentHp + en.Block;
                        if (ehp > maxEffHp) maxEffHp = ehp;
                    }
                }
                if (maxEffHp > 0.0)
                {
                    adj += EvaluateTeamVulnerableBonus(allyPotentialDmg, maxEffHp, false) * 0.5;
                }
            }

            // Team Weak/StrengthLoss applied in this simulated sequence
            if (sim.SimEnemyStrengthDelta != null && sim.SimEnemyStrengthDelta.Count > 0)
            {
                double totalSaved = 0.0;
                double totalRaw = 0.0;
                foreach (var kv in sim.SimEnemyStrengthDelta)
                {
                    if (kv.Key == null || !kv.Key.IsAlive || kv.Value >= 0) continue;
                    double rawInc = EstimateEnemyIncomingToAlly(cs, ally, kv.Key);
                    if (rawInc > 0.0)
                    {
                        totalRaw += rawInc;
                        totalSaved += Math.Min(rawInc, Math.Abs(kv.Value) * 1.25);
                    }
                }
                if (totalSaved > 0.0)
                {
                    adj += EvaluateTeamWeakOrStrLossBonus(totalSaved, totalRaw) * 0.5;
                }
            }

            return adj;
        }
    }
}
