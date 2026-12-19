using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.204 Task 2: Act 2 Elite Tactics for INFESTED_PRISM and CRUSHER + ROCKET.
    /// All enemy/power IDs and move mechanics are verified against sts2.dll IL.
    /// </summary>
    public static class Act2EliteTactics5_204
    {
        public static bool IsInfestedPrism(Creature c)
        {
            if (c == null || c.Monster == null) return false;
            if (c.Monster is InfestedPrism) return true;
            string mid = c.Monster.Id != null ? c.Monster.Id.Entry : "";
            return mid.IndexOf("INFESTED_PRISM", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsCrusher(Creature c)
        {
            if (c == null || c.Monster == null) return false;
            if (c.Monster is Crusher) return true;
            string mid = c.Monster.Id != null ? c.Monster.Id.Entry : "";
            return mid.IndexOf("CRUSHER", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsRocket(Creature c)
        {
            if (c == null || c.Monster == null) return false;
            if (c.Monster is Rocket) return true;
            string mid = c.Monster.Id != null ? c.Monster.Id.Entry : "";
            return mid.IndexOf("ROCKET", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static int GetEnemyEnrageAmount(Creature c)
        {
            if (c == null || !c.IsAlive || c.CurrentHp <= 0) return 0;
            return LearnedValueStore.GetPowerAmountExact(c, "ENRAGE_POWER", "EnragePower");
        }

        public static int GetEnemyVitalSparkAmount(Creature c)
        {
            if (c == null || !c.IsAlive || c.CurrentHp <= 0) return 0;
            return LearnedValueStore.GetPowerAmountExact(c, "VITAL_SPARK_POWER", "VitalSparkPower");
        }

        public static int GetEnemyVitalSparkOrEnrageAmount(Creature c)
        {
            if (c == null || !c.IsAlive || c.CurrentHp <= 0) return 0;
            int amt = GetEnemyVitalSparkAmount(c);
            if (amt <= 0) amt = GetEnemyEnrageAmount(c);
            return amt;
        }

        /// <summary>
        /// Pure function: evaluates penalty for playing a Skill against INFESTED_PRISM
        /// (VitalSparkPower / EnragePower) when incoming hits >= 1.
        /// </summary>
        public static double EvaluateInfestedPrismSkillPenalty(
            int incomingHits,
            int triggerAmt,
            int effectiveBlock,
            bool isSkill,
            bool isStrengthLossSkill,
            bool grantsIntangible,
            bool isAttackingTurn)
        {
            if (!isSkill || triggerAmt <= 0) return 0.0;
            if (isStrengthLossSkill || grantsIntangible) return 0.0;

            if (isAttackingTurn && incomingHits > 0)
            {
                int damageAdded = incomingHits * triggerAmt;
                if (effectiveBlock <= damageAdded)
                {
                    return -((damageAdded - effectiveBlock) * 6.0 + 18.0);
                }
                int netGain = effectiveBlock - damageAdded;
                if (netGain < 4) return -8.0;
                return 0.0;
            }

            // Non-attacking turn: pure block skill feeds stacks for 0 prevented damage this turn.
            if (effectiveBlock > 0) return -16.0;
            return 0.0;
        }

        /// <summary>
        /// Pure function: evaluates CRUSHER + ROCKET tactical adjustment.
        /// Accounts for CrabRagePower (survivor gains Strength + Block on partner death),
        /// Rocket Recharge (SleepIntent) / ChargeUp windows, and Crusher BugSting (multi-hit + Weak + Frail).
        /// </summary>
        public static double EvaluateCrusherRocketAdjustment(
            bool isAoe,
            bool appliesWeakOrStrLoss,
            bool targetsRocket,
            bool targetsCrusher,
            bool targetLethal,
            bool rocketSleeping,
            bool rocketCharging,
            bool crusherMultiAttacking,
            int crusherHp,
            int rocketHp,
            int incomingHitsFromTarget)
        {
            double adj = 0.0;
            bool bothAlive = crusherHp > 0 && rocketHp > 0;

            if (bothAlive && isAoe)
            {
                // AoE damages both evenly to avoid premature single-target CrabRage trigger
                // (sts2.dll PlatingPower decays by Players.Count per turn, not on hit).
                adj += 11.0;
            }

            if (appliesWeakOrStrLoss)
            {
                if (bothAlive) adj += 10.0;
                if (targetsCrusher && crusherMultiAttacking) adj += 8.0;
                if (targetsRocket && rocketCharging) adj += 6.0;
            }

            if (bothAlive)
            {
                if (targetLethal)
                {
                    int survivorHp = targetsRocket ? crusherHp : rocketHp;
                    if (survivorHp <= 35)
                    {
                        adj += 22.0; // Finish one when partner is already in kill range
                    }
                    else if (targetsRocket && crusherHp > 45)
                    {
                        adj -= 160.0; // Heavy penalty: killing Rocket while Crusher is high HP triggers deadly CrabRage
                    }
                    else
                    {
                        adj -= 45.0; // Avoid proccing CrabRage while partner is still healthy
                    }
                }
                else
                {
                    // Gate Rocket focus bonus: if Rocket is already much lower HP than Crusher, trim Crusher instead
                    // so we do not prematurely kill Rocket and trigger high-HP Crusher CrabRage.
                    bool rocketLowWhileCrusherHigh = (rocketHp <= 70 && crusherHp >= 90 && (double)rocketHp < (double)crusherHp * 0.65);
                    if (targetsRocket && (rocketCharging || rocketSleeping) && !rocketLowWhileCrusherHigh) adj += 9.0;
                    else if (targetsCrusher && rocketLowWhileCrusherHigh) adj += 12.0;
                    else if (targetsCrusher && crusherMultiAttacking && incomingHitsFromTarget >= 2) adj += 4.0;
                }
            }

            return adj;
        }

        private static bool IsStrengthLossOrIntangibleCard(CardModel card)
        {
            if (card == null || card.Id == null) return false;
            string u = card.Id.Entry.ToUpperInvariant();
            return u.IndexOf("PIERCING_WAIL", StringComparison.Ordinal) >= 0
                || u.IndexOf("DISARM", StringComparison.Ordinal) >= 0
                || u.IndexOf("MALAISE", StringComparison.Ordinal) >= 0
                || u.IndexOf("DARK_SHACKLES", StringComparison.Ordinal) >= 0
                || u.IndexOf("WRAITH_FORM", StringComparison.Ordinal) >= 0
                || u.IndexOf("APPARITION", StringComparison.Ordinal) >= 0;
        }

        private static void InspectEnemyIntent(Creature en, out int hits, out bool isSleeping, out bool isAttacking)
        {
            hits = 0;
            isSleeping = false;
            isAttacking = false;
            if (en == null || !en.IsAlive || en.Monster == null || en.Monster.NextMove == null) return;
            var intents = en.Monster.NextMove.Intents;
            if (intents == null) return;
            for (int i = 0; i < intents.Count; i++)
            {
                var intent = intents[i];
                if (intent is SleepIntent) isSleeping = true;
                var atk = intent as AttackIntent;
                if (atk != null)
                {
                    isAttacking = true;
                    int r = atk.Repeats > 0 ? atk.Repeats : 1;
                    hits += r;
                }
            }
        }

        public static double ScoreCardPlayAdjustment(CombatState cs, Player actor, CardModel card, Creature target)
        {
            if (cs == null || cs.Enemies == null || card == null) return 0.0;
            double adj = 0.0;

            // 1. INFESTED_PRISM
            Creature prism = null;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature en = cs.Enemies[i];
                if (en != null && en.IsAlive && en.CurrentHp > 0 && IsInfestedPrism(en))
                {
                    prism = en;
                    break;
                }
            }
            if (prism != null)
            {
                int triggerAmt = GetEnemyVitalSparkOrEnrageAmount(prism);
                if (triggerAmt <= 0) triggerAmt = 1; // InfestedPrism's signature VitalSpark/Enrage pressure
                int hits;
                bool sleeping, attacking;
                InspectEnemyIntent(prism, out hits, out sleeping, out attacking);

                bool isSkill = card.Type == CardType.Skill;
                int blk = 0;
                try
                {
                    if (card.DynamicVars != null && card.DynamicVars.Block != null)
                        blk = (int)Math.Round((double)card.DynamicVars.Block.BaseValue);
                }
                catch { }
                bool isStrLossOrIntang = IsStrengthLossOrIntangibleCard(card);
                bool grantsIntang = card.Id != null && (card.Id.Entry.ToUpperInvariant().IndexOf("WRAITH_FORM", StringComparison.Ordinal) >= 0 || card.Id.Entry.ToUpperInvariant().IndexOf("APPARITION", StringComparison.Ordinal) >= 0);

                adj += EvaluateInfestedPrismSkillPenalty(
                    hits, triggerAmt, blk, isSkill, isStrLossOrIntang, grantsIntang, attacking);
            }

            // 2. CRUSHER + ROCKET
            Creature crusher = null;
            Creature rocket = null;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature en = cs.Enemies[i];
                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                if (IsCrusher(en)) crusher = en;
                else if (IsRocket(en)) rocket = en;
            }
            if (crusher != null || rocket != null)
            {
                bool isAoe = card.TargetType == TargetType.AllEnemies;
                bool appliesWeakOrStrLoss = IsStrengthLossOrIntangibleCard(card);
                try
                {
                    if (!appliesWeakOrStrLoss && card.DynamicVars != null && card.DynamicVars.Weak != null && card.DynamicVars.Weak.BaseValue > 0)
                        appliesWeakOrStrLoss = true;
                }
                catch { }

                int cHits = 0; bool cSleep = false; bool cAtk = false;
                if (crusher != null) InspectEnemyIntent(crusher, out cHits, out cSleep, out cAtk);
                int rHits = 0; bool rSleep = false; bool rAtk = false;
                if (rocket != null) InspectEnemyIntent(rocket, out rHits, out rSleep, out rAtk);

                bool rCharging = rocket != null && rocket.Monster != null && rocket.Monster.NextMove != null
                    && (rocket.Monster.NextMove.StateId ?? "").IndexOf("CHARGE", StringComparison.OrdinalIgnoreCase) >= 0;

                double estDmg = 0.0;
                try
                {
                    if (target != null && card.Type == CardType.Attack)
                    {
                        estDmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, null, 0);
                    }
                    else if (card.DynamicVars != null && card.DynamicVars.Damage != null)
                    {
                        estDmg = (double)card.DynamicVars.Damage.BaseValue;
                    }
                }
                catch { }
                bool targetsRocket = target != null && target == rocket;
                bool targetsCrusher = target != null && target == crusher;
                bool targetLethal = target != null && estDmg >= (target.CurrentHp + Math.Max(0, target.Block));

                double rocketHpRatio = (rocket != null && rocket.MaxHp > 0) ? ((double)rocket.CurrentHp / rocket.MaxHp) : 1.0;
                double crusherHpRatio = (crusher != null && crusher.MaxHp > 0) ? ((double)crusher.CurrentHp / crusher.MaxHp) : 1.0;
                bool gateRocketFocus = (rocket != null && crusher != null && rocketHpRatio < 0.35 && crusherHpRatio > 0.40);

                adj += EvaluateCrusherRocketAdjustment(
                    isAoe,
                    appliesWeakOrStrLoss,
                    targetsRocket,
                    targetsCrusher,
                    targetLethal,
                    gateRocketFocus ? false : rSleep,
                    gateRocketFocus ? false : rCharging,
                    cHits >= 2,
                    crusher != null ? crusher.CurrentHp : 0,
                    rocket != null ? rocket.CurrentHp : 0,
                    targetsCrusher ? cHits : (targetsRocket ? rHits : 0));

                if (gateRocketFocus && !targetLethal)
                {
                    if (targetsCrusher) adj += 14.0;
                    else if (targetsRocket) adj -= 12.0;
                }
            }

            return adj;
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs, Player actor, double simDamage, int killCount, bool boardCleared)
        {
            return EvaluateLiveTerminalAdjustment(cs, actor, simDamage, killCount, boardCleared, null);
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs, Player actor, double simDamage, int killCount, bool boardCleared,
            LearnedValueStore.SimCombatOverlay sim)
        {
            if (cs == null || cs.Enemies == null) return 0.0;
            Creature crusher = null;
            Creature rocket = null;
            int aliveCount = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature en = cs.Enemies[i];
                if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                aliveCount++;
                if (IsCrusher(en)) crusher = en;
                else if (IsRocket(en)) rocket = en;
            }
            if ((crusher != null || rocket != null) && boardCleared)
            {
                return 45.0;
            }
            if (crusher != null && rocket != null && !boardCleared && aliveCount == 2)
            {
                if (sim != null)
                {
                    int cAddedBlk = sim.SimEnemyAddedBlock.ContainsKey(crusher) ? sim.SimEnemyAddedBlock[crusher] : 0;
                    int cSkittish = LearnedValueStore.GetSimSkittishBlock(crusher, sim);
                    int cExtra = sim.SimExtraDamage.ContainsKey(crusher) ? sim.SimExtraDamage[crusher] : 0;
                    int crusherSimHp = Math.Max(0, (crusher.CurrentHp + Math.Max(0, crusher.Block + cAddedBlk) + cSkittish) - cExtra);
                    int cDoom = LearnedValueStore.GetCreatureTotalDoom(crusher, sim);
                    int cPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(crusher, sim);
                    bool crusherDead = (crusherSimHp <= 0) || (cDoom + cPoison > 0 && crusherSimHp <= (cDoom + cPoison));

                    int rAddedBlk = sim.SimEnemyAddedBlock.ContainsKey(rocket) ? sim.SimEnemyAddedBlock[rocket] : 0;
                    int rSkittish = LearnedValueStore.GetSimSkittishBlock(rocket, sim);
                    int rExtra = sim.SimExtraDamage.ContainsKey(rocket) ? sim.SimExtraDamage[rocket] : 0;
                    int rocketSimHp = Math.Max(0, (rocket.CurrentHp + Math.Max(0, rocket.Block + rAddedBlk) + rSkittish) - rExtra);
                    int rDoom = LearnedValueStore.GetCreatureTotalDoom(rocket, sim);
                    int rPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(rocket, sim);
                    bool rocketDead = (rocketSimHp <= 0) || (rDoom + rPoison > 0 && rocketSimHp <= (rDoom + rPoison));

                    if (rocketDead && !crusherDead)
                    {
                        double crusherRatio = (crusher.MaxHp > 0) ? ((double)crusherSimHp / crusher.MaxHp) : 0.0;
                        if (crusherRatio > 0.35 || crusherSimHp > 45)
                        {
                            return -(300.0 + 200.0 * Math.Min(1.0, crusherRatio));
                        }
                    }
                    else if (crusherDead && !rocketDead)
                    {
                        double rocketRatio = (rocket.MaxHp > 0) ? ((double)rocketSimHp / rocket.MaxHp) : 0.0;
                        if (rocketRatio > 0.35 || rocketSimHp > 45)
                        {
                            return -(220.0 + 150.0 * Math.Min(1.0, rocketRatio));
                        }
                    }
                    return 0.0;
                }

                if (killCount == 1)
                {
                    int maxHp = Math.Max(crusher.CurrentHp, rocket.CurrentHp);
                    if (maxHp > 45) return -300.0;
                }
            }
            return 0.0;
        }
    }
}
