using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.205 Task 2: Multi-Turn Discounted Valuation for Scaling Powers.
    /// Prevents single-turn Beam Search myopia by discounting long-term scaling Powers
    /// across expected remaining turns in Elite/Boss fights, while strictly gating
    /// out lethal/fatal turns and board-clear turns.
    /// </summary>
    public static class ScalingHorizonPolicy5_205
    {
        public static int EstimateExpectedRemainingTurns(int totalEnemyEffHp, int roomTier, int currentTurn)
        {
            if (totalEnemyEffHp <= 0) return 0;
            int cap = roomTier >= 2 ? 9 : (roomTier == 1 ? 6 : 3);
            int estFromHp = (int)Math.Ceiling(totalEnemyEffHp / 45.0);
            int raw = Math.Max(1, Math.Min(cap, estFromHp));
            if (currentTurn > 3)
            {
                int decay = (currentTurn - 3) / 2;
                raw = Math.Max(1, raw - decay);
            }
            return raw;
        }

        public static double ComputeDiscountSum(int remainingTurns)
        {
            if (remainingTurns <= 1) return 0.0;
            double sum = 0.0;
            double gamma = 0.78;
            double w = 1.0;
            int steps = Math.Min(remainingTurns - 1, 8);
            for (int i = 0; i < steps; i++)
            {
                sum += w;
                w *= gamma;
            }
            return sum;
        }

        public static double GetCoreScalingPerTurnValue(string cardIdEntry, bool isPowerCard)
        {
            if (string.IsNullOrEmpty(cardIdEntry)) return isPowerCard ? 6.5 : 0.0;
            string u = cardIdEntry.ToUpperInvariant();

            // High-impact core scaling powers across all 6 classes
            if (u.IndexOf("ECHO_FORM", StringComparison.Ordinal) >= 0
                || u.IndexOf("CORRUPTION", StringComparison.Ordinal) >= 0
                || u.IndexOf("DEMON_FORM", StringComparison.Ordinal) >= 0
                || u.IndexOf("APOTHEOSIS", StringComparison.Ordinal) >= 0)
                return 14.5;

            if (u.IndexOf("WRAITH_FORM", StringComparison.Ordinal) >= 0
                || u.IndexOf("ACCELERANT", StringComparison.Ordinal) >= 0
                || u.IndexOf("NOXIOUS_FUMES", StringComparison.Ordinal) >= 0
                || u.IndexOf("AFTER_IMAGE", StringComparison.Ordinal) >= 0
                || u.IndexOf("DARK_EMBRACE", StringComparison.Ordinal) >= 0
                || u.IndexOf("BARRICADE", StringComparison.Ordinal) >= 0)
                return 12.0;

            if (u.IndexOf("ENVENOM", StringComparison.Ordinal) >= 0
                || u.IndexOf("ELECTRODYNAMICS", StringComparison.Ordinal) >= 0
                || u.IndexOf("CAPACITOR", StringComparison.Ordinal) >= 0
                || u.IndexOf("BIASED_COGNITION", StringComparison.Ordinal) >= 0
                || u.IndexOf("COVERING_FIRE", StringComparison.Ordinal) >= 0
                || u.IndexOf("SERRATED_ARROWS", StringComparison.Ordinal) >= 0
                || u.IndexOf("SONG_PATH", StringComparison.Ordinal) >= 0
                || u.IndexOf("VIOLENT_CHORD", StringComparison.Ordinal) >= 0)
                return 11.0;

            if (u.IndexOf("DEFRAGMENT", StringComparison.Ordinal) >= 0
                || u.IndexOf("FOOTWORK", StringComparison.Ordinal) >= 0
                || u.IndexOf("ACCURACY", StringComparison.Ordinal) >= 0
                || u.IndexOf("FEEL_NO_PAIN", StringComparison.Ordinal) >= 0
                || u.IndexOf("CREATIVE_AI", StringComparison.Ordinal) >= 0
                || u.IndexOf("A_THOUSAND_CUTS", StringComparison.Ordinal) >= 0
                || u.IndexOf("WELL_LAID_PLANS", StringComparison.Ordinal) >= 0
                || u.IndexOf("LOOP", StringComparison.Ordinal) >= 0
                || u.IndexOf("MAYHEM", StringComparison.Ordinal) >= 0)
                return 9.8;

            if (u.IndexOf("INFLAME", StringComparison.Ordinal) >= 0
                || u.IndexOf("PHANTOM_BLADES", StringComparison.Ordinal) >= 0
                || u.IndexOf("INFINITE_BLADES", StringComparison.Ordinal) >= 0
                || u.IndexOf("EVOLVE", StringComparison.Ordinal) >= 0
                || u.IndexOf("FIRE_BREATHING", StringComparison.Ordinal) >= 0
                || u.IndexOf("HEATSINKS", StringComparison.Ordinal) >= 0
                || u.IndexOf("STORM", StringComparison.Ordinal) >= 0
                || u.IndexOf("AIM_POWER", StringComparison.Ordinal) >= 0
                || u.IndexOf("IMPALED_POWER", StringComparison.Ordinal) >= 0
                || u.IndexOf("SOVEREIGN", StringComparison.Ordinal) >= 0
                || u.IndexOf("STARLIGHT", StringComparison.Ordinal) >= 0
                || u.IndexOf("FORGE", StringComparison.Ordinal) >= 0
                || u.IndexOf("DOOM", StringComparison.Ordinal) >= 0
                || u.IndexOf("OSTY", StringComparison.Ordinal) >= 0
                || u.IndexOf("SOUL", StringComparison.Ordinal) >= 0
                || u.IndexOf("RHYTHM", StringComparison.Ordinal) >= 0
                || u.IndexOf("CRESCENDO", StringComparison.Ordinal) >= 0)
                return 8.8;

            if (isPowerCard) return 6.5;
            return 0.0;
        }

        public static double EvaluateScalingPowerHorizonBonus(
            double perTurnValue,
            int remainingTurns,
            int currentTurn,
            bool boardCleared,
            bool causesSelfOrAllyLethal,
            int roomTier = 1,
            double netIncoming = 0.0,
            double selfHpRatio = 1.0)
        {
            if (roomTier <= 0) return 0.0; // #5.206: Normal rooms never trade HP for long-term scaling
            if (boardCleared || causesSelfOrAllyLethal || remainingTurns <= 1 || perTurnValue <= 0.0)
                return 0.0;

            double discount = ComputeDiscountSum(remainingTurns);
            if (discount <= 0.0) return 0.0;
            double turnMult = currentTurn <= 3 ? 1.25 : 0.85;
            double val = Math.Min(18.0, perTurnValue * discount * turnMult);
            if (netIncoming > 10.0 || selfHpRatio < 0.55)
            {
                val *= 0.4;
            }
            return val;
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            double netIncoming,
            bool boardCleared)
        {
            if (cs == null || actor == null || sim == null || boardCleared) return 0.0;
            if (sim.SimPowersPlayedCount <= 0) return 0.0;

            bool selfLethal = actor.Creature != null && actor.Creature.CurrentHp > 0
                && netIncoming >= actor.Creature.CurrentHp
                && !sim.SimActorIntangible
                && !LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower")
                && LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") <= 0;
            if (selfLethal) return 0.0;

            int roomTier = 0;
            try
            {
                var room = cs.RunState != null ? cs.RunState.CurrentRoom : null;
                if (room != null)
                {
                    if (room.RoomType == RoomType.Boss) roomTier = 2;
                    else if (room.RoomType == RoomType.Elite) roomTier = 1;
                }
            }
            catch { }
            if (roomTier <= 0) return 0.0;

            int totalEnemyEffHp = 0;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en != null && en.IsAlive && en.CurrentHp > 0)
                        totalEnemyEffHp += en.CurrentHp + en.Block;
                }
            }
            if (totalEnemyEffHp <= 0) return 0.0;

            double selfHpRatio = 1.0;
            if (actor.Creature != null && actor.Creature.MaxHp > 0)
                selfHpRatio = (double)actor.Creature.CurrentHp / actor.Creature.MaxHp;

            int remTurns = EstimateExpectedRemainingTurns(totalEnemyEffHp, roomTier, cs.RoundNumber);
            double perTurnVal = sim.SimScalingPowerValueSum > 0.0 ? sim.SimScalingPowerValueSum : (sim.SimPowersPlayedCount * 7.5);
            return EvaluateScalingPowerHorizonBonus(perTurnVal, remTurns, cs.RoundNumber, false, false, roomTier, netIncoming, selfHpRatio);
        }

        public static double ScoreCardPlayAdjustment(CombatState cs, Player actor, CardModel card)
        {
            if (cs == null || actor == null || card == null || card.Type != CardType.Power) return 0.0;

            int roomTier = 0;
            try
            {
                var room = cs.RunState != null ? cs.RunState.CurrentRoom : null;
                if (room != null)
                {
                    if (room.RoomType == RoomType.Boss) roomTier = 2;
                    else if (room.RoomType == RoomType.Elite) roomTier = 1;
                }
            }
            catch { }
            if (roomTier <= 0) return 0.0;

            string id = card.Id != null ? card.Id.Entry : "";
            double perTurn = GetCoreScalingPerTurnValue(id, true);
            if (perTurn <= 0.0) return 0.0;

            int totalEnemyEffHp = 0;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature en = cs.Enemies[i];
                    if (en != null && en.IsAlive && en.CurrentHp > 0)
                        totalEnemyEffHp += en.CurrentHp + en.Block;
                }
            }
            if (totalEnemyEffHp <= 0) return 0.0;

            int remTurns = EstimateExpectedRemainingTurns(totalEnemyEffHp, roomTier, cs.RoundNumber);
            // Check if actor is already facing fatal raw damage without block
            bool emergency = false;
            double netInc = 0.0;
            try
            {
                double rawInc = CoopTurnSynergy5_205.EstimateEnemyIncomingToAlly(cs, actor, null);
                int curBlk = actor.Creature != null ? actor.Creature.Block : 0;
                netInc = Math.Max(0.0, rawInc - curBlk);
                if (actor.Creature != null && rawInc >= actor.Creature.CurrentHp + curBlk)
                    emergency = true;
            }
            catch { }

            double selfHpRatio = 1.0;
            if (actor.Creature != null && actor.Creature.MaxHp > 0)
                selfHpRatio = (double)actor.Creature.CurrentHp / actor.Creature.MaxHp;

            return EvaluateScalingPowerHorizonBonus(perTurn, remTurns, cs.RoundNumber, false, emergency, roomTier, netInc, selfHpRatio) * 0.5;
        }
    }
}
