using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;

namespace AiTeammate
{
    /// <summary>
    /// v1.3.0 Phase 1 (#5.313): Unified Post-Sim Candidate Feature Extractor for Beam Top-K
    /// Pairwise Difference Reranking.
    ///
    /// Extracts compact, leak-free, fixed-length post-simulation candidate features (cand_f, 39 dims)
    /// and lightweight global combat context (ctx_f, 12 dims) directly from BeamNode / SimCombatOverlay
    /// + CombatState, strictly subtracting SimExtraDamage and clamping abnormal enemy HP at
    /// MaxSafeEnemyHp (2000) to eliminate 999,999,999 HP contamination.
    ///
    /// Strict C# 5 compatible (no $"", no ?., no out var, no expression bodies).
    /// </summary>
    public static class PostSimCandidateFeatures5_313
    {
        public const string FeatureSchemaVersion = "postsim_v2";
        public const int CandFeatureDim = 47;
        public const int CtxFeatureDim = 12;
        public const int MaxSafeEnemyHp = 5000;
        public const int MaxSafeEnemyBlock = 2000;

        public static readonly string[] CandFeatureNames = new string[]
        {
            // (a1) Self post-sim (14)
            "post_block",
            "post_energy",
            "post_hand_n",
            "cards_played",
            "self_net_loss",
            "self_hp_loss_cards",
            "thorns_self_dmg",
            "str_delta",
            "dex_delta",
            "foc_delta",
            "osty_hp_post",
            "stars_post",
            "orb_count_post",
            "orb_passive_val",
            // (a2) Cross-turn & resources (7)
            "power_invest_val",
            "next_turn_block",
            "next_turn_energy",
            "next_turn_draw",
            "potions_used",
            "potion_opp_cost",
            "overblock_excess",
            // (a3) Enemy post-sim (13)
            "board_cleared",
            "rem_enemies_alive",
            "rem_enemy_total_hp_norm",
            "rem_enemy_min_hp_norm",
            "rem_enemy_total_block_norm",
            "enemy_dmg_total_norm",
            "kills",
            "added_vuln_cnt",
            "added_weak_cnt",
            "added_poison_cum",
            "added_doom_total",
            "stunned_cnt",
            "remaining_incoming_raw_norm",
            // (a4) Multiplayer coop post-sim (5)
            "ally_max_net_loss_norm",
            "ally_lethal_threat_any",
            "ally_mean_block_post_norm",
            "team_block_gained_norm",
            "shared_debuff_burst_potential",
            // (a5) v1.6.2 postsim_v2 tactical & anti-trap post-sim (8)
            "effective_block_ratio",
            "overblock_waste_norm",
            "self_vulnerable_incoming_risk",
            "multi_hit_incoming_ratio",
            "artifact_wasted_debuff_cnt",
            "enrage_triggered_str_gain",
            "unspent_energy_ratio",
            "teammate_lethal_saved_flag"
        };

        public static readonly string[] CtxFeatureNames = new string[]
        {
            "self_hp_ratio",
            "round_norm",
            "party_size_norm",
            "alive_allies_norm",
            "is_elite_or_boss",
            "act_norm",
            "char_ironclad",
            "char_silent",
            "char_defect",
            "char_necrobinder",
            "char_regent",
            "char_fool"
        };

        public struct PostSimCandidateSummary
        {
            public bool BoardCleared;
            public int RemEnemiesAlive;
            public int RemEnemyTotalHpClamped;
            public int RemEnemyMinHpClamped;
            public int RemEnemyTotalBlockClamped;
            public double EnemyDmgTotal;
            public int Kills;
            public int PostBlock;
            public double SelfNetLoss;
            public double RemainingIncomingRaw;
            public bool FatalSelfHarm;
            public CombatCrossAttnReranker5_226.CoopTeamSnapshot CoopSnap;
        }

        /// <summary>
        /// v1.6.2 postsim_v2: Precompute baseline (sim == null) ally lethal threat ONCE outside
        /// the candidate loop so cf[46] (teammate_lethal_saved_flag) incurs zero redundant scans.
        /// </summary>
        public static bool ComputeBaselineAnyAllyLethal(CombatState cs, Player actor)
        {
            if (cs == null || actor == null || cs.Players == null || cs.Players.Count < 2) return false;
            try
            {
                CombatCrossAttnReranker5_226.CoopTeamSnapshot baseSnap;
                CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs, actor, null, false, out baseSnap);
                return baseSnap.AllyLethalThreatAny;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][PostSim] ComputeBaselineAnyAllyLethal failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Pure Godot-free computation of the 8 postsim_v2 extra features (indices 39..46).
        /// Orthogonality note:
        ///   - cf[20] overblock_excess = max(0, postBlock - remIncomingRaw) / 40f (includes pre-existing baseBlock).
        ///   - cf[40] overblock_waste_norm = max(0, blockGain - max(0, remIncomingRaw - baseBlock)) / 40f
        ///     measures strictly the NEW wasted block added by THIS candidate beyond full coverage.
        /// </summary>
        public static void ComputeV2ExtraFeaturesPure(
            int baseBlock,
            int blockGain,
            double remIncomingRaw,
            double selfNetLoss,
            bool selfVulnerable,
            double multiHitIncomingRatio,
            int artifactWastedDebuffCount,
            int enrageStrGainedTotal,
            int postEnergy,
            int startEnergy,
            bool baselineAnyAllyLethal,
            bool postAnyAllyLethal,
            float[] outCand,
            int offset)
        {
            if (outCand == null || offset < 0 || outCand.Length < offset + 8) return;
            int safeBaseBlk = Math.Max(0, baseBlock);
            int safeBlkGain = Math.Max(0, blockGain);
            double safeInc = Math.Max(0.0, remIncomingRaw);
            double unblockedBeforeGain = Math.Max(0.0, safeInc - (double)safeBaseBlk);
            double effBlkGain = Math.Min((double)safeBlkGain, unblockedBeforeGain);
            double effBlkRatio = (safeBlkGain > 0) ? (effBlkGain / (double)safeBlkGain) : 0.0;
            double newOverblockWaste = Math.Max(0.0, (double)safeBlkGain - unblockedBeforeGain);

            int effStartEn = startEnergy > 0 ? startEnergy : 3;
            double unspentEnRatio = (double)Math.Max(0, postEnergy) / (double)effStartEn;

            outCand[offset + 0] = ClampFloat(effBlkRatio, 0f, 1f);
            outCand[offset + 1] = ClampFloat(newOverblockWaste / 40.0, 0f, 4f);
            outCand[offset + 2] = selfVulnerable ? ClampFloat(Math.Max(0.0, selfNetLoss) / 50.0, 0f, 4f) : 0f;
            outCand[offset + 3] = ClampFloat(multiHitIncomingRatio, 0f, 1f);
            outCand[offset + 4] = ClampFloat(Math.Max(0, artifactWastedDebuffCount) / 3.0, 0f, 2f);
            outCand[offset + 5] = ClampFloat(Math.Max(0, enrageStrGainedTotal) / 12.0, 0f, 4f);
            outCand[offset + 6] = ClampFloat(unspentEnRatio, 0f, 2f);
            outCand[offset + 7] = (baselineAnyAllyLethal && !postAnyAllyLethal) ? 1f : 0f;
        }

        public static float ClampFloat(double v, float min, float max)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0f;
            float f = (float)v;
            if (f < min) return min;
            if (f > max) return max;
            return f;
        }

        public static int ClampSafeEnemyHp(int hp)
        {
            if (hp <= 0) return 0;
            if (hp > MaxSafeEnemyHp) return MaxSafeEnemyHp;
            return hp;
        }

        public static int ClampSafeEnemyBlock(int blk)
        {
            if (blk <= 0) return 0;
            if (blk > MaxSafeEnemyBlock) return MaxSafeEnemyBlock;
            return blk;
        }

        private static bool IsEnemyStunnedInSim(Creature e, LearnedValueStore.SimCombatOverlay sim)
        {
            if (e == null || sim == null) return false;
            if (sim.SimEnemyStunned.Contains(e)) return true;
            if (sim.SimStunnedEnemies.Contains(e)) return true;
            if (sim.SimPlowStunned.Contains(e)) return true;
            if (sim.SimShriekStunned.Contains(e)) return true;
            if (sim.SimBurrowedBroken.Contains(e)) return true;
            return false;
        }

        /// <summary>
        /// Computes true post-sim boardCleared status (consistent with ComputeActorCombatOutcomeSummary).
        /// </summary>
        public static bool IsBoardClearedAfterSim(CombatState cs, LearnedValueStore.SimCombatOverlay sim)
        {
            if (cs == null || cs.Enemies == null) return true;
            int aliveEnemies = 0;
            bool infestedAlive = false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                int rawBlk = Math.Max(0, e.Block + addedSimBlk)
                    + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                    + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
                long rawHpLong = (long)e.CurrentHp + (long)rawBlk;
                int shellRem = LearnedValueStore.GetHardenedShellRemaining(e, sim);
                if (shellRem >= 0 && shellRem < 900 && e.CurrentHp > shellRem)
                {
                    rawHpLong = 4096L;
                }
                int extraDmg = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                long remHpLong = rawHpLong - (long)extraDmg;
                bool doomed = (remHpLong <= 0L) || (remHpLong > 0L && remHpLong <= (long)(totalDoom + totalPoison));
                if (doomed)
                {
                    bool blocksDeath = false;
                    bool spawns = false;
                    double eds = 0.0;
                    LearnedValueStore.EvaluatePowerDeathImpact(cs, e, sim, out blocksDeath, out spawns, out eds);
                    if (blocksDeath || spawns)
                    {
                        infestedAlive = true;
                        doomed = false;
                    }
                }
                if (doomed) continue;
                aliveEnemies++;
            }
            return (aliveEnemies == 0 && !infestedAlive);
        }

        /// <summary>
        /// Extracts lightweight global combat context (12 dims) into outCtx (length >= CtxFeatureDim).
        /// </summary>
        public static void ExtractContextFeatures(CombatState cs, Player actor, float[] outCtx)
        {
            if (outCtx == null || outCtx.Length < CtxFeatureDim) return;
            for (int i = 0; i < CtxFeatureDim; i++) outCtx[i] = 0f;

            float selfHpRatio = 0f;
            if (actor != null && actor.Creature != null)
            {
                int curHp = Math.Max(0, actor.Creature.CurrentHp);
                int maxHp = Math.Max(1, actor.Creature.MaxHp);
                selfHpRatio = ClampFloat((double)curHp / (double)maxHp, 0f, 1f);
            }

            int round = (cs != null) ? Math.Max(0, cs.RoundNumber) : 0;
            float roundNorm = ClampFloat(round / 15.0, 0f, 2f);

            int partySize = 1;
            int aliveAllies = 0;
            if (cs != null && cs.Players != null && cs.Players.Count > 0)
            {
                partySize = cs.Players.Count;
                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    Player pl = cs.Players[pi];
                    if (pl == null || pl.Creature == null) continue;
                    if (object.ReferenceEquals(pl, actor)) continue;
                    if (pl.Creature.IsAlive && pl.Creature.CurrentHp > 0) aliveAllies++;
                }
            }
            float partySizeNorm = ClampFloat(partySize / 4.0, 0f, 1.5f);
            float aliveAlliesNorm = ClampFloat(aliveAllies / 3.0, 0f, 1.5f);

            bool isBoss = false;
            bool isElite = false;
            try
            {
                NativeTacticalRlEngine.GetPotionRoomFlags(out isBoss, out isElite);
            }
            catch { }
            if (!isBoss && !isElite)
            {
                float flElite = 0f;
                float flBoss = 0f;
                try
                {
                    object rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                        ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                    CombatNnueEvaluator5_193.ReadRoomFlagsFromRunState(rs, ref flElite, ref flBoss);
                }
                catch { }
                isElite = flElite > 0.5f;
                isBoss = flBoss > 0.5f;
            }
            float isEliteOrBoss = (isElite || isBoss) ? 1f : 0f;

            int actNum = 1;
            try
            {
                var rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null
                    ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    actNum = Math.Max(1, rs.CurrentActIndex + 1);
                }
            }
            catch (Exception exAct)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][PostSim] CurrentActIndex read failed: " + exAct.Message);
            }
            float actNorm = ClampFloat(actNum / 3.0, 0f, 1.5f);

            outCtx[0] = selfHpRatio;
            outCtx[1] = roundNorm;
            outCtx[2] = partySizeNorm;
            outCtx[3] = aliveAlliesNorm;
            outCtx[4] = isEliteOrBoss;
            outCtx[5] = actNorm;

            int charIdx = CombatCrossAttnReranker5_226.ResolveCharacterIndex(actor);
            // 1=IRONCLAD, 2=SILENT, 3=DEFECT, 4=NECROBINDER, 5=REGENT, 6=FOOL
            if (charIdx >= 1 && charIdx <= 6)
            {
                outCtx[5 + charIdx] = 1f;
            }
        }

        /// <summary>
        /// Extracts 47-dim post-sim candidate features (postsim_v2) from a BeamNode + CombatState.
        /// Optional startEnergy (-1 -> actor MaxEnergy) and baselineAnyAllyLethal (hoisted outside
        /// candidate loop) keep hot-path extraction zero-reflection and duplicate-scan free.
        /// </summary>
        public static void ExtractCandidateFeatures(
            CombatState cs,
            Player actor,
            NativeTacticalRlEngine.BeamNode cand,
            float[] outCand,
            out PostSimCandidateSummary summary,
            int startEnergy = -1,
            bool baselineAnyAllyLethal = false)
        {
            summary = default(PostSimCandidateSummary);
            if (outCand == null || outCand.Length < CandFeatureDim) return;
            for (int i = 0; i < CandFeatureDim; i++) outCand[i] = 0f;
            if (cand == null) return;

            LearnedValueStore.SimCombatOverlay sim = cand.Sim;

            double remIncomingRaw = 0.0;
            double selfNetLoss = 0.0;
            bool fatalSelfHarm = false;
            double summaryDmg = 0.0;
            int summaryKills = 0;
            int postBlock = 0;
            try
            {
                NativeTacticalRlEngine.ComputeActorCombatOutcomeSummary(
                    cs, actor, sim,
                    out remIncomingRaw, out selfNetLoss, out fatalSelfHarm,
                    out summaryDmg, out summaryKills, out postBlock);
            }
            catch
            {
                postBlock = (actor != null && actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
                if (sim != null) postBlock += Math.Max(0, sim.SimActorBlock);
            }

            // (a1) Self post-sim
            int postEnergy = Math.Max(0, cand.Energy);
            int initHandN = 0;
            try
            {
                if (actor != null && actor.PlayerCombatState != null
                    && actor.PlayerCombatState.Hand != null
                    && actor.PlayerCombatState.Hand.Cards != null)
                {
                    initHandN = actor.PlayerCombatState.Hand.Cards.Count;
                }
            }
            catch { }
            int consumedHand = 0;
            if (sim != null)
            {
                consumedHand = sim.SimPlayedCards.Count + sim.SimDiscardedCards.Count + sim.SimExhaustedCards.Count;
                if (consumedHand == 0 && sim.SimCardsPlayedThisTurn > 0) consumedHand = sim.SimCardsPlayedThisTurn;
            }
            int postHandN = Math.Max(0, initHandN - consumedHand);
            int cardsPlayed = (sim != null) ? Math.Max(0, sim.SimCardsPlayedThisTurn) : 0;
            if (cardsPlayed == 0 && cand.Steps != null)
            {
                for (int si = 0; si < cand.Steps.Count; si++)
                {
                    var st = cand.Steps[si];
                    if (st != null && st.Action != null && st.Action.Kind == "play_card") cardsPlayed++;
                }
            }

            int selfHpLossCards = (sim != null) ? Math.Max(0, sim.SimSelfHpLossFromCards) : 0;
            int thornsSelfDmg = (sim != null) ? Math.Max(0, sim.SimThornsSelfDamage) : 0;
            int strDelta = (sim != null) ? sim.SimStrengthDelta : 0;
            int dexDelta = (sim != null) ? (sim.SimDexterityDelta + sim.SimTempDexDelta + sim.SimSlyDexGain) : 0;
            int focDelta = (sim != null) ? sim.SimFocusDelta : 0;

            int ostyHpPost = 0;
            if (sim != null)
            {
                ostyHpPost = sim.SimOstyAlive ? Math.Max(0, sim.SimOstyHp) : 0;
            }
            else if (actor != null)
            {
                try { ostyHpPost = Math.Max(0, LearnedValueStore.GetActorOstyHp(actor, null)); }
                catch { ostyHpPost = 0; }
            }

            int starsPost = 0;
            if (sim != null)
            {
                starsPost = Math.Max(0, sim.SimStars);
            }
            else if (actor != null)
            {
                try { starsPost = Math.Max(0, LearnedValueStore.GetActorAvailableStars(actor, null)); }
                catch { starsPost = 0; }
            }

            int orbCountPost = 0;
            double orbPassiveVal = 0.0;
            if (sim != null)
            {
                orbCountPost = Math.Max(0, sim.SimOrbs.Count);
                try
                {
                    int orbBlk = 0;
                    double orbDmg = 0.0;
                    double orbNext = 0.0;
                    LearnedValueStore.ComputeEndOfTurnOrbPassives(actor, cs, sim, out orbBlk, out orbDmg, out orbNext);
                    orbPassiveVal = Math.Max(0.0, orbBlk + orbDmg + orbNext);
                }
                catch { }
            }
            else if (actor != null)
            {
                try
                {
                    if (actor.PlayerCombatState != null && actor.PlayerCombatState.OrbQueue != null && actor.PlayerCombatState.OrbQueue.Orbs != null)
                    {
                        orbCountPost = actor.PlayerCombatState.OrbQueue.Orbs.Count;
                    }
                }
                catch { }
            }

            // (a2) Cross-turn & resources
            double powerInvestVal = (sim != null) ? Math.Max(0.0, sim.SimPowerInvestmentValue) : 0.0;
            int nextTurnBlock = (sim != null) ? Math.Max(0, sim.SimNextTurnBlock) : 0;
            int nextTurnEnergy = (sim != null) ? Math.Max(0, sim.SimNextTurnEnergy) : 0;
            int nextTurnDraw = (sim != null) ? Math.Max(0, sim.SimNextTurnDraw) : 0;
            int potionsUsed = (sim != null) ? Math.Max(0, sim.SimPotionsUsedCount) : 0;
            double potionOppCost = (sim != null) ? Math.Max(0.0, sim.SimPotionOpportunityCost) : 0.0;

            // (a3) Enemy post-sim (strictly subtract SimExtraDamage, clamp HP/Block <= 2000)
            int remEnemiesAlive = 0;
            bool infestedAlive = false;
            int remTotalHpClamped = 0;
            int remMinHpClamped = int.MaxValue;
            int remTotalBlockClamped = 0;
            double enemyDmgTotal = 0.0;
            int kills = 0;
            int addedVulnCnt = 0;
            int addedWeakCnt = 0;
            int addedPoisonCum = 0;
            int addedDoomTotal = 0;
            int stunnedCnt = 0;

            if (cs != null && cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;

                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawBlk = Math.Max(0, e.Block + addedSimBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                        + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
                    int extraDmg = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? Math.Max(0, sim.SimExtraDamage[e]) : 0;

                    int absorbedBlk = Math.Min(rawBlk, extraDmg);
                    int remBlkActual = Math.Max(0, rawBlk - absorbedBlk);
                    int hpDmg = Math.Max(0, extraDmg - absorbedBlk);

                    long curHpLong = (long)e.CurrentHp;
                    long remHpLong = Math.Max(0L, curHpLong - (long)hpDmg);

                    int safeCapBefore = ClampSafeEnemyHp(e.CurrentHp) + ClampSafeEnemyBlock(rawBlk);
                    enemyDmgTotal += Math.Min(safeCapBefore, extraDmg);

                    int totalDoom = 0;
                    int totalPoison = 0;
                    try
                    {
                        totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                        totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                    }
                    catch { }

                    int shellRem = -1;
                    try { shellRem = LearnedValueStore.GetHardenedShellRemaining(e, sim); }
                    catch { shellRem = -1; }

                    bool shellBlocksKill = (shellRem >= 0 && shellRem < 900 && e.CurrentHp > shellRem && extraDmg < 4096);
                    bool doomed = !shellBlocksKill && ((remHpLong <= 0L) || (remHpLong > 0L && remHpLong <= (long)(totalDoom + totalPoison)));
                    if (doomed)
                    {
                        bool blocksDeath = false;
                        bool spawns = false;
                        double eds = 0.0;
                        try { LearnedValueStore.EvaluatePowerDeathImpact(cs, e, sim, out blocksDeath, out spawns, out eds); }
                        catch { }
                        if (blocksDeath || spawns)
                        {
                            infestedAlive = true;
                            doomed = false;
                        }
                    }

                    if (doomed)
                    {
                        bool isIllusion = false;
                        try { isIllusion = LearnedValueStore.HasIllusionPower(e); }
                        catch { }
                        if (!isIllusion) kills++;
                        continue;
                    }

                    remEnemiesAlive++;
                    int safeRemHp = (remHpLong >= (long)MaxSafeEnemyHp) ? MaxSafeEnemyHp : (int)remHpLong;
                    int safeRemBlk = ClampSafeEnemyBlock(remBlkActual);
                    remTotalHpClamped += safeRemHp;
                    if (safeRemHp < remMinHpClamped) remMinHpClamped = safeRemHp;
                    remTotalBlockClamped += safeRemBlk;

                    if (sim != null && LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, e, sim))
                    {
                        if (sim.SimAddedVulnerable.Contains(e)) addedVulnCnt++;
                        if (sim.SimAddedWeak.Contains(e)) addedWeakCnt++;
                        int pAdd = 0;
                        if (sim.SimPoisonAdded.TryGetValue(e, out pAdd) && pAdd > 0) addedPoisonCum += pAdd;
                        int dAdd = 0;
                        if (sim.SimDoomAdded.TryGetValue(e, out dAdd) && dAdd > 0) addedDoomTotal += dAdd;
                        if (IsEnemyStunnedInSim(e, sim)) stunnedCnt++;
                    }
                }
            }

            if (remEnemiesAlive == 0) remMinHpClamped = 0;
            bool boardCleared = (remEnemiesAlive == 0 && !infestedAlive);
            if (boardCleared)
            {
                remIncomingRaw = 0.0;
                selfNetLoss = 0.0;
            }
            double overblockExcess = Math.Max(0.0, (double)postBlock - remIncomingRaw);

            // (a4) Multiplayer coop post-sim (strictly pass real boardCleared!)
            CombatCrossAttnReranker5_226.CoopTeamSnapshot coopSnap;
            CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs, actor, sim, boardCleared, out coopSnap);
            int teamBlockGained = (sim != null) ? Math.Max(0, sim.SimTeamBlockGained) : 0;

            // Fill 39-dim feature vector
            int idx = 0;
            // Self post-sim (0..13)
            outCand[idx++] = ClampFloat(postBlock / 40.0, 0f, 5f);
            outCand[idx++] = ClampFloat(postEnergy / 6.0, 0f, 3f);
            outCand[idx++] = ClampFloat(postHandN / 10.0, 0f, 1.5f);
            outCand[idx++] = ClampFloat(cardsPlayed / 10.0, 0f, 2f);
            outCand[idx++] = ClampFloat(selfNetLoss / 50.0, 0f, 4f);
            outCand[idx++] = ClampFloat(selfHpLossCards / 20.0, 0f, 3f);
            outCand[idx++] = ClampFloat(thornsSelfDmg / 20.0, 0f, 3f);
            outCand[idx++] = ClampFloat(strDelta / 10.0, -3f, 3f);
            outCand[idx++] = ClampFloat(dexDelta / 10.0, -3f, 3f);
            outCand[idx++] = ClampFloat(focDelta / 10.0, -3f, 3f);
            outCand[idx++] = ClampFloat(ostyHpPost / 60.0, 0f, 4f);
            outCand[idx++] = ClampFloat(starsPost / 6.0, 0f, 3f);
            outCand[idx++] = ClampFloat(orbCountPost / 6.0, 0f, 2f);
            outCand[idx++] = ClampFloat(orbPassiveVal / 30.0, 0f, 4f);
            // Cross-turn & resources (14..20)
            outCand[idx++] = ClampFloat(powerInvestVal / 50.0, 0f, 4f);
            outCand[idx++] = ClampFloat(nextTurnBlock / 30.0, 0f, 4f);
            outCand[idx++] = ClampFloat(nextTurnEnergy / 5.0, 0f, 3f);
            outCand[idx++] = ClampFloat(nextTurnDraw / 5.0, 0f, 3f);
            outCand[idx++] = ClampFloat(potionsUsed / 3.0, 0f, 2f);
            outCand[idx++] = ClampFloat(potionOppCost / 50.0, 0f, 4f);
            outCand[idx++] = ClampFloat(overblockExcess / 40.0, 0f, 4f);
            // Enemy post-sim (21..33)
            outCand[idx++] = boardCleared ? 1f : 0f;
            outCand[idx++] = ClampFloat(remEnemiesAlive / 5.0, 0f, 2f);
            outCand[idx++] = ClampFloat(remTotalHpClamped / 250.0, 0f, 40f);
            outCand[idx++] = ClampFloat(remMinHpClamped / 100.0, 0f, 50f);
            outCand[idx++] = ClampFloat(remTotalBlockClamped / 100.0, 0f, 10f);
            outCand[idx++] = ClampFloat(enemyDmgTotal / 100.0, 0f, 10f);
            outCand[idx++] = ClampFloat(kills / 3.0, 0f, 3f);
            outCand[idx++] = ClampFloat(addedVulnCnt / 3.0, 0f, 2f);
            outCand[idx++] = ClampFloat(addedWeakCnt / 3.0, 0f, 2f);
            outCand[idx++] = ClampFloat(addedPoisonCum / 30.0, 0f, 5f);
            outCand[idx++] = ClampFloat(addedDoomTotal / 50.0, 0f, 5f);
            outCand[idx++] = ClampFloat(stunnedCnt / 3.0, 0f, 2f);
            outCand[idx++] = ClampFloat(remIncomingRaw / 50.0, 0f, 5f);
            // Multiplayer coop post-sim (34..38)
            outCand[idx++] = ClampFloat(coopSnap.AllyMaxNetIncoming / 50.0, 0f, 5f);
            outCand[idx++] = coopSnap.AllyLethalThreatAny ? 1f : 0f;
            outCand[idx++] = ClampFloat(coopSnap.AllyMeanBlock / 40.0, 0f, 4f);
            outCand[idx++] = ClampFloat(teamBlockGained / 30.0, 0f, 4f);
            outCand[idx++] = ClampFloat(coopSnap.SharedDebuffBurstPotential, 0f, 4f);

            // (a5) v1.6.2 postsim_v2 extra features (39..46)
            int baseBlock = (actor != null && actor.Creature != null) ? Math.Max(0, actor.Creature.Block) : 0;
            int blockGain = Math.Max(0, postBlock - baseBlock);
            bool selfVuln = (actor != null && actor.Creature != null) && LearnedValueStore.HasPowerEntry(actor.Creature, "VULNERABLE");
            double multiHitRatio = 0.0;
            if (!boardCleared && remIncomingRaw > 0.0 && cs != null && cs.Enemies != null)
            {
                double totalIntentDmg = 0.0;
                double multiIntentDmg = 0.0;
                for (int ei = 0; ei < cs.Enemies.Count; ei++)
                {
                    Creature en = cs.Enemies[ei];
                    if (en == null || !en.IsAlive || en.CurrentHp <= 0) continue;
                    if (IsEnemyStunnedInSim(en, sim)) continue;
                    int exDmg = (sim != null && sim.SimExtraDamage.ContainsKey(en)) ? sim.SimExtraDamage[en] : 0;
                    if (en.CurrentHp + Math.Max(0, en.Block) - exDmg <= 0) continue;
                    if (en.Monster == null || en.Monster.NextMove == null || en.Monster.NextMove.Intents == null) continue;
                    for (int ii = 0; ii < en.Monster.NextMove.Intents.Count; ii++)
                    {
                        var atk = en.Monster.NextMove.Intents[ii] as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                        if (atk == null) continue;
                        int reps = Math.Max(1, atk.Repeats);
                        double single = 0.0;
                        try { single = Math.Max(0.0, atk.GetSingleDamage(cs.Allies, en)); }
                        catch (Exception exM) { BattleTraceRecorder.SafePrintErr("[AiTeammate][PostSim] multi-hit intent read failed: " + exM.Message); single = 6.0; }
                        double d = single * reps;
                        totalIntentDmg += d;
                        if (reps >= 2) multiIntentDmg += d;
                    }
                }
                if (totalIntentDmg > 0.0)
                {
                    multiHitRatio = multiIntentDmg / totalIntentDmg;
                }
            }
            int effStartEn = startEnergy;
            if (effStartEn <= 0)
            {
                try
                {
                    effStartEn = (actor != null && actor.PlayerCombatState != null)
                        ? Math.Max(1, actor.PlayerCombatState.MaxEnergy) : 3;
                }
                catch (Exception exEn)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][PostSim] MaxEnergy read failed: " + exEn.Message);
                    effStartEn = 3;
                }
            }
            int artWasted = (sim != null) ? Math.Max(0, sim.SimArtifactWastedDebuffCount) : 0;
            int enrStrTotal = (sim != null) ? Math.Max(0, sim.SimEnrageStrGainedTotal) : 0;
            ComputeV2ExtraFeaturesPure(
                baseBlock,
                blockGain,
                remIncomingRaw,
                selfNetLoss,
                selfVuln,
                multiHitRatio,
                artWasted,
                enrStrTotal,
                postEnergy,
                effStartEn,
                baselineAnyAllyLethal,
                coopSnap.AllyLethalThreatAny,
                outCand,
                idx);

            summary.BoardCleared = boardCleared;
            summary.RemEnemiesAlive = remEnemiesAlive;
            summary.RemEnemyTotalHpClamped = remTotalHpClamped;
            summary.RemEnemyMinHpClamped = remMinHpClamped;
            summary.RemEnemyTotalBlockClamped = remTotalBlockClamped;
            summary.EnemyDmgTotal = Math.Max(enemyDmgTotal, summaryDmg);
            summary.Kills = Math.Max(kills, summaryKills);
            summary.PostBlock = postBlock;
            summary.SelfNetLoss = selfNetLoss;
            summary.RemainingIncomingRaw = remIncomingRaw;
            summary.FatalSelfHarm = fatalSelfHarm;
            summary.CoopSnap = coopSnap;
        }
    }
}
