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
        public static bool IsKnowledgeDemonCurseToken(string normToken)
        {
            string u = (normToken ?? "").Trim().ToUpperInvariant();
            return u == "DISINTEGRATION" || u == "MIND_ROT" || u == "SLOTH" || u == "WASTE_AWAY" || u == "AMNESIA";
        }

        public static double ScoreKnowledgeDemonCurseOption(
            string normToken,
            bool defenseSufficient,
            double hpRatio,
            bool highCostDeck)
        {
            string u = (normToken ?? "").Trim().ToUpperInvariant();
            if (u == "DISINTEGRATION")
            {
                return -80.0;
            }
            if (u == "MIND_ROT")
            {
                return (!defenseSufficient && hpRatio < 0.60) ? 60.0 : 45.0;
            }
            if (u == "SLOTH")
            {
                return (hpRatio <= 0.30 || highCostDeck) ? 70.0 : 40.0;
            }
            if (u == "WASTE_AWAY" || u == "AMNESIA")
            {
                return (hpRatio <= 0.25) ? 75.0 : 35.0;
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
        ///   - Sandpit <= 1: must play lowest-cost copy to survive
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
        /// v1.6.0 PR-A2: Single authoritative FRANTIC_ESCAPE scorer (eliminates double-counting
        /// between BattleTraceRecorder and Act2BossTactics5_200).
        /// For 4P (partySize >= 2):
        ///   - Lethal available: strong negative so team kills instead of stalling.
        ///   - Sandpit == 1: must survive (+5000 - 10*c).
        ///   - Sandpit == 2: mildly encourage c <= 1, suppress c >= 2; further lowered in boss kill window.
        ///   - Sandpit >= 3: suppress c >= 1 (especially c >= 2) to prevent draining team DPS/energy.
        /// </summary>
        public static double ScoreFranticEscapeEx(
            int sandpitTurnsLeft,
            int cardCost,
            int partySize,
            int bossCurrentHp,
            int bossMaxHp,
            bool teamCanKillBoardNow,
            bool hasLethalOnTarget)
        {
            int c = Math.Max(0, cardCost);
            if (partySize < 2)
            {
                if (teamCanKillBoardNow || hasLethalOnTarget) return -65.0;
                if (sandpitTurnsLeft <= 0) return -65.0;
                return ScoreFranticEscape(sandpitTurnsLeft, c);
            }

            if (teamCanKillBoardNow || hasLethalOnTarget)
            {
                return -80.0 - c * 10.0;
            }
            if (sandpitTurnsLeft <= 0)
            {
                return -30.0 - c * 10.0;
            }
            if (sandpitTurnsLeft == 1)
            {
                return 5000.0 - c * 10.0;
            }

            bool bossInKillWindow = (bossMaxHp > 0 && (double)bossCurrentHp / (double)bossMaxHp <= 0.25)
                || (bossCurrentHp > 0 && bossCurrentHp <= 400);

            if (sandpitTurnsLeft == 2)
            {
                if (bossInKillWindow)
                {
                    return (c <= 0) ? 4.0 : (-12.0 - (c - 1) * 18.0);
                }
                return (c <= 1) ? (20.0 - c * 8.0) : (-18.0 - (c - 2) * 10.0);
            }

            // sandpitTurnsLeft >= 3
            if (bossInKillWindow)
            {
                return -45.0 - c * 12.0;
            }
            if (c == 0) return 4.0;
            if (c == 1) return -12.0;
            return -38.0 - (c - 2) * 12.0;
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
                if (isKill && !allSegmentsCleared && maxAliveHp > 40)
                {
                    return -120.0;
                }
                return isKill ? (42.0 + targetStrength * 4.0) : (targetStrength * 3.0);
            }
            double adj = 0.0;
            if (maxAliveHp > 0 && targetHp >= maxAliveHp - 5) adj += 14.0;
            if (isKill && maxAliveHp > 40) adj -= 120.0;
            return adj;
        }

        /// <summary>
        /// v1.6.0 PR-A1: ratio-aware Decimillipede evaluation for 4P / scaled segment HP (&gt;70).
        /// Preserves the legacy 6-arg overload verbatim for 1P (partySize &lt; 2 &amp;&amp; targetMaxHp &lt;= 70).
        /// </summary>
        public static double EvaluateDecimillipedeTargetPure(
            int targetHp,
            int targetMaxHp,
            int maxAliveHp,
            double otherMaxHpRatio,
            int targetStrength,
            bool emergencySurvival,
            bool isKill,
            bool allSegmentsCleared,
            int partySize)
        {
            return EvaluateDecimillipedeTargetPure(
                targetHp, targetMaxHp, maxAliveHp, otherMaxHpRatio,
                targetStrength, emergencySurvival, isKill, allSegmentsCleared,
                partySize, false);
        }

        public static double EvaluateDecimillipedeTargetPure(
            int targetHp,
            int targetMaxHp,
            int maxAliveHp,
            double otherMaxHpRatio,
            int targetStrength,
            bool emergencySurvival,
            bool isKill,
            bool allSegmentsCleared,
            int partySize,
            bool anySegmentReviving)
        {
            if (partySize < 2 && targetMaxHp <= 70)
            {
                return EvaluateDecimillipedeTargetPure(
                    targetHp, maxAliveHp, targetStrength, emergencySurvival, isKill, allSegmentsCleared);
            }
            if (allSegmentsCleared) return 120.0;
            // v1.7.0-alpha3: once any segment is already dead/reviving, immediately close out remaining segments
            // instead of applying premature-kill penalties that cause infinite revive loops.
            if (anySegmentReviving)
            {
                return isKill ? 45.0 : 12.0;
            }
            if (emergencySurvival)
            {
                return isKill ? 55.0 : 15.0;
            }
            double normalGuardRatio = (partySize >= 2) ? 0.45 : 0.35;
            if (targetStrength >= 3)
            {
                if (isKill && !allSegmentsCleared && otherMaxHpRatio > 0.55)
                {
                    return -120.0;
                }
                return isKill ? (42.0 + targetStrength * 4.0) : (targetStrength * 3.0);
            }
            double adj = 0.0;
            int tol = Math.Max(5, (int)(maxAliveHp * 0.12));
            if (maxAliveHp > 0 && targetHp >= maxAliveHp - tol) adj += 14.0;
            if (isKill && otherMaxHpRatio > normalGuardRatio) adj -= 120.0;
            return adj;
        }

        /// <summary>
        /// v1.6.2 PR-A4: 4P cooperative focus-fire coordination for DECIMILLIPEDE via
        /// CoopIntentBlackboard5_320 planned damage. Prevents 4 teammates from independently
        /// splitting damage 13k/14k/13k across 3 segments:
        /// - In sync-kill window (all alive segments <= 35% MaxHP), reviving window, or emergency
        ///   survival: reward piling onto a segment teammates are already focusing (until lethal),
        ///   and redirect off segments already expected-killed by teammates.
        /// - Zero intrusion for 1P or ObserverMode.
        /// </summary>
        public static double EvaluateDecimillipedeCoopFocusPure(
            int partySize,
            bool isObserverOnly,
            int targetHp,
            int targetMaxHp,
            double targetTeammatePlannedDmg,
            double maxOtherTeammatePlannedDmg,
            bool emergencySurvival,
            bool anySegmentReviving,
            bool allSegmentsInSyncKillBand)
        {
            if (isObserverOnly || partySize < 2 || targetHp <= 0 || targetMaxHp <= 0) return 0.0;
            bool focusWindow = emergencySurvival || anySegmentReviving || allSegmentsInSyncKillBand;
            if (focusWindow)
            {
                if (targetTeammatePlannedDmg >= targetHp)
                {
                    return -14.0; // teammates already finish this segment; redirect to next segment
                }
                if (targetTeammatePlannedDmg > 0.0)
                {
                    return 18.0 + Math.Min(16.0, targetTeammatePlannedDmg * 0.25);
                }
                if (maxOtherTeammatePlannedDmg > 0.0)
                {
                    return -8.0; // avoid splitting off the team's active focus target
                }
                return 0.0;
            }

            // Trimming phase: if teammates already plan heavy damage on this segment, avoid
            // accidentally pushing it far below the other segments and triggering a solo revive.
            double projectedHp = Math.Max(0.0, targetHp - targetTeammatePlannedDmg);
            double projectedRatio = projectedHp / (double)targetMaxHp;
            if (targetTeammatePlannedDmg > 0.0 && projectedRatio < 0.30)
            {
                return -16.0;
            }
            return 0.0;
        }

        /// <summary>
        /// v1.6.0 PR-A1: pure helper checking whether remaining Reattach segments still hold high HP.
        /// Uses ratio threshold in 4P or scaled encounters (totalReattachMaxHp &gt; 180) so two
        /// battered 25/160 HP segments do not trigger the legacy 1P sum &gt; 45 penalty.
        /// </summary>
        public static bool AreReattachSurvivorsHighHpPure(
            double maxPostReattachHpRatio,
            int sumPostReattachHp,
            int totalReattachMaxHp,
            int partySize)
        {
            bool useScaled = (partySize >= 2) || (totalReattachMaxHp > 180);
            if (useScaled)
            {
                double sumRatio = (totalReattachMaxHp > 0) ? ((double)sumPostReattachHp / totalReattachMaxHp) : 0.0;
                return maxPostReattachHpRatio > 0.45 || sumRatio > 0.40;
            }
            return maxPostReattachHpRatio > 0.30 || sumPostReattachHp > 45;
        }

        /// <summary>
        /// v1.7.0-alpha3: pure terminal adjustment for isolated Reattach segment kills.
        /// Exempts reviving-segment closeout (grants +35/kill) and fatal-survival kills (0.0)
        /// so Decimillipede never self-locks into infinite revive loops or refuses lethal-saving kills.
        /// </summary>
        public static double EvaluateReattachIsolatedKillTerminalPure(
            int isolatedReattachKills,
            int revSegs,
            bool actorFacingFatal,
            bool highHpSurvivors,
            double maxPostReattachHpRatio)
        {
            if (isolatedReattachKills <= 0) return 0.0;
            if (revSegs > 0)
            {
                return 35.0 * isolatedReattachKills;
            }
            if (actorFacingFatal)
            {
                return 0.0;
            }
            if (highHpSurvivors)
            {
                return -(250.0 + 100.0 * Math.Min(1.0, maxPostReattachHpRatio)) * isolatedReattachKills;
            }
            return -65.0 * isolatedReattachKills;
        }

        /// <summary>
        /// Pure numeric terminal adjustment for unit testing & live beam evaluation (legacy 1P-compat overload).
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
            return EvaluateAct2BossTerminalPure(
                isKnowledgeDemon, isTheInsatiable, isDecimillipede,
                simDamage, killCount, sandpitTurnsLeft, disintegrationAmt,
                aliveSegments, revivingSegments, allSegmentsCleared,
                1, 0.0, false, 0.0, false);
        }

        /// <summary>
        /// v1.6.0 PR-A2: authoritative Act 2 boss terminal adjustment forwarding real roundNumber
        /// and KnowledgeDemon lookahead inputs so EvaluateKnowledgeDemonLookaheadPure runs ONCE.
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
            bool allSegmentsCleared,
            int roundNumber,
            double kdPowerInvestmentValue,
            bool kdAppliedVulnerableThisTurn,
            double kdEndBlockGain,
            bool kdSavedLethalIncoming)
        {
            double adj = 0.0;
            if (isKnowledgeDemon)
            {
                int safeRound = roundNumber >= 1 ? roundNumber : 1;
                adj += DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(
                    safeRound, false, simDamage, kdPowerInvestmentValue,
                    kdAppliedVulnerableThisTurn, disintegrationAmt, kdEndBlockGain, kdSavedLethalIncoming);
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

        /// <summary>
        /// v1.7.0-alpha3.1: In STS2 enemy turns, ReattachPower revives dead segments before/independently
        /// of remaining segments dying to Doom/Poison. When any segment is already dead/reviving,
        /// only direct-damage kills (postHp &lt;= 0) count as postDead.
        /// </summary>
        public static bool IsReattachSegmentPostDeadPure(int postHp, int dotNextTurnDmg, bool anySegmentReviving)
        {
            if (postHp <= 0) return true;
            if (anySegmentReviving) return false;
            return dotNextTurnDmg > 0 && postHp <= dotNextTurnDmg;
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            double simDamage,
            int killCount,
            bool boardCleared)
        {
            return EvaluateLiveTerminalAdjustment(cs, actor, simDamage, killCount, boardCleared, null);
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            double simDamage,
            int killCount,
            bool boardCleared,
            LearnedValueStore.SimCombatOverlay sim)
        {
            return EvaluateLiveTerminalAdjustment(cs, actor, simDamage, killCount, boardCleared, sim, 0.0, false, 0.0, false);
        }

        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            double simDamage,
            int killCount,
            bool boardCleared,
            LearnedValueStore.SimCombatOverlay sim,
            double kdPowerInvestmentValue,
            bool kdAppliedVulnerableThisTurn,
            double kdEndBlockGain,
            bool kdSavedLethalIncoming)
        {
            if (cs == null || cs.Enemies == null) return 0.0;
            bool kd = false, ins = false, dec = false;
            int aliveSegs = 0, revSegs = 0;

            int initReattachAlive = 0;
            int postReattachAlive = 0;
            int isolatedReattachKills = 0;
            double isolatedReattachPenaltySum = 0.0;
            int initMaxReattachHp = 0;
            int maxPostReattachHp = 0;
            double maxPostReattachHpRatio = 0.0;
            int sumPostReattachHp = 0;
            int totalReattachMaxHp = 0;
            int minAlivePostReattachHp = int.MaxValue;

            bool anyReattachRevivingInRoom = false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e0 = cs.Enemies[i];
                if (e0 == null) continue;
                bool isDecSeg0 = IsDecimillipedeSegment(e0);
                bool hasReattach0 = LearnedValueStore.HasPowerExact(e0, "REATTACH_POWER", "ReattachPower");
                if ((isDecSeg0 || hasReattach0) && (IsDecimillipedeReviving(e0) || !e0.IsAlive || e0.CurrentHp <= 0))
                {
                    anyReattachRevivingInRoom = true;
                    break;
                }
            }

            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null) continue;
                if (IsKnowledgeDemon(e)) kd = true;
                if (IsTheInsatiable(e)) ins = true;
                bool isDecSeg = IsDecimillipedeSegment(e);
                bool hasReattach = LearnedValueStore.HasPowerExact(e, "REATTACH_POWER", "ReattachPower");
                if (isDecSeg)
                {
                    dec = true;
                    if (IsDecimillipedeReviving(e) || !e.IsAlive || e.CurrentHp <= 0) revSegs++;
                    else aliveSegs++;
                }
                if ((hasReattach || isDecSeg) && e.IsAlive && e.CurrentHp > 0 && !IsDecimillipedeReviving(e))
                {
                    initReattachAlive++;
                    totalReattachMaxHp += Math.Max(1, e.MaxHp);
                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int skittishBlk = (sim != null) ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0;
                    int rawHp = e.CurrentHp + Math.Max(0, e.Block + addedSimBlk) + skittishBlk;
                    int extra = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    int postHp = Math.Max(0, rawHp - extra);
                    if (rawHp > initMaxReattachHp) initMaxReattachHp = rawHp;

                    int td = (sim != null) ? LearnedValueStore.GetCreatureTotalDoom(e, sim) : 0;
                    int tp = (sim != null) ? LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim) : 0;
                    bool postDead = IsReattachSegmentPostDeadPure(postHp, td + tp, anyReattachRevivingInRoom);
                    if (postDead)
                    {
                        isolatedReattachKills++;
                        int rAmt = LearnedValueStore.GetPowerAmountExact(e, "REATTACH_POWER", "ReattachPower");
                        if (rAmt <= 0) rAmt = 60;
                        isolatedReattachPenaltySum += (250.0 + Math.Min(100.0, (double)rAmt * 1.25));
                    }
                    else
                    {
                        postReattachAlive++;
                        sumPostReattachHp += postHp;
                        if (postHp > maxPostReattachHp) maxPostReattachHp = postHp;
                        if (postHp < minAlivePostReattachHp) minAlivePostReattachHp = postHp;
                        double hpRatio = (e.MaxHp > 0) ? ((double)postHp / e.MaxHp) : 0.0;
                        if (hpRatio > maxPostReattachHpRatio) maxPostReattachHpRatio = hpRatio;
                    }
                }
            }
            if (!kd && !ins && !dec && initReattachAlive < 2) return 0.0;

            int sandpit = LearnedValueStore.GetSandpitRemaining(cs, sim, actor != null ? actor.Creature : null);
            int disint = (actor != null && actor.Creature != null)
                ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "DISINTEGRATION_POWER", "DisintegrationPower")
                : 0;

            bool useSimReattachBalance = (sim != null && initReattachAlive >= 2);
            int curRound = (cs.RoundNumber >= 1) ? cs.RoundNumber : 1;
            double adj = EvaluateAct2BossTerminalPure(
                kd, ins, useSimReattachBalance ? false : dec,
                simDamage, killCount, sandpit, disint, aliveSegs, revSegs,
                !useSimReattachBalance && dec && boardCleared,
                curRound, kdPowerInvestmentValue, kdAppliedVulnerableThisTurn,
                kdEndBlockGain, kdSavedLethalIncoming);

            if (useSimReattachBalance)
            {
                if (postReattachAlive == 0)
                {
                    adj += 120.0;
                }
                else
                {
                    if (isolatedReattachKills > 0)
                    {
                        bool actorFacingFatal = false;
                        try
                        {
                            if (actor != null && actor.Creature != null && actor.Creature.CurrentHp > 0)
                            {
                                int inc = LearnedValueStore.EstimateUnblockedIncoming(cs, actor);
                                int simBlkGain = Math.Max(0, sim.SimActorBlock - Math.Max(0, actor.Creature.Block));
                                if (inc - simBlkGain >= actor.Creature.CurrentHp) actorFacingFatal = true;
                            }
                        }
                        catch (Exception exFatal)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][Act2Boss] actorFacingFatal check failed: " + exFatal.Message);
                        }
                        int partySize = (cs.Players != null && cs.Players.Count > 0) ? cs.Players.Count : 1;
                        bool highHpSurvivors = AreReattachSurvivorsHighHpPure(
                            maxPostReattachHpRatio, sumPostReattachHp, totalReattachMaxHp, partySize);
                        adj += EvaluateReattachIsolatedKillTerminalPure(
                            isolatedReattachKills, revSegs, actorFacingFatal, highHpSurvivors, maxPostReattachHpRatio);
                    }
                    adj += Math.Max(0, initMaxReattachHp - maxPostReattachHp) * 0.55;
                    if (postReattachAlive >= 2 && minAlivePostReattachHp < int.MaxValue)
                    {
                        adj -= Math.Max(0, maxPostReattachHp - minAlivePostReattachHp) * 0.30;
                    }
                }
            }
            return adj;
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
            // v1.6.0 PR-A2: FRANTIC_ESCAPE is scored ONCE in BattleTraceRecorder.ScoreCombatCardPlay
            // via ScoreFranticEscapeEx (avoiding duplicate stacking with ScoreCardPlayAdjustment).
            if (hasDec)
            {
                if (target != null && IsDecimillipedeReviving(target)) return -500.0;
                if (card.Type == CardType.Attack && card.TargetType == TargetType.AllEnemies) adj += 16.0;
                else if (target != null && card.Type == CardType.Attack && aliveSegs >= 2)
                {
                    int partySize = (cs.Players != null && cs.Players.Count > 0) ? cs.Players.Count : 1;
                    int tgtStr = LearnedValueStore.GetPowerAmountExact(target, "STRENGTH_POWER", "StrengthPower");
                    int actorHp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
                    int actorBlk = (actor != null && actor.Creature != null) ? actor.Creature.Block : 0;
                    int inc = LearnedValueStore.EstimateUnblockedIncoming(cs, actor);
                    bool emergency = inc >= actorHp + actorBlk || (actorHp > 0 && inc >= actorHp * 0.65);
                    if (!emergency && partySize >= 2 && cs.Players != null)
                    {
                        bool anyAllyLethal;
                        double teamHpRatio;
                        double teamUnblocked;
                        LearnedValueStore.ComputeTeamVitalityForPotion(cs, actor, null, out anyAllyLethal, out teamHpRatio, out teamUnblocked);
                        int teamCurrentHp = 0;
                        for (int pi = 0; pi < cs.Players.Count; pi++)
                        {
                            Player tp = cs.Players[pi];
                            if (tp != null && tp.Creature != null && tp.Creature.IsAlive && tp.Creature.CurrentHp > 0)
                            {
                                teamCurrentHp += tp.Creature.CurrentHp;
                            }
                        }
                        if (anyAllyLethal || (teamCurrentHp > 0 && teamUnblocked >= teamCurrentHp * 0.30))
                        {
                            emergency = true;
                        }
                    }
                    double otherMaxHpRatio = 0.0;
                    bool anyRevivingSeg = false;
                    bool allInSyncKillBand = true;
                    double targetMateDmg = 0.0;
                    double maxOtherMateDmg = 0.0;
                    bool coopBlackboardActive = !ObserverMode.IsObserverOnlyActive() && partySize >= 2 && actor != null;
                    if (IsDecimillipedeSegment(target))
                    {
                        if (coopBlackboardActive)
                        {
                            targetMateDmg = CoopIntentBlackboard5_320.GetTeammatePlannedDamageForEnemyPure(
                                actor.NetId, CoopIntentBlackboard5_320.GetEnemyKey(target));
                        }
                        if (target.MaxHp > 0 && ((double)target.CurrentHp / target.MaxHp) > 0.35)
                        {
                            allInSyncKillBand = false;
                        }
                        for (int i = 0; i < cs.Enemies.Count; i++)
                        {
                            var e = cs.Enemies[i];
                            if (e == null || !IsDecimillipedeSegment(e)) continue;
                            if (IsDecimillipedeReviving(e) || !e.IsAlive || e.CurrentHp <= 0)
                            {
                                anyRevivingSeg = true;
                                continue;
                            }
                            if (e == target) continue;
                            if (e.MaxHp > 0)
                            {
                                double r = (double)e.CurrentHp / e.MaxHp;
                                if (r > otherMaxHpRatio) otherMaxHpRatio = r;
                                if (r > 0.35) allInSyncKillBand = false;
                            }
                            if (coopBlackboardActive)
                            {
                                double om = CoopIntentBlackboard5_320.GetTeammatePlannedDamageForEnemyPure(
                                    actor.NetId, CoopIntentBlackboard5_320.GetEnemyKey(e));
                                if (om > maxOtherMateDmg) maxOtherMateDmg = om;
                            }
                        }
                    }
                    double estDmg = LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, null, 0);
                    bool isKill = estDmg >= target.CurrentHp + Math.Max(0, target.Block);
                    adj += EvaluateDecimillipedeTargetPure(
                        target.CurrentHp, target.MaxHp, maxAliveHp, otherMaxHpRatio,
                        tgtStr, emergency, isKill, isKill && aliveSegs == 1, partySize, anyRevivingSeg);
                    if (coopBlackboardActive && IsDecimillipedeSegment(target))
                    {
                        adj += EvaluateDecimillipedeCoopFocusPure(
                            partySize,
                            false,
                            target.CurrentHp,
                            target.MaxHp,
                            targetMateDmg,
                            maxOtherMateDmg,
                            emergency,
                            anyRevivingSeg,
                            allInSyncKillBand);
                    }
                    if (isKill && IsDecimillipedeSegment(target) && !emergency && !anyRevivingSeg)
                    {
                        double killGuardRatio = (tgtStr >= 3 && (partySize >= 2 || target.MaxHp > 70))
                            ? 0.55
                            : ((partySize >= 2) ? 0.45 : 0.35);
                        if (otherMaxHpRatio > killGuardRatio) adj -= 260.0;
                    }
                }
            }
            return adj;
        }
    }
}
