using System;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.200 & #5.201: sts2.dll IL-verified tactics for Act 2 Bosses:
    /// - KNOWLEDGE_DEMON (957 HP): 3-round CurseOfKnowledge (Disintegration vs MindRot / Sloth / WasteAway) + DPS race.
    /// - THE_INSATIABLE (818 HP): SandpitPower countdown + cost-aware FRANTIC_ESCAPE control.
    /// - DECIMILLIPEDE (3 segments w/ ReattachPower): balanced HP trimming, emergency survival kill, Strength-reset kill.
    /// </summary>
    public static class Act2BossTactics5_200
    {
        public static string NormalizeMonsterId(Creature c)
        {
            if (c == null) return "";
            try
            {
                if (c.Monster != null && c.Monster.Id != null && c.Monster.Id.Entry != null)
                    return c.Monster.Id.Entry.Trim().ToUpperInvariant();
            }
            catch { }
            return "";
        }

        public static bool IsKnowledgeDemon(Creature c)
        {
            return NormalizeMonsterId(c).Contains("KNOWLEDGE_DEMON");
        }

        public static bool IsTheInsatiable(Creature c)
        {
            return NormalizeMonsterId(c).Contains("THE_INSATIABLE");
        }

        public static bool IsDecimillipedeSegment(Creature c)
        {
            return NormalizeMonsterId(c).Contains("DECIMILLIPEDE");
        }

        public static bool IsDecimillipedeReviving(Creature c)
        {
            if (c == null || !IsDecimillipedeSegment(c)) return false;
            if (!c.IsAlive || c.CurrentHp <= 0) return true;
            try
            {
                if (c.Powers != null)
                {
                    for (int i = 0; i < c.Powers.Count; i++)
                    {
                        var p = c.Powers[i];
                        if (p == null) continue;
                        if (p.GetType().Name.IndexOf("ReattachPower", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var prop = p.GetType().GetProperty("IsReviving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (prop != null)
                            {
                                object v = prop.GetValue(p, null);
                                if (v is bool && (bool)v) return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// #5.201 Task 1: KnowledgeDemon 3-round CurseOfKnowledge choice scorer (pure, unit-testable):
        ///   R1: Disintegration (damage) vs MindRot (less draw)
        ///   R2: Disintegration vs Sloth (max 3 cards/turn)
        ///   R3: Disintegration vs WasteAway/Amnesia (-1 max energy)
        /// </summary>
        public static double ScoreKnowledgeDemonCurseOption(
            string normToken,
            bool defenseSufficient,
            double hpRatio,
            bool highCostDeck)
        {
            string u = (normToken ?? "").Trim().ToUpperInvariant();
            if (u == "DISINTEGRATION")
            {
                if (hpRatio <= 0.25) return 15.0;
                if (!defenseSufficient && hpRatio < 0.60) return 20.0;
                return 60.0;
            }
            if (u == "MIND_ROT")
            {
                return (!defenseSufficient && hpRatio < 0.60) ? 60.0 : 20.0;
            }
            if (u == "SLOTH")
            {
                return (hpRatio <= 0.30 || highCostDeck) ? 70.0 : 20.0;
            }
            if (u == "WASTE_AWAY" || u == "AMNESIA")
            {
                return (hpRatio <= 0.25) ? 75.0 : 15.0;
            }
            return 0.0;
        }

        public static double ScoreKnowledgeDemonCurseChoice(CombatState cs, Player actor, CardModel card)
        {
            if (cs == null || card == null || card.Id == null) return 0.0;
            bool hasKd = false;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    if (IsKnowledgeDemon(cs.Enemies[i])) { hasKd = true; break; }
                }
            }
            if (!hasKd) return 0.0;

            string u = SilentCardClassifier.NormalizeCardIdToken(card.Id.Entry);
            if (u != "DISINTEGRATION" && u != "MIND_ROT" && u != "SLOTH" && u != "WASTE_AWAY" && u != "AMNESIA")
                return 0.0;

            double hpRatio = 1.0;
            if (actor != null && actor.Creature != null && actor.Creature.MaxHp > 0)
            {
                hpRatio = (double)actor.Creature.CurrentHp / actor.Creature.MaxHp;
            }
            int nonBasicDef = 0;
            int totalCards = 0;
            double costSum = 0.0;
            if (actor != null && actor.Deck != null && actor.Deck.Cards != null)
            {
                var cards = actor.Deck.Cards;
                totalCards = cards.Count;
                for (int i = 0; i < cards.Count; i++)
                {
                    var dc = cards[i];
                    if (dc == null || dc.Id == null) continue;
                    string du = SilentCardClassifier.NormalizeCardIdToken(dc.Id.Entry);
                    try
                    {
                        if (dc.EnergyCost != null) costSum += Math.Max(0, dc.EnergyCost.Canonical);
                    }
                    catch { }
                    if (dc.Type == CardType.Skill && !du.StartsWith("DEFEND", StringComparison.Ordinal))
                    {
                        if (dc.GainsBlock || du.Contains("BLOCK") || du.Contains("BLUR") || du.Contains("LEG_SWEEP")
                            || du.Contains("FLAME_BARRIER") || du.Contains("IMPERVIOUS") || du.Contains("GLACIER")
                            || du.Contains("BODYGUARD") || du.Contains("CHARGE_BATTERY"))
                        {
                            nonBasicDef++;
                        }
                    }
                }
            }
            bool defenseSufficient = (nonBasicDef >= 3 || (totalCards > 0 && (double)nonBasicDef / totalCards >= 0.16)) && hpRatio >= 0.45;
            bool highCostDeck = totalCards > 0 && (costSum / totalCards) >= 1.45;
            return ScoreKnowledgeDemonCurseOption(u, defenseSufficient, hpRatio, highCostDeck);
        }

        /// <summary>
        /// #5.201 Task 2: Cost-aware FRANTIC_ESCAPE control against THE_INSATIABLE.
        ///   - Sandpit <= 1: +65 - cost*6 (must play lowest-cost copy to survive)
        ///   - Sandpit >= 2: no urgent +28; only tiny fallback when cost <= 1, penalize cost >= 2
        /// </summary>
        public static double ScoreFranticEscape(int sandpitTurnsLeft, int cardCost)
        {
            int c = Math.Max(0, cardCost);
            if (sandpitTurnsLeft == 1)
            {
                return 5000.0 - c * 10.0;
            }
            if (sandpitTurnsLeft == 2 && c <= 2)
            {
                return 35.0 - c * 6.0;
            }
            if (c <= 1)
            {
                return 4.0 - c * 2.0;
            }
            return -6.0 * (c - 1);
        }

        /// <summary>
        /// #5.201 Task 3: DECIMILLIPEDE target & phase evaluation (pure, unit-testable):
        ///   1) Emergency survival -> prioritize killing an attacking segment (+55)
        ///   2) High Strength (>= 3) -> prioritize killing to reset Strength to 0 on revive (+42 + 4*Str)
        ///   3) Normal phase -> even HP trimming (favor highest-HP segment +14, avoid premature kill -22)
        /// </summary>
        public static double EvaluateDecimillipedeTargetPure(
            int targetHp,
            int maxAliveHp,
            int targetStrength,
            bool emergencySurvival,
            bool isKill,
            bool allSegmentsCleared)
        {
            if (allSegmentsCleared) return 120.0;
            if (emergencySurvival)
            {
                return isKill ? 55.0 : 15.0;
            }
            if (targetStrength >= 3)
            {
                return isKill ? (42.0 + targetStrength * 4.0) : (targetStrength * 2.5);
            }
            double adj = 0.0;
            if (maxAliveHp > 0 && targetHp >= maxAliveHp - 5) adj += 14.0;
            if (isKill && maxAliveHp > 40) adj -= 22.0;
            return adj;
        }

        /// <summary>
        /// Pure numeric terminal adjustment for unit testing & live beam evaluation.
        /// </summary>
        public static double EvaluateAct2BossTerminalPure(
            bool isKnowledgeDemon,
            bool isTheInsatiable,
            bool isDecimillipede,
            double simDamage,
            int killCount,
            int sandpitTurnsLeft,
            int disintegrationAmt,
            int aliveSegments,
            int revivingSegments,
            bool allSegmentsCleared)
        {
            double adj = 0.0;
            if (isKnowledgeDemon)
            {
                adj += DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(
                    1, false, simDamage, 0.0, false, disintegrationAmt, 0.0, false);
            }
            if (isTheInsatiable)
            {
                adj += DualCombatEnv.EvaluateInsatiableLookaheadPure(
                    sandpitTurnsLeft, false, simDamage);
            }
            if (isDecimillipede)
            {
                if (allSegmentsCleared) adj += 120.0;
                else if (revivingSegments >= 1)
                {
                    adj += killCount * 45.0 + simDamage * 0.45;
                }
                else if (aliveSegments >= 2)
                {
                    adj += simDamage * 0.25;
                }
            }
            return adj;
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            double simDamage,
            int killCount,
            bool boardCleared)
        {
            if (cs == null || cs.Enemies == null) return 0.0;
            bool kd = false, ins = false, dec = false;
            int aliveSegs = 0, revSegs = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null) continue;
                if (IsKnowledgeDemon(e)) kd = true;
                if (IsTheInsatiable(e)) ins = true;
                if (IsDecimillipedeSegment(e))
                {
                    dec = true;
                    if (IsDecimillipedeReviving(e) || !e.IsAlive || e.CurrentHp <= 0) revSegs++;
                    else aliveSegs++;
                }
            }
            if (!kd && !ins && !dec) return 0.0;

            int sandpit = LearnedValueStore.GetSandpitRemaining(cs, null, actor != null ? actor.Creature : null);
            int disint = (actor != null && actor.Creature != null)
                ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "DISINTEGRATION_POWER", "DisintegrationPower")
                : 0;
            return EvaluateAct2BossTerminalPure(kd, ins, dec, simDamage, killCount, sandpit, disint, aliveSegs, revSegs, dec && boardCleared);
        }

        public static double ScoreCardPlayAdjustment(CombatState cs, Player actor, CardModel card, Creature target)
        {
            if (cs == null || card == null || card.Id == null) return 0.0;
            string cid = SilentCardClassifier.NormalizeCardIdToken(card.Id.Entry);
            bool hasIns = false, hasDec = false;
            int maxAliveHp = 0;
            int aliveSegs = 0;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    var e = cs.Enemies[i];
                    if (e == null) continue;
                    if (IsTheInsatiable(e)) hasIns = true;
                    if (IsDecimillipedeSegment(e))
                    {
                        hasDec = true;
                        if (!IsDecimillipedeReviving(e) && e.IsAlive && e.CurrentHp > 0)
                        {
                            aliveSegs++;
                            if (e.CurrentHp > maxAliveHp) maxAliveHp = e.CurrentHp;
                        }
                    }
                }
            }
            double adj = 0.0;
            if (hasIns && cid == "FRANTIC_ESCAPE")
            {
                int sandpit = LearnedValueStore.GetSandpitRemaining(cs, null, actor != null ? actor.Creature : null);
                int cardCost = 0;
                try { if (card.EnergyCost != null) cardCost = Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All)); } catch { }
                adj += ScoreFranticEscape(sandpit, cardCost);
            }
            if (hasDec)
            {
                if (target != null && IsDecimillipedeReviving(target)) return -500.0;
                if (card.Type == CardType.Attack && card.TargetType == TargetType.AllEnemies) adj += 16.0;
                else if (target != null && card.Type == CardType.Attack && aliveSegs >= 2)
                {
                    int tgtStr = LearnedValueStore.GetPowerAmountExact(target, "STRENGTH_POWER", "StrengthPower");
                    int actorHp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
                    int actorBlk = (actor != null && actor.Creature != null) ? actor.Creature.Block : 0;
                    int inc = LearnedValueStore.EstimateUnblockedIncoming(cs, actor);
                    bool emergency = inc >= actorHp + actorBlk || (actorHp > 0 && inc >= actorHp * 0.65);
                    double estDmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, null, 0);
                    bool isKill = estDmg >= target.CurrentHp + Math.Max(0, target.Block);
                    adj += EvaluateDecimillipedeTargetPure(target.CurrentHp, maxAliveHp, tgtStr, emergency, isKill, isKill && aliveSegs == 1);
                }
            }
            return adj;
        }
    }
}
