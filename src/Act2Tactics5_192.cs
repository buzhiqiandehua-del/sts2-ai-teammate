// Directive #5.192 Task 1 - Act-2 "six killers" combat tactics.
//
// Ground truth: read-only reflection against sts2.dll (tests/probe_5_192_ids.cs, output
// scratch/bin/probe5192ids.out) verified the exact IDs used below:
//   MONSTER.ENTOMANCER       / POWER.PERSONAL_HIVE_POWER
//   MONSTER.THE_OBSCURA, MONSTER.PARAFRIGHT / POWER.ILLUSION_POWER
//   MONSTER.EXOSKELETON      / POWER.HARD_TO_KILL_POWER
//   MONSTER.TUNNELER         / POWER.BURROWED_POWER
//   ENCOUNTER.CHOMPERS_NORMAL (MONSTER.CHOMPER)
//   MONSTER.HUNTER_KILLER    / POWER.TENDER_POWER (drains OUR Str/Dex per card; enemy does not grow)
// Mechanics themselves were verified by the #5.177 IL probes recorded in Act2HiveSemantics.cs.
//
// This file is Godot-free for the pure helpers so the offline suite can assert exact ordering.
// The live bridge only reads Creature/Power/Sim state and never writes game state.

using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    public static class Act2Tactics5_192
    {
        // Exact sts2.dll entries (reflection-verified, see header).
        public const string ID_ENTOMANCER = "ENTOMANCER";
        public const string ID_PERSONAL_HIVE = "PERSONAL_HIVE_POWER";
        public const string ID_OBSCURA = "THE_OBSCURA";
        public const string ID_PARAFRIGHT = "PARAFRIGHT";
        public const string ID_ILLUSION = "ILLUSION_POWER";
        public const string ID_EXOSKELETON = "EXOSKELETON";
        public const string ID_HARD_TO_KILL = "HARD_TO_KILL_POWER";
        public const string ID_TUNNELER = "TUNNELER";
        public const string ID_BURROWED = "BURROWED_POWER";
        public const string ID_CHOMPER = "CHOMPER";
        public const string ID_HUNTER_KILLER = "HUNTER_KILLER";

        // ------------------------------------------------------------------------------------
        // 1. ENTOMANCER - every unblocked hit shoves `Amount` Dazed into the draw pile.
        // ------------------------------------------------------------------------------------
        /// <summary>
        /// Score delta for hitting a PersonalHive body. Cheap multi-hit "scrape" damage is punished
        /// by hits x layers; a genuine high-single-hit burst keeps most of its value; non-Attack
        /// damage (poison / orb / Doom / Power) pays zero Dazed tax.
        /// </summary>
        public static double HivePollutionPenalty(int hits, int layers, double perHitDamage, int cost, bool isAttack)
        {
            if (!isAttack || hits <= 0 || layers <= 0) return 0.0;
            double dazed = (double)hits * layers;
            double penalty = dazed * 5.5;
            if (cost <= 1 && perHitDamage < 9.0) penalty += 9.0;   // low-cost scrape is the worst case
            if (hits <= 2 && perHitDamage >= 14.0) penalty *= 0.45; // high single-hit burst is the answer
            return -Math.Min(70.0, penalty);
        }

        /// <summary>Non-Attack output sidesteps PERSONAL_HIVE_POWER entirely.</summary>
        public static double NonAttackOutputBonus(string idUpper, bool isAttack)
        {
            if (isAttack || string.IsNullOrEmpty(idUpper)) return 0.0;
            if (idUpper.Contains("POISON") || idUpper.Contains("DOOM") || idUpper.Contains("ORB")
                || idUpper.Contains("DARK") || idUpper.Contains("LIGHTNING") || idUpper.Contains("POWER")
                || idUpper.Contains("RITUAL") || idUpper.Contains("HEX"))
                return 12.0;
            return 0.0;
        }

        // ------------------------------------------------------------------------------------
        // 2. THE_OBSCURA + PARAFRIGHT - a killed illusion burns one enemy turn reviving.
        // ------------------------------------------------------------------------------------
        /// <summary>
        /// High-threat window: from T2 on, an intent of 17+ (or any already-grown Strength) means the
        /// Parafright is about to out-scale the fight - killing it is worth the revive turn.
        /// </summary>
        public static bool IsHighThreatIllusion(int turn, double intentDamage, int strengthGain)
        {
            return turn >= 2 && (intentDamage >= 17.0 || strengthGain > 0);
        }

        /// <summary>Only a kill NOW cashes the revive window; a chip on the add is still a waste.</summary>
        public static double IllusionKillBonus(bool isParafright, bool killable, bool highThreat)
        {
            return isParafright && killable && highThreat ? 38.0 : 0.0;
        }

        /// <summary>Keep the tempo on the leader instead of farming an endless puppet.</summary>
        public static double LeaderTempoBonus(bool isLeader, int turn)
        {
            if (!isLeader) return 0.0;
            return Math.Min(18.0, 8.0 + Math.Max(0, turn) * 2.0);
        }

        // ------------------------------------------------------------------------------------
        // 3. EXOSKELETON - HardToKillPower caps EACH damage instance at Amount (9 in live play).
        // ------------------------------------------------------------------------------------
        public static double CappedPerHit(double perHit, int cap)
        {
            if (cap <= 0) return Math.Max(0.0, perHit);
            return Math.Min(Math.Max(0.0, perHit), (double)cap);
        }

        /// <summary>
        /// A 30-damage single hit throws 21 away against a 9 cap; a 4x5 spread uses all 20.
        /// The live estimator already truncates via EstimateCardEffectiveDamage - this is the
        /// explicit ordering nudge that makes the beam choose the capped-efficient card.
        /// </summary>
        public static double HardToKillBias(double perHit, int hits, int cap, int cost)
        {
            if (cap <= 0 || hits <= 0) return 0.0;
            double waste = Math.Max(0.0, perHit - cap) * hits;
            double bias = -Math.Min(30.0, waste * 0.5) - Math.Max(0, cost - 1) * 2.0;
            if (perHit <= cap && hits >= 2) bias += 8.0 + Math.Min(8.0, hits * 1.5);
            else if (perHit <= cap && hits == 1 && cost <= 1) bias += 3.0;
            return bias;
        }

        // ------------------------------------------------------------------------------------
        // 4. TUNNELER - burrow keeps block across turns; breaking ALL of it stuns.
        // ------------------------------------------------------------------------------------
        /// <summary>
        /// Burrowed: defend first, then grind the shell; a killing block break is worth much more
        /// than its damage, and once DIZZY lands the full burst is free. T2 (before burrow) is the
        /// buff turn - race damage instead of blocking.
        /// </summary>
        public static double TunnelerBias(bool burrowed, bool stunned, bool isAttack, bool isBlock,
            double incoming, double blockLeft, double damage, int cost, int turn,
            bool breaksNow, bool breaksThisTurn)
        {
            if (stunned) return isAttack && damage >= 8.0 ? 14.0 : 0.0;
            double adj = 0.0;
            if (burrowed)
            {
                if (isBlock) adj += Math.Min(22.0, incoming * 0.35);
                if (breaksNow) adj += 34.0 + Math.Min(12.0, incoming * 0.3);
                else if (breaksThisTurn) adj += 10.0;
                else if (isAttack && damage < blockLeft * 0.4 && cost >= 2) adj -= 12.0;
            }
            else if (turn == 2 && isAttack)
            {
                adj += 8.0;   //强化回合：全力抢伤害
            }
            return adj;
        }

        // ------------------------------------------------------------------------------------
        // 5. CHOMPERS_NORMAL - two bodies that must be killed one at a time.
        // ------------------------------------------------------------------------------------
        /// <summary>
        /// Focus the weaker / higher-threat Chomper. AoE "even spreading" is punished unless it
        /// actually finishes the focused body this card.
        /// </summary>
        public static double ChomperFocusBias(int aliveChompers, bool aoe, double targetEffHp,
            double lowestEffHp, bool killNow)
        {
            if (aliveChompers < 2) return 0.0;
            double adj = 0.0;
            if (aoe && !killNow) adj -= 14.0;
            if (killNow && targetEffHp <= lowestEffHp + 0.01) adj += 26.0;
            else if (targetEffHp > lowestEffHp * 1.5 + 1.0) adj -= 8.0;
            return adj;
        }

        // ------------------------------------------------------------------------------------
        // 6. HUNTER_KILLER - steady, non-scaling damage: block first, grind second.
        // ------------------------------------------------------------------------------------
        /// <summary>Steady anti-kill stance: value Block against the telegraphed hit, never sell HP.</summary>
        public static double HunterKillerDefenseBias(double incoming, double actorBlockPlusEff,
            double damage, bool isBlock, bool isAttack, double hpRatio)
        {
            double adj = 0.0;
            if (isBlock) adj += Math.Min(20.0, incoming * 0.32);
            if (actorBlockPlusEff >= incoming && damage > 0.0) adj += 4.0;
            if (isAttack && hpRatio < 0.55 && actorBlockPlusEff < incoming * 0.5) adj -= 10.0;
            return adj;
        }

        // ====================================================================================
        //  Live bridge: reads state, returns one score delta. Never writes game state.
        // ====================================================================================
        public static double ScoreAdjustment(MegaCrit.Sts2.Core.Combat.CombatState cs, Player actor,
            CardModel card, Creature target, LearnedValueStore.SimCombatOverlay sim,
            double effDamage, double effBlock, int hits, int cost, string idUpper)
        {
            try
            {
                if (card == null || target == null) return 0.0;
                if (hits <= 0) hits = 1;
                bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                bool isBlock = !isAttack && effBlock > 0.0;
                bool isAoe = card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
                string monster = Act2HiveMonsterRegistry.MonsterTypeName(target);
                int turn = 0;
                try { if (actor != null && actor.PlayerCombatState != null) turn = actor.PlayerCombatState.TurnNumber; }
                catch { turn = 0; }
                double incoming = 0.0;
                try { incoming = LearnedValueStore.GetEnemyIntentIncoming(cs, target, actor); }
                catch { incoming = 0.0; }
                bool stunned = Act2HiveSemantics.IsSimStunned(target, sim);
                if (stunned) incoming = 0.0;

                double targetBlock = 0.0;
                try
                {
                    targetBlock = Math.Max(0, target.Block);
                    int added = 0, dealt = 0;
                    if (sim != null && target != null)
                    {
                        if (sim.SimEnemyAddedBlock.TryGetValue(target, out added)) targetBlock += added;
                        if (sim.SimExtraDamage.TryGetValue(target, out dealt)) targetBlock -= dealt;
                    }
                }
                catch { targetBlock = 0.0; }
                targetBlock = Math.Max(0.0, targetBlock);
                double targetEffHp = Math.Max(0.0, target.CurrentHp) + targetBlock;
                bool killable = isAttack && effDamage >= targetEffHp;
                double perHit = effDamage / Math.Max(1, hits);
                double adj = 0.0;

                // 1. ENTOMANCER
                int hive = LearnedValueStore.GetPowerAmountExact(target, ID_PERSONAL_HIVE, "PersonalHivePower");
                if (hive > 0 || string.Equals(monster, ID_ENTOMANCER, StringComparison.Ordinal))
                {
                    int layers = hive > 0 ? hive : 1;
                    adj += HivePollutionPenalty(hits, layers, perHit, cost, isAttack);
                    adj += NonAttackOutputBonus(idUpper, isAttack);
                }

                // 2. THE_OBSCURA / PARAFRIGHT
                bool isAdd = string.Equals(monster, ID_PARAFRIGHT, StringComparison.Ordinal)
                    || LearnedValueStore.HasPowerExact(target, ID_ILLUSION, "IllusionPower");
                bool isLeader = string.Equals(monster, ID_OBSCURA, StringComparison.Ordinal);
                if (isAdd || isLeader)
                {
                    int strength = LearnedValueStore.GetPowerAmountExact(target, "STRENGTH", "Strength");
                    if (sim != null)
                    {
                        int sd = 0;
                        try { if (sim.SimEnemyStrengthDelta.TryGetValue(target, out sd)) strength += sd; }
                        catch { }
                    }
                    bool highThreat = IsHighThreatIllusion(turn, incoming, strength);
                    adj += IllusionKillBonus(isAdd, killable, highThreat);
                    adj += LeaderTempoBonus(isLeader, turn);
                }

                // 3. EXOSKELETON
                int hardCap = LearnedValueStore.GetPowerAmountExact(target, ID_HARD_TO_KILL, "HardToKillPower");
                if (hardCap > 0 && isAttack && effDamage > 0.0)
                    adj += HardToKillBias(perHit, hits, hardCap, cost);

                // 4. TUNNELER
                if (string.Equals(monster, ID_TUNNELER, StringComparison.Ordinal)
                    || LearnedValueStore.HasPowerExact(target, ID_BURROWED, "BurrowedPower"))
                {
                    bool burrowed = LearnedValueStore.HasPowerExact(target, ID_BURROWED, "BurrowedPower");
                    bool broken = false;
                    if (sim != null)
                    {
                        try { broken = sim.SimBurrowedBroken.Contains(target); }
                        catch { broken = false; }
                    }
                    double rest = 0.0;
                    try { rest = Math.Max(0.0, LearnedValueStore.EstimatePlayableAttackDamage(actor, target, sim) - effDamage); }
                    catch { rest = 0.0; }
                    adj += TunnelerBias(burrowed, stunned || broken, isAttack, isBlock,
                        incoming, targetBlock, effDamage, cost, turn,
                        effDamage >= targetBlock, effDamage + rest >= targetBlock);
                }

                // 5. CHOMPER
                if (string.Equals(monster, ID_CHOMPER, StringComparison.Ordinal) && cs != null && cs.Enemies != null)
                {
                    int aliveChompers = 0;
                    double lowest = double.MaxValue;
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (!string.Equals(Act2HiveMonsterRegistry.MonsterTypeName(e), ID_CHOMPER, StringComparison.Ordinal)) continue;
                        aliveChompers++;
                        double hp = Math.Max(0.0, e.CurrentHp);
                        if (sim != null)
                        {
                            int dmg = 0;
                            try { if (sim.SimExtraDamage.TryGetValue(e, out dmg)) hp -= dmg; }
                            catch { }
                        }
                        lowest = Math.Min(lowest, hp);
                    }
                    if (lowest == double.MaxValue) lowest = targetEffHp;
                    adj += ChomperFocusBias(aliveChompers, isAoe, targetEffHp, lowest, killable);
                }

                // 6. HUNTER_KILLER
                if (string.Equals(monster, ID_HUNTER_KILLER, StringComparison.Ordinal))
                {
                    double actorBlock = 0.0;
                    try { if (actor != null && actor.Creature != null) actorBlock += Math.Max(0.0, actor.Creature.Block); }
                    catch { }
                    if (sim != null) actorBlock += Math.Max(0.0, sim.SimActorBlock);
                    double hpRatio = 1.0;
                    try
                    {
                        if (actor != null && actor.Creature != null && actor.Creature.MaxHp > 0)
                            hpRatio = Math.Max(0.0, Math.Min(1.0, (double)actor.Creature.CurrentHp / actor.Creature.MaxHp));
                    }
                    catch { }
                    adj += HunterKillerDefenseBias(incoming, actorBlock + effBlock, effDamage, isBlock,
                        isAttack, hpRatio);
                }
                return adj;
            }
            catch { return 0.0; }
        }
    }
}
