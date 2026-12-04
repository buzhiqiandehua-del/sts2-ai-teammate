using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.198: Extends DeckDeepSetsEvaluator5_195 marginal valuation
    /// (dV = V(modified) - V(current)) to campfire upgrades, shop card removals,
    /// and relic draft/shop evaluations using the exact same loaded weights.
    /// Zero heap allocations on hot path; fail-open to 0.0 when unloaded.
    /// </summary>
    public static class MacroDeepSets5_198
    {
        public const double UpgradeResidualCap = 12.0;
        public const double RemovalResidualCap = 12.0;
        public const double RelicResidualCap = 15.0;

        public static double LastUpgradeDelta = 0.0;
        public static double LastRemovalDelta = 0.0;
        public static double LastRelicDelta = 0.0;

        [ThreadStatic] static float[] _mCardIn;
        [ThreadStatic] static float[] _mCardInAlt;
        [ThreadStatic] static float[] _mCardH;
        [ThreadStatic] static float[] _mCardHNew;
        [ThreadStatic] static float[] _mRelicIn;
        [ThreadStatic] static float[] _mRelicH;
        [ThreadStatic] static float[] _mSelfSum;
        [ThreadStatic] static float[] _mSelfMean;
        [ThreadStatic] static float[] _mSelfMax;
        [ThreadStatic] static float[] _mSelfSumNew;
        [ThreadStatic] static float[] _mSelfMeanNew;
        [ThreadStatic] static float[] _mSelfMaxNew;
        [ThreadStatic] static float[] _mAllySum;
        [ThreadStatic] static float[] _mAllyMean;
        [ThreadStatic] static float[] _mAllyMax;
        [ThreadStatic] static float[] _mRelicSum;
        [ThreadStatic] static float[] _mRelicMean;
        [ThreadStatic] static float[] _mRelicMax;
        [ThreadStatic] static float[] _mRelicMeanNew;
        [ThreadStatic] static float[] _mRelicMaxNew;
        [ThreadStatic] static float[] _mCtxBuf;

        static void EnsureBuffers()
        {
            if (_mCardIn == null) _mCardIn = new float[DeckDeepSetsEvaluator5_195.CardDim];
            if (_mCardInAlt == null) _mCardInAlt = new float[DeckDeepSetsEvaluator5_195.CardDim];
            if (_mCardH == null) _mCardH = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mCardHNew == null) _mCardHNew = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mRelicIn == null) _mRelicIn = new float[DeckDeepSetsEvaluator5_195.RelicDim];
            if (_mRelicH == null) _mRelicH = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mSelfSum == null) _mSelfSum = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mSelfMean == null) _mSelfMean = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mSelfMax == null) _mSelfMax = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mSelfSumNew == null) _mSelfSumNew = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mSelfMeanNew == null) _mSelfMeanNew = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mSelfMaxNew == null) _mSelfMaxNew = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mAllySum == null) _mAllySum = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mAllyMean == null) _mAllyMean = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mAllyMax == null) _mAllyMax = new float[DeckDeepSetsEvaluator5_195.CardHidden];
            if (_mRelicSum == null) _mRelicSum = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mRelicMean == null) _mRelicMean = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mRelicMax == null) _mRelicMax = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mRelicMeanNew == null) _mRelicMeanNew = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mRelicMaxNew == null) _mRelicMaxNew = new float[DeckDeepSetsEvaluator5_195.RelicHidden];
            if (_mCtxBuf == null) _mCtxBuf = new float[DeckDeepSetsEvaluator5_195.CtxDim];
        }

        static double ClampResidual(double raw, double cap)
        {
            if (double.IsNaN(raw) || double.IsInfinity(raw)) return 0.0;
            if (raw > cap) return cap;
            if (raw < -cap) return -cap;
            return raw;
        }

        public static bool UpgradeMarginalFromRaw(
            float[][] selfCards, int selfCount,
            float[][] allyCards, int allyCount,
            float[][] relics, int relicCount,
            float[] ctx10, int replaceIdx, float[] upgradedCard18, out double deltaV)
        {
            deltaV = 0.0;
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || selfCards == null || selfCount <= 0
                || replaceIdx < 0 || replaceIdx >= selfCount
                || upgradedCard18 == null || upgradedCard18.Length < DeckDeepSetsEvaluator5_195.CardDim)
            {
                return false;
            }
            EnsureBuffers();
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(selfCards, selfCount, _mSelfSum, _mSelfMean, _mSelfMax);
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(allyCards, allyCount, _mAllySum, _mAllyMean, _mAllyMax);
            DeckDeepSetsEvaluator5_195.PoolRelicSetRaw(relics, relicCount, _mRelicSum, _mRelicMean, _mRelicMax);

            double vBase;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, ctx10, out vBase))
                return false;

            DeckDeepSetsEvaluator5_195.EncodeCardRaw(selfCards[replaceIdx], _mCardH);
            DeckDeepSetsEvaluator5_195.EncodeCardRaw(upgradedCard18, _mCardHNew);
            float inv = 1f / selfCount;
            bool needMaxScan = false;
            for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
            {
                _mSelfSumNew[h] = _mSelfSum[h] - _mCardH[h] + _mCardHNew[h];
                _mSelfMeanNew[h] = _mSelfSumNew[h] * inv;
                if (_mCardH[h] >= _mSelfMax[h] - 1e-6f && _mCardHNew[h] < _mSelfMax[h]) needMaxScan = true;
                _mSelfMaxNew[h] = _mCardHNew[h] > _mSelfMax[h] ? _mCardHNew[h] : _mSelfMax[h];
            }
            if (needMaxScan)
            {
                for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mSelfMaxNew[h] = 0f;
                for (int c = 0; c < selfCount; c++)
                {
                    float[] feat = (c == replaceIdx) ? upgradedCard18 : selfCards[c];
                    if (feat == null) continue;
                    DeckDeepSetsEvaluator5_195.EncodeCardRaw(feat, _mCardH);
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                    {
                        if (c == 0 || _mCardH[h] > _mSelfMaxNew[h]) _mSelfMaxNew[h] = _mCardH[h];
                    }
                }
            }

            double vNew;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMeanNew, _mSelfMaxNew, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, ctx10, out vNew))
                return false;
            deltaV = vNew - vBase;
            return !double.IsNaN(deltaV) && !double.IsInfinity(deltaV);
        }

        public static bool RemovalMarginalFromRaw(
            float[][] selfCards, int selfCount,
            float[][] allyCards, int allyCount,
            float[][] relics, int relicCount,
            float[] ctx10, int removeIdx, out double deltaV)
        {
            deltaV = 0.0;
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || selfCards == null || selfCount <= 1
                || removeIdx < 0 || removeIdx >= selfCount)
            {
                return false;
            }
            EnsureBuffers();
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(selfCards, selfCount, _mSelfSum, _mSelfMean, _mSelfMax);
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(allyCards, allyCount, _mAllySum, _mAllyMean, _mAllyMax);
            DeckDeepSetsEvaluator5_195.PoolRelicSetRaw(relics, relicCount, _mRelicSum, _mRelicMean, _mRelicMax);

            double vBase;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, ctx10, out vBase))
                return false;

            for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
            {
                _mSelfSumNew[h] = 0f;
                _mSelfMaxNew[h] = 0f;
            }
            int kept = 0;
            for (int c = 0; c < selfCount; c++)
            {
                if (c == removeIdx) continue;
                float[] feat = selfCards[c];
                if (feat == null) continue;
                DeckDeepSetsEvaluator5_195.EncodeCardRaw(feat, _mCardH);
                for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                {
                    _mSelfSumNew[h] += _mCardH[h];
                    if (kept == 0 || _mCardH[h] > _mSelfMaxNew[h]) _mSelfMaxNew[h] = _mCardH[h];
                }
                kept++;
            }
            if (kept <= 0) return false;
            float inv = 1f / kept;
            for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mSelfMeanNew[h] = _mSelfSumNew[h] * inv;

            double vNew;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMeanNew, _mSelfMaxNew, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, ctx10, out vNew))
                return false;
            deltaV = vNew - vBase;
            return !double.IsNaN(deltaV) && !double.IsInfinity(deltaV);
        }

        public static bool RelicMarginalFromRaw(
            float[][] selfCards, int selfCount,
            float[][] allyCards, int allyCount,
            float[][] relics, int relicCount,
            float[] ctx10, float[] candRelic12, out double deltaV)
        {
            deltaV = 0.0;
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || candRelic12 == null || candRelic12.Length < DeckDeepSetsEvaluator5_195.RelicDim)
            {
                return false;
            }
            EnsureBuffers();
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(selfCards, selfCount, _mSelfSum, _mSelfMean, _mSelfMax);
            DeckDeepSetsEvaluator5_195.PoolCardSetRaw(allyCards, allyCount, _mAllySum, _mAllyMean, _mAllyMax);
            DeckDeepSetsEvaluator5_195.PoolRelicSetRaw(relics, relicCount, _mRelicSum, _mRelicMean, _mRelicMax);

            double vBase;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, ctx10, out vBase))
                return false;

            DeckDeepSetsEvaluator5_195.EncodeRelicRaw(candRelic12, _mRelicH);
            float invNew = 1f / (relicCount + 1);
            for (int h = 0; h < DeckDeepSetsEvaluator5_195.RelicHidden; h++)
            {
                _mRelicMeanNew[h] = (_mRelicSum[h] + _mRelicH[h]) * invNew;
                _mRelicMaxNew[h] = (relicCount <= 0 || _mRelicH[h] > _mRelicMax[h]) ? _mRelicH[h] : _mRelicMax[h];
            }
            double vNew;
            if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMeanNew, _mRelicMaxNew, ctx10, out vNew))
                return false;
            deltaV = vNew - vBase;
            return !double.IsNaN(deltaV) && !double.IsInfinity(deltaV);
        }

        static void PopulateSharedContext(Player actor, IRunState runState, out Player ally, out int selfCount, out int allyCount, out int relicCount)
        {
            selfCount = 0;
            allyCount = 0;
            relicCount = 0;
            ally = null;

            for (int i = 0; i < DeckDeepSetsEvaluator5_195.CardHidden; i++) { _mSelfSum[i] = 0f; _mSelfMean[i] = 0f; _mSelfMax[i] = 0f; }
            for (int i = 0; i < DeckDeepSetsEvaluator5_195.CardHidden; i++) { _mAllySum[i] = 0f; _mAllyMean[i] = 0f; _mAllyMax[i] = 0f; }
            for (int i = 0; i < DeckDeepSetsEvaluator5_195.RelicHidden; i++) { _mRelicSum[i] = 0f; _mRelicMean[i] = 0f; _mRelicMax[i] = 0f; }

            if (actor != null && actor.Deck != null && actor.Deck.Cards != null)
            {
                var cards = actor.Deck.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var dc = cards[i];
                    if (dc == null || dc.Id == null) continue;
                    double ema = 0.0;
                    try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                    DeckDeepSetsEvaluator5_195.ExtractCardFeatures(dc, ema, _mCardIn);
                    DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                    {
                        _mSelfSum[h] += _mCardH[h];
                        if (selfCount == 0 || _mCardH[h] > _mSelfMax[h]) _mSelfMax[h] = _mCardH[h];
                    }
                    selfCount++;
                }
                if (selfCount > 0)
                {
                    float inv = 1f / selfCount;
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mSelfMean[h] = _mSelfSum[h] * inv;
                }
            }

            if (runState != null && runState.Players != null)
            {
                for (int i = 0; i < runState.Players.Count; i++)
                {
                    var pl = runState.Players[i];
                    if (pl != null && !object.ReferenceEquals(pl, actor)) { ally = pl; break; }
                }
            }
            if (ally != null && ally.Deck != null && ally.Deck.Cards != null)
            {
                var ac = ally.Deck.Cards;
                for (int i = 0; i < ac.Count; i++)
                {
                    var dc = ac[i];
                    if (dc == null || dc.Id == null) continue;
                    double ema = 0.0;
                    try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                    DeckDeepSetsEvaluator5_195.ExtractCardFeatures(dc, ema, _mCardIn);
                    DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                    {
                        _mAllySum[h] += _mCardH[h];
                        if (allyCount == 0 || _mCardH[h] > _mAllyMax[h]) _mAllyMax[h] = _mCardH[h];
                    }
                    allyCount++;
                }
                if (allyCount > 0)
                {
                    float inv = 1f / allyCount;
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mAllyMean[h] = _mAllySum[h] * inv;
                }
            }

            if (runState != null && runState.Players != null)
            {
                for (int pi = 0; pi < runState.Players.Count; pi++)
                {
                    var pl = runState.Players[pi];
                    if (pl == null || pl.Relics == null) continue;
                    for (int ri = 0; ri < pl.Relics.Count; ri++)
                    {
                        var rel = pl.Relics[ri];
                        if (rel == null || rel.Id == null) continue;
                        DeckDeepSetsEvaluator5_195.ExtractRelicFeaturesFromId(rel.Id.Entry ?? rel.Id.ToString(), _mRelicIn);
                        DeckDeepSetsEvaluator5_195.EncodeRelicRaw(_mRelicIn, _mRelicH);
                        for (int h = 0; h < DeckDeepSetsEvaluator5_195.RelicHidden; h++)
                        {
                            _mRelicSum[h] += _mRelicH[h];
                            if (relicCount == 0 || _mRelicH[h] > _mRelicMax[h]) _mRelicMax[h] = _mRelicH[h];
                        }
                        relicCount++;
                    }
                }
                if (relicCount > 0)
                {
                    float inv = 1f / relicCount;
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.RelicHidden; h++) _mRelicMean[h] = _mRelicSum[h] * inv;
                }
            }

            RunState rsConcrete = runState as RunState;
            int act = rsConcrete != null ? (rsConcrete.CurrentActIndex + 1) : 1;
            int floor = rsConcrete != null ? rsConcrete.TotalFloor : 0;
            double selfHpR = (actor != null && actor.Creature != null && actor.Creature.MaxHp > 0)
                ? (double)actor.Creature.CurrentHp / actor.Creature.MaxHp : 1.0;
            double allyHpR = (ally != null && ally.Creature != null && ally.Creature.MaxHp > 0)
                ? (double)ally.Creature.CurrentHp / ally.Creature.MaxHp : 0.0;
            string mapKind = "";
            string bossId = "";
            try
            {
                mapKind = Act1StrategyLive5_189.ReadMapKind(rsConcrete) ?? "";
                bossId = Act1StrategyLive5_189.ReadBossId(rsConcrete) ?? "";
            }
            catch { }
            string charId = (actor != null && actor.Character != null && actor.Character.Id != null)
                ? (actor.Character.Id.Entry ?? "") : "";
            int partySize = (runState != null && runState.Players != null && runState.Players.Count >= 2)
                ? runState.Players.Count : 2;
            DeckDeepSetsEvaluator5_195.ExtractContextFeatures(act, floor, selfCount, allyCount, selfHpR, allyHpR,
                bossId.ToUpperInvariant().Contains("VANTOM"),
                mapKind.ToUpperInvariant().Contains("OVERGROWTH"),
                mapKind.ToUpperInvariant().Contains("UNDERDOCKS"),
                charId, partySize, _mCtxBuf);
        }

        static void ExtractUpgradedCardFeatures(CardModel card, double ema, float[] dst)
        {
            DeckDeepSetsEvaluator5_195.ExtractCardFeatures(card, ema, dst);
            dst[5] = 1f;
            try
            {
                CardUpgradeDiff diff = CardUpgradeDiffEvaluator.GetDiff(card);
                if (diff != null && diff.Valid)
                {
                    if (diff.CostDelta != 0)
                        dst[0] = DeckDeepSetsEvaluator5_195.Clamp01(Math.Max(0, diff.CostAfter) / 5f);
                    decimal dmgD = diff.VarDelta("Damage");
                    if (dmgD != 0m)
                    {
                        decimal afterDmg = 0m;
                        if (diff.VarsAfter.TryGetValue("Damage", out afterDmg) && afterDmg > 0m)
                            dst[8] = DeckDeepSetsEvaluator5_195.Clamp01((float)afterDmg / 40f);
                    }
                    decimal blkD = diff.VarDelta("Block");
                    if (blkD != 0m)
                    {
                        decimal afterBlk = 0m;
                        if (diff.VarsAfter.TryGetValue("Block", out afterBlk) && afterBlk > 0m)
                            dst[9] = DeckDeepSetsEvaluator5_195.Clamp01((float)afterBlk / 40f);
                    }
                    decimal drD = diff.VarDelta("Cards");
                    if (drD != 0m)
                    {
                        decimal afterDr = 0m;
                        if (diff.VarsAfter.TryGetValue("Cards", out afterDr) && afterDr > 0m)
                            dst[12] = DeckDeepSetsEvaluator5_195.Clamp01((float)afterDr / 5f);
                    }
                    return;
                }
            }
            catch { }

            string rawUpg = (card != null && card.Id != null ? (card.Id.Entry ?? "") : "") + "+1";
            DeckDeepSetsEvaluator5_195.ExtractCardFeaturesFromId(rawUpg, ema, _mCardInAlt);
            if (_mCardInAlt[8] > dst[8]) dst[8] = _mCardInAlt[8];
            if (_mCardInAlt[9] > dst[9]) dst[9] = _mCardInAlt[9];
            if (_mCardInAlt[0] < dst[0]) dst[0] = _mCardInAlt[0];
        }

        public static double ScoreUpgradeMarginalResidual(CardModel card, Player actor, RunState runState)
        {
            LastUpgradeDelta = 0.0;
            CrossAttnDraftEvaluator5_208.MaybeReload();
            if (CrossAttnDraftEvaluator5_208.IsLoaded && card != null && !card.IsUpgraded && actor != null)
            {
                double ca = CrossAttnDraftEvaluator5_208.ScoreUpgradeMarginalResidual(card, actor, runState);
                LastUpgradeDelta = ca;
                return ca;
            }
            DeckDeepSetsEvaluator5_195.MaybeReload();
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || card == null || card.IsUpgraded) return 0.0;
            if (actor == null || actor.Deck == null || actor.Deck.Cards == null || actor.Deck.Cards.Count <= 0) return 0.0;
            EnsureBuffers();
            try
            {
                Player ally;
                int selfCount, allyCount, relicCount;
                PopulateSharedContext(actor, runState, out ally, out selfCount, out allyCount, out relicCount);
                if (selfCount <= 0) return 0.0;

                double vBase;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, _mCtxBuf, out vBase))
                    return 0.0;

                double cardEma = 0.0;
                try { if (card.Id != null) cardEma = LearnedValueStore.GetCardBonus(card.Id.Entry); } catch { }
                DeckDeepSetsEvaluator5_195.ExtractCardFeatures(card, cardEma, _mCardIn);
                DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);
                ExtractUpgradedCardFeatures(card, cardEma, _mCardInAlt);
                DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardInAlt, _mCardHNew);

                bool needMaxScan = false;
                for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                {
                    _mSelfSumNew[h] = _mSelfSum[h] - _mCardH[h] + _mCardHNew[h];
                    _mSelfMeanNew[h] = _mSelfSumNew[h] / selfCount;
                    if (_mCardH[h] >= _mSelfMax[h] - 1e-6f && _mCardHNew[h] < _mSelfMax[h])
                    {
                        needMaxScan = true;
                    }
                    _mSelfMaxNew[h] = _mCardHNew[h] > _mSelfMax[h] ? _mCardHNew[h] : _mSelfMax[h];
                }

                if (needMaxScan)
                {
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mSelfMaxNew[h] = 0f;
                    var cards = actor.Deck.Cards;
                    bool replaced = false;
                    int seen = 0;
                    for (int i = 0; i < cards.Count; i++)
                    {
                        var dc = cards[i];
                        if (dc == null || dc.Id == null) continue;
                        if (!replaced && object.ReferenceEquals(dc, card))
                        {
                            replaced = true;
                            for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                            {
                                if (seen == 0 || _mCardHNew[h] > _mSelfMaxNew[h]) _mSelfMaxNew[h] = _mCardHNew[h];
                            }
                        }
                        else
                        {
                            double ema = 0.0;
                            try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                            DeckDeepSetsEvaluator5_195.ExtractCardFeatures(dc, ema, _mCardIn);
                            DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);
                            for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                            {
                                if (seen == 0 || _mCardH[h] > _mSelfMaxNew[h]) _mSelfMaxNew[h] = _mCardH[h];
                            }
                        }
                        seen++;
                    }
                }

                double vNew;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMeanNew, _mSelfMaxNew, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, _mCtxBuf, out vNew))
                    return 0.0;

                double r = ClampResidual(DeckDeepSetsEvaluator5_195.Alpha * DeckDeepSetsEvaluator5_195.Scale * (vNew - vBase), UpgradeResidualCap);
                LastUpgradeDelta = r;
                return r;
            }
            catch
            {
                return 0.0;
            }
        }

        public static double ScoreRemovalMarginalResidual(CardModel card, Player actor, RunState runState)
        {
            LastRemovalDelta = 0.0;
            CrossAttnDraftEvaluator5_208.MaybeReload();
            if (CrossAttnDraftEvaluator5_208.IsLoaded && card != null && actor != null && actor.Deck != null && actor.Deck.Cards != null && actor.Deck.Cards.Count > 1)
            {
                double ca = CrossAttnDraftEvaluator5_208.ScoreRemovalMarginalResidual(card, actor, runState);
                LastRemovalDelta = ca;
                return ca;
            }
            DeckDeepSetsEvaluator5_195.MaybeReload();
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || card == null) return 0.0;
            if (actor == null || actor.Deck == null || actor.Deck.Cards == null || actor.Deck.Cards.Count <= 1) return 0.0;
            EnsureBuffers();
            try
            {
                Player ally;
                int selfCount, allyCount, relicCount;
                PopulateSharedContext(actor, runState, out ally, out selfCount, out allyCount, out relicCount);
                if (selfCount <= 1) return 0.0;

                double vBase;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, _mCtxBuf, out vBase))
                    return 0.0;

                double cardEma = 0.0;
                try { if (card.Id != null) cardEma = LearnedValueStore.GetCardBonus(card.Id.Entry); } catch { }
                DeckDeepSetsEvaluator5_195.ExtractCardFeatures(card, cardEma, _mCardIn);
                DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);

                bool needMaxScan = false;
                float invNew = 1f / (selfCount - 1);
                for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                {
                    _mSelfSumNew[h] = _mSelfSum[h] - _mCardH[h];
                    _mSelfMeanNew[h] = _mSelfSumNew[h] * invNew;
                    if (_mCardH[h] >= _mSelfMax[h] - 1e-6f) needMaxScan = true;
                    _mSelfMaxNew[h] = _mSelfMax[h];
                }

                if (needMaxScan)
                {
                    for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++) _mSelfMaxNew[h] = 0f;
                    var cards = actor.Deck.Cards;
                    bool skipped = false;
                    int kept = 0;
                    for (int i = 0; i < cards.Count; i++)
                    {
                        var dc = cards[i];
                        if (dc == null || dc.Id == null) continue;
                        if (!skipped && object.ReferenceEquals(dc, card)) { skipped = true; continue; }
                        double ema = 0.0;
                        try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                        DeckDeepSetsEvaluator5_195.ExtractCardFeatures(dc, ema, _mCardIn);
                        DeckDeepSetsEvaluator5_195.EncodeCardRaw(_mCardIn, _mCardH);
                        for (int h = 0; h < DeckDeepSetsEvaluator5_195.CardHidden; h++)
                        {
                            if (kept == 0 || _mCardH[h] > _mSelfMaxNew[h]) _mSelfMaxNew[h] = _mCardH[h];
                        }
                        kept++;
                    }
                }

                double vNew;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMeanNew, _mSelfMaxNew, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, _mCtxBuf, out vNew))
                    return 0.0;

                double r = ClampResidual(DeckDeepSetsEvaluator5_195.Alpha * DeckDeepSetsEvaluator5_195.Scale * (vNew - vBase), RemovalResidualCap);
                LastRemovalDelta = r;
                return r;
            }
            catch
            {
                return 0.0;
            }
        }

        public static double ScoreRelicMarginalResidual(string relicId, Player actor, IRunState runState)
        {
            LastRelicDelta = 0.0;
            CrossAttnDraftEvaluator5_208.MaybeReload();
            if (CrossAttnDraftEvaluator5_208.IsLoaded && !string.IsNullOrEmpty(relicId) && actor != null)
            {
                double ca = CrossAttnDraftEvaluator5_208.ScoreRelicIdMarginalResidual(relicId, actor, runState as RunState);
                LastRelicDelta = ca;
                return ca;
            }
            DeckDeepSetsEvaluator5_195.MaybeReload();
            if (!DeckDeepSetsEvaluator5_195.IsLoaded || string.IsNullOrEmpty(relicId)) return 0.0;
            EnsureBuffers();
            try
            {
                Player ally;
                int selfCount, allyCount, relicCount;
                PopulateSharedContext(actor, runState, out ally, out selfCount, out allyCount, out relicCount);

                double vBase;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMean, _mRelicMax, _mCtxBuf, out vBase))
                    return 0.0;

                DeckDeepSetsEvaluator5_195.ExtractRelicFeaturesFromId(relicId, _mRelicIn);
                DeckDeepSetsEvaluator5_195.EncodeRelicRaw(_mRelicIn, _mRelicH);
                float invNew = 1f / (relicCount + 1);
                for (int h = 0; h < DeckDeepSetsEvaluator5_195.RelicHidden; h++)
                {
                    _mRelicMeanNew[h] = (_mRelicSum[h] + _mRelicH[h]) * invNew;
                    _mRelicMaxNew[h] = (relicCount == 0 || _mRelicH[h] > _mRelicMax[h]) ? _mRelicH[h] : _mRelicMax[h];
                }

                double vNew;
                if (!DeckDeepSetsEvaluator5_195.ForwardFromPooledRaw(_mSelfMean, _mSelfMax, _mAllyMean, _mAllyMax, _mRelicMeanNew, _mRelicMaxNew, _mCtxBuf, out vNew))
                    return 0.0;

                double r = ClampResidual(DeckDeepSetsEvaluator5_195.Alpha * DeckDeepSetsEvaluator5_195.Scale * (vNew - vBase), RelicResidualCap);
                LastRelicDelta = r;
                return r;
            }
            catch
            {
                return 0.0;
            }
        }
    }
}
