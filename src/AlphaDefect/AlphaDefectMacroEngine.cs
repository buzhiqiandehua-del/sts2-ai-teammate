using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate.AlphaDefect
{
    public sealed class MacroDecisionResult
    {
        public bool Success;
        public int ChosenIndex;
        public bool IsSkip;
        public double ChosenLogit;
        public double StateValue;
        public int FrameOovCount;
        public float[] AllLogits;
        public string ChosenLabel;
        public string FallbackReason;
    }

    /// <summary>
    /// Directive #5.248 Task 2 & Task 3:
    /// Native FP32 ONNX evaluator for AlphaDefect Phase 2A macro decisions:
    ///   (1) Card Reward (pick card vs SKIP),
    ///   (2) Relic Choice (treasure / boss / ancient event),
    ///   (3) Campfire / RestSite (Heal vs Smith + CardSelect smith target).
    /// Non-IRONCLAD characters or any ONNX load/inference error fail open to `neural`.
    /// </summary>
    public static class AlphaDefectMacroEngine
    {
        private static readonly object _attrLock = new object();
        private static readonly Dictionary<ulong, MacroDecisionResult> _lastAttrByPlayer =
            new Dictionary<ulong, MacroDecisionResult>();
        private static MacroDecisionResult _lastAttrAny;

        public static bool IsActiveForPlayer(Player player)
        {
            if (AiTeammate.SpireNetBrainAdapter.IsEnabled) return true;
            OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered();
            OrtNativeBootstrap.LogStartupBannerIfSelected();
            if (!AlphaDefectSessionManager.IsAlphaDefectBackendSelected()) return false;
            return AlphaDefectSessionManager.IsSupportedCharacter(player);
        }

        private static MacroDecisionResult MapSpireNetCardRewardResult(
            SpireHost.Driver.LegalAction chosen,
            int optionCount,
            bool allowSkip,
            List<SpireHost.Driver.LegalAction> ranked = null)
        {
            int logitLen = optionCount + (allowSkip ? 1 : 0);
            float[] logits = new float[logitLen];
            for (int i = 0; i < logitLen; i++) logits[i] = -5.0f;
            if (ranked != null && ranked.Count > 0)
            {
                for (int ri = 0; ri < ranked.Count; ri++)
                {
                    var a = ranked[ri];
                    float score = 10.0f - ri * 1.0f;
                    if (a.Verb == SpireHost.Driver.Verb.PickOfferCard && a.Source.Index >= 0 && a.Source.Index < optionCount)
                    {
                        if (score > logits[a.Source.Index]) logits[a.Source.Index] = score;
                    }
                    else if ((a.Verb == SpireHost.Driver.Verb.Skip || a.Verb == SpireHost.Driver.Verb.ChooseOption) && allowSkip && optionCount < logitLen)
                    {
                        if (score > logits[optionCount]) logits[optionCount] = score;
                    }
                }
            }
            if (chosen.Verb == SpireHost.Driver.Verb.PickOfferCard && chosen.Source.Index >= 0 && chosen.Source.Index < optionCount)
            {
                if (logits[chosen.Source.Index] < 10.0f) logits[chosen.Source.Index] = 10.0f;
                return new MacroDecisionResult { Success = true, ChosenIndex = chosen.Source.Index, IsSkip = false, ChosenLabel = "spirenet:card", AllLogits = logits, ChosenLogit = logits[chosen.Source.Index] };
            }
            if ((chosen.Verb == SpireHost.Driver.Verb.Skip || chosen.Verb == SpireHost.Driver.Verb.ChooseOption) && allowSkip)
            {
                if (optionCount < logitLen && logits[optionCount] < 10.0f) logits[optionCount] = 10.0f;
                return new MacroDecisionResult { Success = true, ChosenIndex = -1, IsSkip = true, ChosenLabel = "spirenet:skip", AllLogits = logits, ChosenLogit = optionCount < logitLen ? logits[optionCount] : 10.0f };
            }
            return null;
        }

        private static MacroDecisionResult TrySpireNetCardRewardOptions(
            Player player,
            RunState runState,
            IReadOnlyList<CardCreationResult> options,
            bool allowSkip,
            CardReward activeReward)
        {
            int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            bool ok = false;
            if (activeReward != null)
            {
                IReadOnlyList<MegaCrit.Sts2.Core.Entities.CardRewardAlternatives.CardRewardAlternative> alts = null;
                try { alts = MegaCrit.Sts2.Core.Entities.CardRewardAlternatives.CardRewardAlternative.Generate(activeReward); } catch { }
                if ((alts == null || alts.Count == 0) && allowSkip)
                {
                    alts = new[] { new MegaCrit.Sts2.Core.Entities.CardRewardAlternatives.CardRewardAlternative("SKIP", MegaCrit.Sts2.Core.Entities.Rewards.PostAlternateCardRewardAction.EndSelectionAndDoNotCompleteReward) };
                }
                ok = AiTeammate.SpireNetBrainAdapter.TryDecideCardReward(runState, seat, activeReward, options, alts, out chosen, out ranked);
            }
            else
            {
                var models = new List<CardModel>(options.Count);
                for (int i = 0; i < options.Count; i++) models.Add(options[i] != null ? options[i].Card : null);
                ok = AiTeammate.SpireNetBrainAdapter.TryDecideCardRewardFromModels(runState, seat, models, allowSkip, out chosen, out ranked);
            }
            if (!ok) return null;
            MacroDecisionResult res = MapSpireNetCardRewardResult(chosen, options.Count, allowSkip, ranked);
            if (res != null && res.Success) SetLastAttribution(player, res);
            return res;
        }

        private static MacroDecisionResult TrySpireNetRelicChoice(
            Player player,
            RunState runState,
            IReadOnlyList<RelicModel> relics,
            ICollection<int> takenIndices,
            bool allowSkip)
        {
            int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!AiTeammate.SpireNetBrainAdapter.TryDecideTreasure(RunManager.Instance, seat, player, relics, out chosen, out ranked))
            {
                return null;
            }
            for (int i = 0; i < ranked.Count; i++)
            {
                var a = ranked[i];
                if (a.Verb == SpireHost.Driver.Verb.Skip && allowSkip)
                {
                    var rSkip = new MacroDecisionResult { Success = true, ChosenIndex = -1, IsSkip = true, ChosenLabel = "spirenet:treasure_skip" };
                    SetLastAttribution(player, rSkip);
                    return rSkip;
                }
                if (a.Verb == SpireHost.Driver.Verb.ChooseOption && a.Source.Kind == SpireHost.Driver.RefKind.TreasureRelic)
                {
                    int idx = a.Source.Index;
                    if (idx < 0 || idx >= relics.Count || relics[idx] == null) continue;
                    if (takenIndices != null && takenIndices.Contains(idx)) continue;
                    var rPick = new MacroDecisionResult { Success = true, ChosenIndex = idx, IsSkip = false, ChosenLabel = "spirenet:treasure" };
                    SetLastAttribution(player, rPick);
                    return rPick;
                }
            }
            return null;
        }

        private static MacroDecisionResult TrySpireNetEvent(
            Player player,
            RunState runState,
            EventModel ev,
            IReadOnlyList<EventOption> options,
            IReadOnlyList<int> validIndices)
        {
            int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!AiTeammate.SpireNetBrainAdapter.TryDecideEvent(RunManager.Instance, seat, player, ev, out chosen, out ranked))
            {
                return null;
            }
            for (int i = 0; i < ranked.Count; i++)
            {
                var a = ranked[i];
                if (a.Verb != SpireHost.Driver.Verb.ChooseOption || a.Source.Kind != SpireHost.Driver.RefKind.EventOption) continue;
                int idx = a.Source.Index;
                if (idx < 0 || idx >= options.Count || options[idx] == null || options[idx].IsLocked) continue;
                if (validIndices != null && validIndices.Count > 0)
                {
                    bool foundValid = false;
                    for (int vi = 0; vi < validIndices.Count; vi++)
                    {
                        if (validIndices[vi] == idx) { foundValid = true; break; }
                    }
                    if (!foundValid) continue;
                }
                var rEv = new MacroDecisionResult { Success = true, ChosenIndex = idx, IsSkip = false, ChosenLabel = "spirenet:event" };
                SetLastAttribution(player, rEv);
                return rEv;
            }
            return null;
        }

        private static MacroDecisionResult TrySpireNetShop(
            Player player,
            RunState runState,
            IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers)
        {
            int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
            SpireHost.Driver.LegalAction chosen;
            List<SpireHost.Driver.LegalAction> ranked;
            if (!AiTeammate.SpireNetBrainAdapter.TryDecideShop(RunManager.Instance, seat, player, null, out chosen, out ranked))
            {
                return null;
            }
            for (int i = 0; i < ranked.Count; i++)
            {
                var a = ranked[i];
                if (a.Verb == SpireHost.Driver.Verb.Proceed)
                {
                    var rLeave = new MacroDecisionResult { Success = true, ChosenIndex = -1, IsSkip = true, ChosenLabel = "spirenet:shop_leave" };
                    SetLastAttribution(player, rLeave);
                    return rLeave;
                }
                if (a.Verb == SpireHost.Driver.Verb.ChooseOption && a.Source.Kind == SpireHost.Driver.RefKind.ShopEntry)
                {
                    var entry = a.Source.ShopEntry;
                    for (int oi = 0; oi < offers.Count; oi++)
                    {
                        if (offers[oi] != null && ReferenceEquals(offers[oi].EntryObject, entry))
                        {
                            var rBuy = new MacroDecisionResult { Success = true, ChosenIndex = oi, IsSkip = false, ChosenLabel = "spirenet:shop_buy" };
                            SetLastAttribution(player, rBuy);
                            return rBuy;
                        }
                    }
                }
            }
            return null;
        }

        public static void FlushOovSummary()
        {
            try
            {
                OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered();
                if (!AlphaDefectSessionManager.IsAlphaDefectBackendSelected()) return;
                List<KeyValuePair<string, AlphaDefectVocab>> vocabs = AlphaDefectSessionManager.GetAllTrackedVocabsByCharacter();
                for (int i = 0; i < vocabs.Count; i++)
                {
                    string charKey = vocabs[i].Key;
                    AlphaDefectVocab vocab = vocabs[i].Value;
                    if (vocab == null) continue;
                    long lookups, unk;
                    List<KeyValuePair<string, int>> top;
                    vocab.GetOovStats(out lookups, out unk, out top);
                    if (lookups <= 0) continue;
                    HeadlessClimbRuntime.Log(vocab.FormatOovSummary(charKey));
                }
            }
            catch (Exception ex)
            {
                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] FlushOovSummary error: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        public static void SetLastAttribution(Player player, MacroDecisionResult res)
        {
            if (res == null || !res.Success) return;
            lock (_attrLock)
            {
                _lastAttrAny = res;
                if (player != null)
                {
                    _lastAttrByPlayer[player.NetId] = res;
                }
            }
        }

        public static void SetLastAttributionByNetId(ulong playerNetId, MacroDecisionResult res)
        {
            if (res == null || !res.Success) return;
            lock (_attrLock)
            {
                _lastAttrAny = res;
                _lastAttrByPlayer[playerNetId] = res;
            }
        }

        public static MacroDecisionResult GetLastAttributionByNetId(ulong playerNetId)
        {
            MacroDecisionResult res = null;
            lock (_attrLock)
            {
                _lastAttrByPlayer.TryGetValue(playerNetId, out res);
            }
            return res;
        }

        public static bool EvaluateShouldOffloadOnnxAsync(bool isHeadless, bool isDualAiTestEnv, bool isMobilePlatform, bool isHighPerfCombatAi)
        {
            return !isHeadless && !isDualAiTestEnv && isMobilePlatform && !isHighPerfCombatAi;
        }

        public static bool ShouldOffloadOnnxAsync()
        {
            return EvaluateShouldOffloadOnnxAsync(
                HeadlessClimbRuntime.IsHeadlessActive,
                LocalDuoHost.IsDualAiTestEnv(),
                FlowCoordinator.IsMobilePlatform(),
                FlowCoordinator.IsHighPerformanceCombatAiEffective());
        }

        public static Task<MacroDecisionResult> EvaluateFrameAsync(
            AlphaDefectSessionManager.SessionLease lease,
            MacroEncodedFrame frame,
            CancellationToken ct = default(CancellationToken))
        {
            if (lease == null || !lease.IsValid || lease.Session == null || frame == null || frame.NumCands <= 0 || frame.NumTokens <= 0)
            {
                if (lease != null) lease.Dispose();
                return Task.FromResult(Fail("session-or-frame-invalid"));
            }

            if (!ShouldOffloadOnnxAsync())
            {
                using (lease)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return Task.FromResult(Fail("cancelled"));
                    }
                    return Task.FromResult(EvaluateFrame(lease.Session, frame));
                }
            }

            return Task.Run(delegate()
            {
                using (lease)
                {
                    try
                    {
                        if (ct.IsCancellationRequested)
                        {
                            return Fail("cancelled");
                        }
                        return EvaluateFrame(lease.Session, frame);
                    }
                    catch (Exception ex)
                    {
                        string detail = ex.GetType().Name + ": " + ex.Message;
                        HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] EvaluateFrameAsync error: " + detail);
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][AlphaDefect] EvaluateFrameAsync error: " + detail);
                        return Fail("async-eval-exception:" + ex.GetType().Name);
                    }
                }
            });
        }

        public static MacroDecisionResult CommitAsyncDecisionIfFresh(
            ulong playerNetId,
            MacroDecisionResult res,
            int capturedRunGen,
            int capturedRoomGen,
            Func<int, bool> isRunGenCurrent,
            Func<int, bool> isRoomGenCurrent)
        {
            bool runFresh = isRunGenCurrent != null && isRunGenCurrent(capturedRunGen);
            bool roomFresh = isRoomGenCurrent != null && isRoomGenCurrent(capturedRoomGen);
            if (!runFresh || !roomFresh)
            {
                return Fail("stale-generation");
            }
            if (res == null)
            {
                return Fail("null-result");
            }
            if (res.Success)
            {
                SetLastAttributionByNetId(playerNetId, res);
            }
            return res;
        }

        public static int SelectBestAvailableRelicIndex(float[] allLogits, int relicCount, HashSet<int> takenIndices)
        {
            if (allLogits == null || relicCount <= 0) return -1;
            int limit = Math.Min(relicCount, allLogits.Length);
            int bestIdx = -1;
            double bestLogit = double.NegativeInfinity;
            for (int i = 0; i < limit; i++)
            {
                if (takenIndices != null && takenIndices.Contains(i)) continue;
                float lg = allLogits[i];
                if (float.IsNaN(lg) || float.IsInfinity(lg)) continue;
                if (lg > bestLogit)
                {
                    bestLogit = lg;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        public static string GetLastAttributionJson(Player player)
        {
            MacroDecisionResult res = null;
            lock (_attrLock)
            {
                if (player != null) _lastAttrByPlayer.TryGetValue(player.NetId, out res);
                if (res == null) res = _lastAttrAny;
            }
            return BuildAttributionFieldsJson(res, player);
        }

        public static string BuildAttributionFieldsJson(MacroDecisionResult res, Player actor)
        {
            int deckSize = (actor != null && actor.Deck != null && actor.Deck.Cards != null) ? actor.Deck.Cards.Count : 0;
            if (res == null)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "\"deck_size\":{0}",
                    deckSize);
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "\"ad_logit\":{0:F4},\"ad_value\":{1:F4},\"ad_oov_count\":{2},\"deck_size\":{3}",
                res.ChosenLogit,
                res.StateValue,
                res.FrameOovCount,
                deckSize);
        }

        // ================================================================ Entrypoint 1: Card Reward

        public static MacroDecisionResult EvaluateCardRewardOptions(
            Player player,
            RunState runState,
            IReadOnlyList<CardCreationResult> options,
            bool allowSkip,
            IReadOnlyList<string> altOptionIds = null,
            IReadOnlyList<Reward> unclaimedOtherRewards = null,
            CardReward activeReward = null)
        {
            try
            {
                if (options == null || options.Count == 0)
                {
                    return Fail("empty-card-options");
                }
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snCard = TrySpireNetCardRewardOptions(player, runState, options, allowSkip, activeReward);
                    if (snCard != null && snCard.Success) return snCard;
                    return Fail("spirenet-delegated-to-legacy");
                }
                List<CardModel> cards = new List<CardModel>(options.Count);
                List<int> origIdx = new List<int>(options.Count);
                for (int i = 0; i < options.Count; i++)
                {
                    CardModel c = options[i] != null ? options[i].Card : null;
                    if (c != null)
                    {
                        cards.Add(c);
                        origIdx.Add(i);
                    }
                }
                MacroDecisionResult res = EvaluateCardReward(
                    player, runState, cards, allowSkip, altOptionIds, unclaimedOtherRewards, activeReward);
                if (res.Success && !res.IsSkip && res.ChosenIndex >= 0 && res.ChosenIndex < origIdx.Count)
                {
                    res.ChosenIndex = origIdx[res.ChosenIndex];
                }
                return res;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("CardRewardOptions", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        private static MacroDecisionResult PostProcessCardRewardResult(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> cards,
            bool allowSkip,
            int cardCandCount,
            MacroEncodedFrame frame,
            MacroDecisionResult raw)
        {
            if (raw == null || !raw.Success) return raw ?? Fail("null-result");

            // Mask candidates: if allowSkip is false, ignore alternative candidates beyond cardCandCount
            bool isCoopDraft = runState != null && runState.Players != null && runState.Players.Count >= 2;
            int bestCand = -1;
            double bestLogit = double.NegativeInfinity;
            int searchCount = allowSkip ? raw.AllLogits.Length : Math.Min(cardCandCount, raw.AllLogits.Length);
            int seenCardIdx = 0;
            int[] candToOrigCard = new int[cardCandCount];
            for (int ci = 0; ci < cards.Count; ci++)
            {
                if (cards[ci] == null) continue;
                if (seenCardIdx < cardCandCount) candToOrigCard[seenCardIdx] = ci;
                seenCardIdx++;
            }
            double draftStd = 0.0;
            double draftScale = 1.0;
            TeamMacroProfile teamProfile = null;
            int draftDeckSize = 0;
            int draftActIdx = 0;
            double skipInflationBias = 0.0;
            bool isFoolDraft = false;
            bool foolHasConverter = false;
            string draftCharId = ResolvePlayerCharUpper(player);
            if (isCoopDraft)
            {
                draftStd = ComputeEffectiveLogitStd(player, raw.AllLogits, searchCount);
                draftScale = ComputeLogitScaleFromStd(draftStd);
                teamProfile = BuildTeamMacroProfile(runState);
                draftDeckSize = (player != null && player.Deck != null && player.Deck.Cards != null)
                    ? player.Deck.Cards.Count
                    : 0;
                draftActIdx = (runState != null) ? runState.CurrentActIndex : 0;
                skipInflationBias = ComputeCoopSkipInflationBiasPure(draftDeckSize, draftActIdx, draftScale);
                isFoolDraft = draftCharId.IndexOf("FOOL", StringComparison.OrdinalIgnoreCase) >= 0
                    || FoolSemantics5_196.IsFoolCharacter(player);
                foolHasConverter = isFoolDraft && PlayerHasSadnessConverterInDeck(player);
            }
            for (int i = 0; i < searchCount; i++)
            {
                double lg = raw.AllLogits[i];
                if (isCoopDraft && i < cardCandCount)
                {
                    CardModel candCard = cards[candToOrigCard[i]];
                    string candToken = (candCard != null && candCard.Id != null && !string.IsNullOrEmpty(candCard.Id.Entry))
                        ? SilentCardClassifier.NormalizeCardIdToken(candCard.Id.Entry)
                        : "";
                    int ownedCopies;
                    double baseCoopBonus = ComputeCoopDraftLogitBonus(player, runState, candCard, out ownedCopies);
                    double scaledCoopBonus = baseCoopBonus * draftScale;
                    double profileBonus = ComputeTeamProfileDraftBonus(teamProfile, runState, candCard, draftScale);
                    double totalCardBonus = scaledCoopBonus + profileBonus;
                    double maxCardBonus = 1.60 * draftScale;
                    if (totalCardBonus > maxCardBonus) totalCardBonus = maxCardBonus;
                    if (skipInflationBias > 0.0 && totalCardBonus > 0.0 && !IsTeamScalingCard(candCard, candToken))
                    {
                        totalCardBonus *= 0.50;
                    }
                    double foolGuard = 0.0;
                    double foolFocus = 0.0;
                    if (isFoolDraft)
                    {
                        string foolTok = FoolSemantics5_196.NormalizeCardToken(
                            candCard != null && candCard.Id != null ? candCard.Id.Entry : "");
                        if (IsFoolCoopSupportToken(foolTok))
                        {
                            totalCardBonus = ComputeCoopFoolSupportBonusCapPure(totalCardBonus, draftScale, ownedCopies);
                        }
                        foolGuard = ComputeCoopFoolDraftGuardPure(foolTok, foolHasConverter, draftScale);
                        double policyEvalScore = FoolDraftPolicy5_199.EvaluateLive(candCard, player, runState);
                        double rawFoolFocus = ComputeCoopFoolFocusLogitBiasPure(policyEvalScore, draftScale);
                        if (foolGuard < 0.0 && policyEvalScore < 0.0)
                        {
                            double combinedNeg = (rawFoolFocus < foolGuard) ? rawFoolFocus : foolGuard;
                            foolFocus = combinedNeg - foolGuard;
                            totalCardBonus += combinedNeg;
                        }
                        else
                        {
                            foolFocus = rawFoolFocus;
                            totalCardBonus += foolGuard + foolFocus;
                        }
                    }
                    if (Math.Abs(totalCardBonus) > 1e-6)
                    {
                        double adjLg = lg + totalCardBonus;
                        BattleTraceRecorder.SafePrint(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AlphaDefect] coop-draft-bonus P{0} char={1} card={2} owned={3} raw={4:F2} std={5:F2} scale={6:F2} bonus={7:+0.00;-0.00;0.00} profile=+{8:F2} foolGuard={9:+0.00;-0.00;0.00} foolFocus={10:+0.00;-0.00;0.00} adj={11:F2}",
                            player != null ? player.NetId : 0UL,
                            draftCharId,
                            candCard != null && candCard.Id != null ? candCard.Id.Entry : "unknown",
                            ownedCopies, lg, draftStd, draftScale, totalCardBonus, profileBonus, foolGuard, foolFocus, adjLg));
                        if (profileBonus > 0.0)
                        {
                            BattleTraceRecorder.SafePrint(string.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "[AiTeammate][AlphaDefect] team-profile-draft P{0} char={1} card={2} aoe={3} vuln={4} weak={5} shield={6} scaling={7} profileBonus=+{8:F2}",
                                player != null ? player.NetId : 0UL,
                                draftCharId,
                                candCard != null && candCard.Id != null ? candCard.Id.Entry : "unknown",
                                teamProfile.AoeCount, teamProfile.VulnerableCount, teamProfile.WeakCount, teamProfile.TeamShieldCount, teamProfile.ScalingCount, profileBonus));
                        }
                        lg = adjLg;
                    }
                }
                else if (isCoopDraft && i >= cardCandCount && skipInflationBias > 0.0)
                {
                    string altLbl = (frame != null && frame.CandidateLabels != null && i < frame.CandidateLabels.Length)
                        ? frame.CandidateLabels[i]
                        : null;
                    bool isSkipCand = string.Equals(altLbl, "SKIP", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(altLbl, "ALT:SKIP", StringComparison.OrdinalIgnoreCase)
                        || (string.IsNullOrEmpty(altLbl) && i == cardCandCount);
                    if (isSkipCand)
                    {
                        double adjSkip = lg + skipInflationBias;
                        BattleTraceRecorder.SafePrint(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "[AiTeammate][AlphaDefect] coop-draft-skip-bias P{0} char={1} deck={2} act={3} raw={4:F2} bias=+{5:F2} adj={6:F2}",
                            player != null ? player.NetId : 0UL,
                            draftCharId, draftDeckSize, draftActIdx, lg, skipInflationBias, adjSkip));
                        lg = adjSkip;
                    }
                }
                if (lg > bestLogit)
                {
                    bestLogit = lg;
                    bestCand = i;
                }
            }
            if (bestCand < 0) return Fail("no-valid-card-cand");

            raw.ChosenLogit = bestLogit;
            if (bestCand >= cardCandCount)
            {
                raw.IsSkip = true;
                raw.ChosenIndex = -1;
                raw.ChosenLabel = (frame.CandidateLabels != null && bestCand < frame.CandidateLabels.Length)
                    ? frame.CandidateLabels[bestCand]
                    : "SKIP";
            }
            else
            {
                raw.IsSkip = false;
                // Map compacted non-null card index back to input cards index
                int seen = 0;
                int mappedIdx = 0;
                for (int i = 0; i < cards.Count; i++)
                {
                    if (cards[i] == null) continue;
                    if (seen == bestCand) { mappedIdx = i; break; }
                    seen++;
                }
                raw.ChosenIndex = mappedIdx;
                raw.ChosenLabel = (cards[mappedIdx] != null && cards[mappedIdx].Id != null)
                    ? cards[mappedIdx].Id.Entry
                    : "unknown";
            }

            return raw;
        }

        public static async Task<MacroDecisionResult> EvaluateCardRewardOptionsAsync(
            Player player,
            RunState runState,
            IReadOnlyList<CardCreationResult> options,
            bool allowSkip,
            int capturedRunGen,
            int capturedRoomGen,
            IReadOnlyList<string> altOptionIds = null,
            IReadOnlyList<Reward> unclaimedOtherRewards = null,
            CardReward activeReward = null,
            CancellationToken ct = default(CancellationToken))
        {
            AlphaDefectSessionManager.SessionLease lease = null;
            try
            {
                if (options == null || options.Count == 0)
                {
                    return Fail("empty-card-options");
                }
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snCardAsync = TrySpireNetCardRewardOptions(player, runState, options, allowSkip, activeReward);
                    if (snCardAsync != null && snCardAsync.Success) return snCardAsync;
                    return Fail("spirenet-delegated-to-legacy");
                }
                List<CardModel> cards = new List<CardModel>(options.Count);
                List<int> origIdx = new List<int>(options.Count);
                for (int i = 0; i < options.Count; i++)
                {
                    CardModel c = options[i] != null ? options[i].Card : null;
                    if (c != null)
                    {
                        cards.Add(c);
                        origIdx.Add(i);
                    }
                }
                if (cards.Count == 0) return Fail("empty-cards");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");

                lease = AcquireLeaseForPlayer(player);
                if (lease == null || !lease.IsValid || lease.Session == null)
                {
                    if (lease != null) lease.Dispose();
                    return Fail("session-unavailable");
                }

                AlphaDefectSessionManager.LoadedSession loaded = lease.Session;
                IReadOnlyList<string> effectiveAlts = altOptionIds;
                if (!allowSkip && (effectiveAlts == null || effectiveAlts.Count == 0))
                {
                    effectiveAlts = new string[0];
                }
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildCardRewardFrame(
                    player, runState, cards, effectiveAlts, loaded.Vocab, unclaimedOtherRewards, activeReward, loaded.ObsFormat);
                ulong playerNetId = player != null ? player.NetId : 0UL;

                AlphaDefectSessionManager.SessionLease evalLease = lease;
                lease = null;
                MacroDecisionResult raw = await EvaluateFrameAsync(evalLease, frame, ct);

                if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen)
                    || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
                {
                    return Fail("stale-generation");
                }
                if (raw == null || !raw.Success) return raw ?? Fail("null-result");

                MacroDecisionResult res = PostProcessCardRewardResult(player, runState, cards, allowSkip, cards.Count, frame, raw);
                if (res.Success && !res.IsSkip && res.ChosenIndex >= 0 && res.ChosenIndex < origIdx.Count)
                {
                    res.ChosenIndex = origIdx[res.ChosenIndex];
                }
                return CommitAsyncDecisionIfFresh(
                    playerNetId,
                    res,
                    capturedRunGen,
                    capturedRoomGen,
                    ReloadGenerationWatchdog5_262.IsRunGenCurrent,
                    ReloadGenerationWatchdog5_262.IsRoomGenCurrent);
            }
            catch (Exception ex)
            {
                if (lease != null) lease.Dispose();
                LogEncodeFallbackOnce("CardRewardOptionsAsync", ex);
                BattleTraceRecorder.SafePrintErr("[AiTeammate][AlphaDefect] EvaluateCardRewardOptionsAsync error: " + ex.GetType().Name + ": " + ex.Message);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateCardReward(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> cards,
            bool allowSkip,
            IReadOnlyList<string> altOptionIds = null,
            IReadOnlyList<Reward> unclaimedOtherRewards = null,
            CardReward activeReward = null)
        {
            try
            {
                if (cards == null || cards.Count == 0) return Fail("empty-cards");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
                    SpireHost.Driver.LegalAction chosen;
                    List<SpireHost.Driver.LegalAction> ranked;
                    if (AiTeammate.SpireNetBrainAdapter.TryDecideCardRewardFromModels(runState, seat, cards, allowSkip, out chosen, out ranked))
                    {
                        MacroDecisionResult snRes = MapSpireNetCardRewardResult(chosen, cards.Count, allowSkip, ranked);
                        if (snRes != null && snRes.Success)
                        {
                            SetLastAttribution(player, snRes);
                            return snRes;
                        }
                    }
                    return Fail("spirenet-delegated-to-legacy");
                }

                using (AlphaDefectSessionManager.SessionLease lease = AcquireLeaseForPlayer(player))
                {
                    if (lease == null || !lease.IsValid || lease.Session == null) return Fail("session-unavailable");
                    AlphaDefectSessionManager.LoadedSession loaded = lease.Session;

                    IReadOnlyList<string> effectiveAlts = altOptionIds;
                    if (!allowSkip && (effectiveAlts == null || effectiveAlts.Count == 0))
                    {
                        effectiveAlts = new string[0];
                    }
                    MacroEncodedFrame frame = AlphaDefectMacroObs.BuildCardRewardFrame(
                        player, runState, cards, effectiveAlts, loaded.Vocab, unclaimedOtherRewards, activeReward, loaded.ObsFormat);

                    int cardCandCount = 0;
                    for (int i = 0; i < cards.Count; i++) if (cards[i] != null) cardCandCount++;

                    MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                    if (!raw.Success) return raw;

                    MacroDecisionResult res = PostProcessCardRewardResult(player, runState, cards, allowSkip, cardCandCount, frame, raw);
                    if (!res.Success) return res;

                    SetLastAttribution(player, res);
                    return res;
                }
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("CardReward", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        // ================================================================ Entrypoint 2: Relic Choice

        private static MacroDecisionResult PostProcessRelicChoiceResult(
            IReadOnlyList<RelicModel> relics,
            List<RelicModel> nonNullRelics,
            List<int> origIdx,
            ICollection<int> takenIndices,
            bool allowSkip,
            MacroDecisionResult raw)
        {
            if (raw == null || !raw.Success) return raw ?? Fail("null-result");

            HashSet<int> takenCompacted = null;
            if (takenIndices != null && takenIndices.Count > 0)
            {
                takenCompacted = new HashSet<int>();
                for (int c = 0; c < origIdx.Count; c++)
                {
                    if (takenIndices.Contains(origIdx[c]))
                    {
                        takenCompacted.Add(c);
                    }
                }
            }

            int bestCand = SelectBestAvailableRelicIndex(raw.AllLogits, nonNullRelics.Count, takenCompacted);
            double bestLogit = (bestCand >= 0 && raw.AllLogits != null && bestCand < raw.AllLogits.Length)
                ? (double)raw.AllLogits[bestCand]
                : double.NegativeInfinity;

            if (allowSkip && raw.AllLogits != null && raw.AllLogits.Length > nonNullRelics.Count)
            {
                double skipLg = raw.AllLogits[nonNullRelics.Count];
                if (bestCand < 0 || skipLg > bestLogit)
                {
                    bestLogit = skipLg;
                    bestCand = nonNullRelics.Count;
                }
            }

            if (bestCand < 0) return Fail("no-untaken-relic");

            raw.ChosenLogit = bestLogit;
            if (bestCand >= nonNullRelics.Count)
            {
                raw.IsSkip = true;
                raw.ChosenIndex = -1;
                raw.ChosenLabel = "SKIP";
            }
            else
            {
                raw.IsSkip = false;
                raw.ChosenIndex = origIdx[bestCand];
                RelicModel chosen = relics[raw.ChosenIndex];
                raw.ChosenLabel = (chosen != null && chosen.Id != null) ? chosen.Id.Entry : "unknown";
            }
            return raw;
        }

        public static async Task<MacroDecisionResult> EvaluateRelicChoiceAsync(
            Player player,
            RunState runState,
            IReadOnlyList<RelicModel> relics,
            HashSet<int> takenIndices,
            bool allowSkip,
            int capturedRunGen,
            int capturedRoomGen,
            CancellationToken ct = default(CancellationToken))
        {
            AlphaDefectSessionManager.SessionLease lease = null;
            try
            {
                if (relics == null || relics.Count == 0) return Fail("empty-relics");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snRel = TrySpireNetRelicChoice(player, runState, relics, takenIndices, allowSkip);
                    if (snRel != null && snRel.Success) return snRel;
                    return Fail("spirenet-delegated-to-legacy");
                }

                lease = AcquireLeaseForPlayer(player);
                if (lease == null || !lease.IsValid || lease.Session == null)
                {
                    if (lease != null) lease.Dispose();
                    return Fail("session-unavailable");
                }
                AlphaDefectSessionManager.LoadedSession loaded = lease.Session;

                List<RelicModel> nonNullRelics = new List<RelicModel>(relics.Count);
                List<int> origIdx = new List<int>(relics.Count);
                for (int i = 0; i < relics.Count; i++)
                {
                    if (relics[i] != null)
                    {
                        nonNullRelics.Add(relics[i]);
                        origIdx.Add(i);
                    }
                }
                if (nonNullRelics.Count == 0)
                {
                    lease.Dispose();
                    return Fail("all-relics-null");
                }

                HashSet<int> takenSnapshot = takenIndices != null ? new HashSet<int>(takenIndices) : null;
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildRelicChoiceFrame(
                    player, runState, nonNullRelics, allowSkip, loaded.Vocab, loaded.ObsFormat);
                ulong playerNetId = player != null ? player.NetId : 0UL;

                AlphaDefectSessionManager.SessionLease evalLease = lease;
                lease = null;
                MacroDecisionResult raw = await EvaluateFrameAsync(evalLease, frame, ct);

                if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen)
                    || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
                {
                    return Fail("stale-generation");
                }
                if (raw == null || !raw.Success) return raw ?? Fail("null-result");

                MacroDecisionResult res = PostProcessRelicChoiceResult(
                    relics, nonNullRelics, origIdx, takenSnapshot, allowSkip, raw);
                return CommitAsyncDecisionIfFresh(
                    playerNetId,
                    res,
                    capturedRunGen,
                    capturedRoomGen,
                    ReloadGenerationWatchdog5_262.IsRunGenCurrent,
                    ReloadGenerationWatchdog5_262.IsRoomGenCurrent);
            }
            catch (Exception ex)
            {
                if (lease != null) lease.Dispose();
                LogEncodeFallbackOnce("RelicChoiceAsync", ex);
                BattleTraceRecorder.SafePrintErr("[AiTeammate][AlphaDefect] EvaluateRelicChoiceAsync error: " + ex.GetType().Name + ": " + ex.Message);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateRelicChoice(
            Player player,
            RunState runState,
            IReadOnlyList<RelicModel> relics,
            ICollection<int> takenIndices,
            bool allowSkip)
        {
            try
            {
                if (relics == null || relics.Count == 0) return Fail("empty-relics");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snRel = TrySpireNetRelicChoice(player, runState, relics, takenIndices, allowSkip);
                    if (snRel != null && snRel.Success) return snRel;
                    return Fail("spirenet-delegated-to-legacy");
                }

                using (AlphaDefectSessionManager.SessionLease lease = AcquireLeaseForPlayer(player))
                {
                    if (lease == null || !lease.IsValid || lease.Session == null) return Fail("session-unavailable");
                    AlphaDefectSessionManager.LoadedSession loaded = lease.Session;

                    List<RelicModel> nonNullRelics = new List<RelicModel>(relics.Count);
                    List<int> origIdx = new List<int>(relics.Count);
                    for (int i = 0; i < relics.Count; i++)
                    {
                        if (relics[i] != null)
                        {
                            nonNullRelics.Add(relics[i]);
                            origIdx.Add(i);
                        }
                    }
                    if (nonNullRelics.Count == 0) return Fail("all-relics-null");
                    MacroEncodedFrame frame = AlphaDefectMacroObs.BuildRelicChoiceFrame(
                        player, runState, nonNullRelics, allowSkip, loaded.Vocab, loaded.ObsFormat);

                    MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                    if (!raw.Success) return raw;

                    MacroDecisionResult res = PostProcessRelicChoiceResult(
                        relics, nonNullRelics, origIdx, takenIndices, allowSkip, raw);
                    if (!res.Success) return res;

                    SetLastAttribution(player, res);
                    return res;
                }
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("RelicChoice", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateAncientEventRelic(
            Player player,
            RunState runState,
            EventModel ev,
            IReadOnlyList<EventOption> options,
            IReadOnlyList<int> validIndices)
        {
            try
            {
                if (options == null || options.Count == 0) return Fail("empty-event-options");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snEv = TrySpireNetEvent(player, runState, ev, options, validIndices);
                    if (snEv != null && snEv.Success) return snEv;
                    return Fail("spirenet-delegated-to-legacy");
                }

                // Check that at least 2 unlocked options have a Relic (or an ancient relic offer)
                int relicCount = 0;
                for (int i = 0; i < options.Count; i++)
                {
                    EventOption eo = options[i];
                    if (eo != null && !eo.IsLocked && IsAncientOrRelicOption(ev, eo)) relicCount++;
                }
                bool isAncient = ev is AncientEventModel || (ev != null && ev.GetType().Name.Contains("Ancient"));
                if (!isAncient && relicCount < 2) return Fail("not-ancient-relic-choice");

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");

                List<int> candToOptionIdx = new List<int>();
                for (int i = 0; i < options.Count; i++)
                {
                    EventOption opt = options[i];
                    if (opt == null || opt.IsLocked) continue;
                    if (string.Equals(opt.TextKey, "TRIAL.pages.REJECT.options.DOUBLE_DOWN", StringComparison.Ordinal)) continue;
                    candToOptionIdx.Add(i);
                }
                if (candToOptionIdx.Count == 0) return Fail("no-unlocked-event-options");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildAncientEventFrame(
                    player, runState, ev, options, loaded.Vocab, loaded.ObsFormat);

                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                HashSet<int> validSet = null;
                if (validIndices != null && validIndices.Count > 0)
                {
                    validSet = new HashSet<int>(validIndices);
                }

                int bestOptIdx = -1;
                double bestLogit = double.NegativeInfinity;
                for (int c = 0; c < candToOptionIdx.Count && c < raw.AllLogits.Length; c++)
                {
                    int optIdx = candToOptionIdx[c];
                    if (validSet != null && !validSet.Contains(optIdx)) continue;
                    double lg = raw.AllLogits[c];
                    if (lg > bestLogit)
                    {
                        bestLogit = lg;
                        bestOptIdx = optIdx;
                    }
                }
                if (bestOptIdx < 0) return Fail("no-valid-ancient-option");

                raw.ChosenIndex = bestOptIdx;
                raw.IsSkip = false;
                raw.ChosenLogit = bestLogit;
                EventOption picked = options[bestOptIdx];
                raw.ChosenLabel = (picked != null && picked.Relic != null && picked.Relic.Id != null)
                    ? ("relic:" + picked.Relic.Id.Entry)
                    : (picked != null && picked.TextKey != null ? picked.TextKey : ("opt_" + bestOptIdx));

                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("AncientEventRelic", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        private static bool IsAncientOrRelicOption(EventModel ev, EventOption eo)
        {
            if (eo.Relic != null) return true;
            if (eo.TextKey == null) return false;
            return eo.TextKey.StartsWith("THERMAE_NONUPEIPE.pages.INITIAL.options.THERMAL_BATHS", StringComparison.Ordinal)
                || eo.TextKey.StartsWith("THERMAE_NONUPEIPE.pages.INITIAL.options.PRIVATE_OASIS", StringComparison.Ordinal)
                || eo.TextKey.StartsWith("WUPPY_IN_TROUBLE.pages.INITIAL.options.", StringComparison.Ordinal);
        }

        // ================================================================ Entrypoint 3: Campfire / RestSite & Smith Upgrade

        public static MacroDecisionResult EvaluateRestSite(
            Player player,
            RunState runState,
            IReadOnlyList<RestSiteOption> options,
            HashSet<string> blacklistedFloorKeys,
            int floor,
            bool restChosenAlready,
            out string chosenKind)
        {
            chosenKind = null;
            try
            {
                if (options == null || options.Count == 0) return Fail("empty-rest-options");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
                    SpireHost.Driver.LegalAction chosen;
                    List<SpireHost.Driver.LegalAction> ranked;
                    if (AiTeammate.SpireNetBrainAdapter.TryDecideRest(RunManager.Instance, seat, player, options, out chosen, out ranked))
                    {
                        for (int ri = 0; ri < ranked.Count; ri++)
                        {
                            var a = ranked[ri];
                            if (a.Verb == SpireHost.Driver.Verb.Proceed)
                            {
                                if (restChosenAlready)
                                {
                                    chosenKind = "proceed";
                                    var rProc = new MacroDecisionResult { Success = true, ChosenIndex = -1, IsSkip = true, ChosenLabel = "spirenet:rest_proceed" };
                                    SetLastAttribution(player, rProc);
                                    return rProc;
                                }
                                continue;
                            }
                            if (a.Verb == SpireHost.Driver.Verb.ChooseOption && a.Source.Kind == SpireHost.Driver.RefKind.RestOption)
                            {
                                int idx = a.Source.Index;
                                if (idx < 0 || idx >= options.Count || options[idx] == null || !options[idx].IsEnabled) continue;
                                string sem = ClassifyRestOptionKind(options[idx]);
                                if (blacklistedFloorKeys != null && blacklistedFloorKeys.Contains(floor + ":" + idx + ":" + sem)) continue;
                                chosenKind = sem;
                                var rOpt = new MacroDecisionResult { Success = true, ChosenIndex = idx, IsSkip = false, ChosenLabel = "spirenet:rest:" + sem };
                                SetLastAttribution(player, rOpt);
                                return rOpt;
                            }
                        }
                    }
                    return Fail("spirenet-delegated-to-legacy");
                }

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");

                double selfHpRatio = (player != null && player.Creature != null && player.Creature.MaxHp > 0)
                    ? ((double)player.Creature.CurrentHp / (double)player.Creature.MaxHp)
                    : 1.0;
                bool isBeforeBoss = RestSiteDecisionEvaluator.IsBossAhead(runState);
                bool isCoopParty = runState != null && runState.Players != null && runState.Players.Count >= 2;

                // Directive #5.250 Task 1: Co-op REST:MEND OOD guard.
                // Single-player AlphaDefect never trained on MEND, producing uncalibrated +36..+42 logits.
                // Handle MEND before invoking ONNX, and strip MEND from all single-player ONNX candidates.
                int mendOptIdx = -1;
                for (int i = 0; i < options.Count; i++)
                {
                    RestSiteOption ro = options[i];
                    if (ro == null || !ro.IsEnabled || !IsMendRestOption(ro)) continue;
                    string mendSem = ClassifyRestOptionKind(ro);
                    if (blacklistedFloorKeys != null && blacklistedFloorKeys.Contains(floor + ":" + i + ":" + mendSem))
                    {
                        continue;
                    }
                    mendOptIdx = i;
                    break;
                }
                if (mendOptIdx >= 0)
                {
                    double minAllyHpRatio;
                    bool hasAliveAlly = TryFindInjuredTeammateHpRatio(player, runState, out minAllyHpRatio);
                    if (selfHpRatio >= 0.70 && hasAliveAlly && minAllyHpRatio < 0.45)
                    {
                        RestSiteOption mendOpt = options[mendOptIdx];
                        chosenKind = ClassifyRestOptionKind(mendOpt);
                        MacroDecisionResult mendRes = new MacroDecisionResult();
                        mendRes.Success = true;
                        mendRes.ChosenIndex = mendOptIdx;
                        mendRes.IsSkip = false;
                        mendRes.ChosenLogit = 0.0;
                        mendRes.StateValue = 0.0;
                        mendRes.FrameOovCount = 0;
                        mendRes.ChosenLabel = chosenKind;
                        SetLastAttribution(player, mendRes);
                        return mendRes;
                    }
                }

                // Directive #5.267 Task 1: Wuppy REST:RESTORE OOD guard & HP-ratio gate.
                // Older char vocabs (Defect/Regent/Silent) do not contain REST:RESTORE, causing UNK=1 logits.
                bool vocabHasRestore = loaded.Vocab != null && loaded.Vocab.ContainsKey("REST:RESTORE");
                int wuppyCurHp = 0;
                int wuppyMaxHp = 0;
                bool hasWuppyHp = TryReadWuppyHp(player, out wuppyCurHp, out wuppyMaxHp);

                if (!vocabHasRestore)
                {
                    int restoreOptIdx = -1;
                    for (int i = 0; i < options.Count; i++)
                    {
                        RestSiteOption ro = options[i];
                        if (ro == null || !ro.IsEnabled || !IsRestoreRestOption(ro)) continue;
                        string restoreSem = ClassifyRestOptionKind(ro);
                        if (blacklistedFloorKeys != null && blacklistedFloorKeys.Contains(floor + ":" + i + ":" + restoreSem))
                        {
                            continue;
                        }
                        restoreOptIdx = i;
                        break;
                    }
                    if (restoreOptIdx >= 0 && hasWuppyHp && ShouldPrioritizeWuppyRestoreOod(wuppyCurHp, wuppyMaxHp, selfHpRatio, isBeforeBoss))
                    {
                        RestSiteOption restoreOpt = options[restoreOptIdx];
                        chosenKind = ClassifyRestOptionKind(restoreOpt);
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][AlphaDefect] rest-wuppy-ood-restore wuppy={0}/{1} selfRatio={2:F2} beforeBoss={3}",
                            wuppyCurHp, wuppyMaxHp, selfHpRatio, isBeforeBoss));
                        MacroDecisionResult restoreRes = new MacroDecisionResult();
                        restoreRes.Success = true;
                        restoreRes.ChosenIndex = restoreOptIdx;
                        restoreRes.IsSkip = false;
                        restoreRes.ChosenLogit = 0.0;
                        restoreRes.StateValue = 0.0;
                        restoreRes.FrameOovCount = 0;
                        restoreRes.ChosenLabel = chosenKind;
                        SetLastAttribution(player, restoreRes);
                        return restoreRes;
                    }
                }

                // Mirror candidate construction of BuildRestSiteFrame to preserve exact index correspondence
                // while excluding MEND (and OOD RESTORE) from ONNX candidates.
                bool canSmith = false;
                for (int i = 0; i < options.Count; i++)
                {
                    if (options[i] is SmithRestSiteOption && options[i].IsEnabled) { canSmith = true; break; }
                }
                int healActual, healNominal, healExtra;
                AlphaDefectMacroObs.ComputeRestHealInfo(player, out healActual, out healNominal, out healExtra);

                List<int> candToOptIdx = new List<int>();
                for (int i = 0; i < options.Count; i++)
                {
                    RestSiteOption ro = options[i];
                    if (ro == null || !ro.IsEnabled) continue;
                    if (IsMendRestOption(ro)) continue;
                    if (!vocabHasRestore && IsRestoreRestOption(ro)) continue;
                    if (ro is HealRestSiteOption && canSmith && healActual == 0 && healExtra == 0) continue;
                    candToOptIdx.Add(i);
                }
                if (candToOptIdx.Count == 0) return Fail("no-enabled-rest-options");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildRestSiteFrame(
                    player, runState, options, restChosenAlready, loaded.Vocab, loaded.ObsFormat);

                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                int actIndex = (runState != null) ? runState.CurrentActIndex : 0;
                int missingHp = (player != null && player.Creature != null)
                    ? Math.Max(0, player.Creature.MaxHp - player.Creature.CurrentHp)
                    : 0;
                double minAllyForBias = 1.0;
                bool hasAliveAllyForBias = isCoopParty && TryFindInjuredTeammateHpRatio(player, runState, out minAllyForBias);
                double effectiveMinAllyRatio = hasAliveAllyForBias ? minAllyForBias : 1.0;

                bool lowSustainClass = IsLowSustainCharacter(player);
                bool allowWuppyRestore = !hasWuppyHp || ShouldAllowWuppyRestore(wuppyCurHp, wuppyMaxHp, selfHpRatio, canSmith, isBeforeBoss);
                bool forceCoopHeal = isCoopParty
                    && (healActual > 0 || healExtra > 0)
                    && ShouldForceCoopRestHealPure(selfHpRatio, actIndex, isBeforeBoss, lowSustainClass);
                bool blockHealForSmith = !forceCoopHeal && ShouldBlockRestHealForSmith(
                    selfHpRatio, canSmith, healActual, healNominal, healExtra, missingHp, actIndex, isBeforeBoss, isCoopParty, lowSustainClass);

                int bestOptIdx = -1;
                double bestLogit = double.NegativeInfinity;
                int bestUnfilteredOptIdx = -1;
                double bestUnfilteredLogit = double.NegativeInfinity;
                bool blockedRestoreInLoop = false;
                bool blockedHealInLoop = false;
                bool skippedUnadaptedInLoop = false;
                bool appliedForceCoopHeal = false;

                for (int c = 0; c < candToOptIdx.Count && c < raw.AllLogits.Length; c++)
                {
                    int optIdx = candToOptIdx[c];
                    RestSiteOption ro = options[optIdx];
                    if (IsUnadaptedRestOption(ro))
                    {
                        skippedUnadaptedInLoop = true;
                        continue;
                    }
                    string sem = ClassifyRestOptionKind(ro);
                    if (blacklistedFloorKeys != null && blacklistedFloorKeys.Contains(floor + ":" + optIdx + ":" + sem))
                    {
                        continue;
                    }
                    double lg = ApplyCoopRestLogitBias(
                        raw.AllLogits[c], ro is HealRestSiteOption, isCoopParty, effectiveMinAllyRatio, selfHpRatio, actIndex, isBeforeBoss);
                    if (forceCoopHeal && ro is HealRestSiteOption)
                    {
                        lg = Math.Max(lg + 25.0, 50.0);
                        appliedForceCoopHeal = true;
                    }
                    if (lg > bestUnfilteredLogit)
                    {
                        bestUnfilteredLogit = lg;
                        bestUnfilteredOptIdx = optIdx;
                    }
                    if (IsRestoreRestOption(ro) && !allowWuppyRestore)
                    {
                        blockedRestoreInLoop = true;
                        continue;
                    }
                    if (ro is HealRestSiteOption && blockHealForSmith)
                    {
                        blockedHealInLoop = true;
                        continue;
                    }
                    if (lg > bestLogit)
                    {
                        bestLogit = lg;
                        bestOptIdx = optIdx;
                    }
                }
                if (appliedForceCoopHeal && bestOptIdx >= 0 && options[bestOptIdx] is HealRestSiteOption)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][AlphaDefect] coop-rest-low-hp-force-heal P{0} selfRatio={1:F2} act={2} beforeBoss={3} lowSustain={4}",
                        player != null ? player.NetId : 0UL,
                        selfHpRatio, actIndex, isBeforeBoss, lowSustainClass));
                }
                if (bestOptIdx < 0 && bestUnfilteredOptIdx >= 0)
                {
                    bestOptIdx = bestUnfilteredOptIdx;
                    bestLogit = bestUnfilteredLogit;
                }
                if (bestOptIdx < 0)
                {
                    if (skippedUnadaptedInLoop)
                    {
                        BattleTraceRecorder.SafePrint("[AiTeammate][AlphaDefect] rest-unknown-mod-option-avoided all-unadapted fallback=true");
                        return Fail("only-unadapted-rest-options");
                    }
                    return Fail("all-rest-options-blacklisted");
                }

                RestSiteOption chosenOpt = options[bestOptIdx];
                // Directive #5.297 Task 3.3: when the anti-white-sleep guard blocked Heal and the ONNX
                // still landed on a third-party campfire option (none of the 11 vanilla kinds), prefer a
                // safe Smith instead. Vanilla OnSelect paths are UI-free for AI bots; unadapted mod
                // options may open a selection screen nobody can click.
                if (blockHealForSmith && canSmith && IsUnadaptedRestOption(chosenOpt))
                {
                    int smithSafeIdx = -1;
                    for (int i = 0; i < options.Count; i++)
                    {
                        if (options[i] is SmithRestSiteOption && options[i].IsEnabled) { smithSafeIdx = i; break; }
                    }
                    if (smithSafeIdx >= 0 && smithSafeIdx != bestOptIdx)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][AlphaDefect] rest-unknown-mod-option-avoided chosen={0} forced=smith idx={1} selfRatio={2:F2}",
                            ClassifyRestOptionKind(chosenOpt), smithSafeIdx, selfHpRatio));
                        bestOptIdx = smithSafeIdx;
                        chosenOpt = options[bestOptIdx];
                        bestLogit = 0.0;
                    }
                }
                chosenKind = ClassifyRestOptionKind(chosenOpt);
                if (skippedUnadaptedInLoop)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][AlphaDefect] rest-unknown-mod-option-avoided skipped-in-loop chosen={0} idx={1}",
                        chosenKind, bestOptIdx));
                }
                if (blockedRestoreInLoop && !IsRestoreRestOption(chosenOpt))
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][AlphaDefect] rest-wuppy-healthy-restore-blocked wuppy={0}/{1} selfRatio={2:F2} chosen={3}",
                        wuppyCurHp, wuppyMaxHp, selfHpRatio, chosenKind));
                }
                if (blockedHealInLoop && !(chosenOpt is HealRestSiteOption))
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][AlphaDefect] rest-high-hp-heal-blocked selfRatio={0:F2} chosen={1}",
                        selfHpRatio, chosenKind));
                }
                raw.ChosenIndex = bestOptIdx;
                raw.IsSkip = false;
                raw.ChosenLogit = bestLogit;
                raw.ChosenLabel = chosenKind;

                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("RestSite", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateSmithUpgrade(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> upgradableCards)
        {
            try
            {
                if (upgradableCards == null || upgradableCards.Count == 0) return Fail("empty-upgrade-cards");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
                    SpireHost.Driver.LegalAction chosen;
                    List<SpireHost.Driver.LegalAction> ranked;
                    if (AiTeammate.SpireNetBrainAdapter.TryDecideCardSelect(runState, seat, player, SpireHost.Driver.CardSelectKind.DeckUpgrade, upgradableCards, false, false, out chosen, out ranked))
                    {
                        if (chosen.Verb == SpireHost.Driver.Verb.SelectCard && chosen.Source.Index >= 0 && chosen.Source.Index < upgradableCards.Count)
                        {
                            var rUpg = new MacroDecisionResult { Success = true, ChosenIndex = chosen.Source.Index, IsSkip = false, ChosenLabel = "spirenet:smith" };
                            SetLastAttribution(player, rUpg);
                            return rUpg;
                        }
                    }
                    return Fail("spirenet-delegated-to-legacy");
                }

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");

                List<CardModel> nonNullCards = new List<CardModel>(upgradableCards.Count);
                List<int> origIdx = new List<int>(upgradableCards.Count);
                for (int i = 0; i < upgradableCards.Count; i++)
                {
                    if (upgradableCards[i] != null)
                    {
                        nonNullCards.Add(upgradableCards[i]);
                        origIdx.Add(i);
                    }
                }
                if (nonNullCards.Count == 0) return Fail("all-upgrade-cards-null");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildCardSelectUpgradeFrame(
                    player, runState, nonNullCards, 1, 1, true, null, loaded.Vocab, loaded.ObsFormat);

                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                bool isCoopSmith = runState != null && runState.Players != null && runState.Players.Count >= 2;
                double smithStd = 0.0;
                double smithScale = 1.0;
                TeamMacroProfile smithProfile = null;
                if (isCoopSmith)
                {
                    smithStd = ComputeEffectiveLogitStd(player, raw.AllLogits, Math.Min(nonNullCards.Count, raw.AllLogits.Length));
                    smithScale = ComputeLogitScaleFromStd(smithStd);
                    smithProfile = BuildTeamMacroProfile(runState);
                }

                int bestCand = -1;
                double bestLogit = double.NegativeInfinity;
                int rawBestCand = -1;
                double rawBestLogit = double.NegativeInfinity;
                double chosenSmithBonus = 0.0;
                for (int c = 0; c < nonNullCards.Count && c < raw.AllLogits.Length; c++)
                {
                    double rawLg = raw.AllLogits[c];
                    if (rawLg > rawBestLogit)
                    {
                        rawBestLogit = rawLg;
                        rawBestCand = c;
                    }
                    double lg = rawLg;
                    double smithBonus = 0.0;
                    if (isCoopSmith)
                    {
                        CardModel smithCard = nonNullCards[c];
                        smithBonus = ComputeTeamProfileSmithBonus(smithProfile, smithCard, smithScale);
                        if (smithCard != null && smithCard.Id != null && !string.IsNullOrEmpty(smithCard.Id.Entry))
                        {
                            string sTok = SilentCardClassifier.NormalizeCardIdToken(smithCard.Id.Entry);
                            bool isBasic = sTok.StartsWith("STRIKE_", StringComparison.Ordinal)
                                || sTok.StartsWith("DEFEND_", StringComparison.Ordinal)
                                || sTok == "STRIKE" || sTok == "DEFEND";
                            if (!isBasic)
                            {
                                CardUpgradeDiff diff = CardUpgradeDiffEvaluator.GetDiff(smithCard);
                                int costDelta = (diff != null && diff.Valid) ? diff.CostDelta : 0;
                                double upgQual = (diff != null && diff.Valid)
                                    ? CardUpgradeDiffEvaluator.UpgradeQualityScore(diff, smithCard, player, runState)
                                    : 0.0;
                                bool isScaling = IsTeamScalingCard(smithCard, sTok);
                                smithBonus += ComputeCoopSmithUpgradeDiffBonusPure(costDelta, upgQual, isScaling, false, smithScale);
                            }
                        }
                        lg += smithBonus;
                    }
                    if (lg > bestLogit)
                    {
                        bestLogit = lg;
                        bestCand = c;
                        chosenSmithBonus = smithBonus;
                    }
                }
                if (bestCand < 0) return Fail("no-valid-upgrade-cand");

                if (isCoopSmith && (bestCand != rawBestCand || Math.Abs(chosenSmithBonus) > 1e-6))
                {
                    CardModel pickedDbg = upgradableCards[origIdx[bestCand]];
                    BattleTraceRecorder.SafePrint(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][AlphaDefect] team-profile-smith P{0} card={1} std={2:F2} scale={3:F2} bonus={4:+0.00;-0.00;0.00} flipped={5} aoe={6}",
                        player != null ? player.NetId : 0UL,
                        (pickedDbg != null && pickedDbg.Id != null) ? pickedDbg.Id.Entry : "unknown",
                        smithStd, smithScale, chosenSmithBonus, bestCand != rawBestCand, smithProfile.AoeCount));
                }

                raw.ChosenIndex = origIdx[bestCand];
                raw.IsSkip = false;
                raw.ChosenLogit = bestLogit;
                CardModel picked = upgradableCards[raw.ChosenIndex];
                raw.ChosenLabel = (picked != null && picked.Id != null) ? picked.Id.Entry : "unknown";

                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("SmithUpgrade", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateDeckCardSelect(
            Player player,
            RunState runState,
            IReadOnlyList<CardModel> options,
            int promptIndex,
            int minSelect = 1,
            int maxSelect = 1,
            bool cancelable = false,
            IReadOnlyList<int> selectedIndices = null)
        {
            try
            {
                if (options == null || options.Count == 0) return Fail("empty-card-select-options");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    int seat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, player);
                    var selectedSetSn = new HashSet<int>();
                    if (selectedIndices != null)
                    {
                        for (int si = 0; si < selectedIndices.Count; si++) selectedSetSn.Add(selectedIndices[si]);
                    }
                    var candCardsSn = new List<CardModel>(options.Count);
                    var candMapSn = new List<int>(options.Count);
                    for (int ci = 0; ci < options.Count; ci++)
                    {
                        if (!selectedSetSn.Contains(ci) && options[ci] != null)
                        {
                            candCardsSn.Add(options[ci]);
                            candMapSn.Add(ci);
                        }
                    }
                    if (candCardsSn.Count > 0)
                    {
                        SpireHost.Driver.CardSelectKind snKind = promptIndex == 0 ? SpireHost.Driver.CardSelectKind.DeckTransform
                            : (promptIndex == 2 ? SpireHost.Driver.CardSelectKind.DeckRemoval
                            : (promptIndex == 3 ? SpireHost.Driver.CardSelectKind.DeckEnchant
                            : (promptIndex == 5 ? SpireHost.Driver.CardSelectKind.DeckUpgrade : SpireHost.Driver.CardSelectKind.DeckGeneric)));
                        bool canSkipSn = minSelect <= 0;
                        SpireHost.Driver.LegalAction chosen;
                        List<SpireHost.Driver.LegalAction> ranked;
                        if (AiTeammate.SpireNetBrainAdapter.TryDecideCardSelect(runState, seat, player, snKind, candCardsSn, canSkipSn, false, out chosen, out ranked))
                        {
                            if (chosen.Verb == SpireHost.Driver.Verb.Skip && canSkipSn)
                            {
                                var rSkip = new MacroDecisionResult { Success = true, ChosenIndex = -1, IsSkip = true, ChosenLabel = "spirenet:deck_select_skip" };
                                SetLastAttribution(player, rSkip);
                                return rSkip;
                            }
                            if (chosen.Verb == SpireHost.Driver.Verb.SelectCard && chosen.Source.Index >= 0 && chosen.Source.Index < candMapSn.Count)
                            {
                                var rSel = new MacroDecisionResult { Success = true, ChosenIndex = candMapSn[chosen.Source.Index], IsSkip = false, ChosenLabel = "spirenet:deck_select" };
                                SetLastAttribution(player, rSel);
                                return rSel;
                            }
                        }
                    }
                    return Fail("spirenet-delegated-to-legacy");
                }

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildCardSelectDeckFrame(
                    player, runState, options, promptIndex, minSelect, maxSelect, cancelable, selectedIndices, loaded.Vocab, loaded.ObsFormat);

                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                HashSet<int> selectedSet = new HashSet<int>();
                if (selectedIndices != null)
                {
                    for (int i = 0; i < selectedIndices.Count; i++) selectedSet.Add(selectedIndices[i]);
                }
                List<int> candToOrig = new List<int>();
                for (int i = 0; i < options.Count; i++)
                {
                    if (!selectedSet.Contains(i) && options[i] != null) candToOrig.Add(i);
                }

                int bestCand = -1;
                double bestLogit = double.NegativeInfinity;
                for (int c = 0; c < candToOrig.Count && c < raw.AllLogits.Length; c++)
                {
                    if (raw.AllLogits[c] > bestLogit)
                    {
                        bestLogit = raw.AllLogits[c];
                        bestCand = c;
                    }
                }
                if (bestCand < 0) return Fail("no-valid-card-select-cand");

                raw.ChosenIndex = candToOrig[bestCand];
                raw.IsSkip = false;
                raw.ChosenLogit = bestLogit;
                CardModel picked = options[raw.ChosenIndex];
                raw.ChosenLabel = (picked != null && picked.Id != null) ? picked.Id.Entry : "unknown";

                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("DeckCardSelect", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        private static List<int> CollectAffordableShopOfferIndices(
            Player player,
            IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers)
        {
            int gold = player != null ? player.Gold : 0;
            bool hasOpenPot = player != null && player.HasOpenPotionSlots;
            List<int> affordableOrig = new List<int>();
            for (int i = 0; i < offers.Count; i++)
            {
                AlphaDefectMacroObs.ShopOfferItem it = offers[i];
                if (it == null || !it.IsStocked) continue;
                bool slotOk = it.Category != 3 || hasOpenPot;
                bool goldOk = it.Cost <= gold;
                if (!goldOk || !slotOk) continue;
                object targetObj = it.Category == 1 ? (object)it.Card
                    : (it.Category == 2 ? (object)it.Relic
                    : (it.Category == 3 ? (object)it.Potion : (it.EntryObject ?? (object)it)));
                if (targetObj != null) affordableOrig.Add(i);
            }
            return affordableOrig;
        }

        private static MacroDecisionResult PostProcessShopResult(
            Player player,
            RunState runState,
            IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers,
            List<int> affordableOrig,
            MacroDecisionResult raw)
        {
            if (raw == null || !raw.Success) return raw ?? Fail("null-result");

            int gold = player != null ? player.Gold : 0;
            bool hasOpenPot = player != null && player.HasOpenPotionSlots;
            int leaveCandIdx = affordableOrig.Count;
            bool isCoopShop = runState != null && runState.Players != null && runState.Players.Count >= 2;
            int chosenCandIdx = raw.ChosenIndex;
            double chosenCandLogit = raw.ChosenLogit;

            if (isCoopShop && affordableOrig.Count > 0 && raw.AllLogits != null && leaveCandIdx < raw.AllLogits.Length)
            {
                double shopStd = ComputeEffectiveLogitStd(player, raw.AllLogits, Math.Min(raw.AllLogits.Length, affordableOrig.Count + 1));
                double shopScale = ComputeLogitScaleFromStd(shopStd);
                TeamMacroProfile shopProfile = BuildTeamMacroProfile(runState);
                double leaveRawLogit = raw.AllLogits[leaveCandIdx];
                int shopActIdx = (runState != null) ? runState.CurrentActIndex : 0;
                bool shopBeforeBoss = RestSiteDecisionEvaluator.IsBossAhead(runState);
                int shopPartySize = (runState != null && runState.Players != null) ? runState.Players.Count : 1;
                double shopHpRatio = (player != null && player.Creature != null && player.Creature.MaxHp > 0)
                    ? ((double)player.Creature.CurrentHp / (double)player.Creature.MaxHp)
                    : 1.0;

                int shopDeckSize = 0;
                bool shopHasCurse = false;
                int shopBasicCount = 0;
                if (player != null && player.Deck != null && player.Deck.Cards != null)
                {
                    shopDeckSize = player.Deck.Cards.Count;
                    for (int di = 0; di < player.Deck.Cards.Count; di++)
                    {
                        CardModel dc = player.Deck.Cards[di];
                        if (dc == null) continue;
                        if (dc.Type == CardType.Curse) shopHasCurse = true;
                        if (dc.Id != null && !string.IsNullOrEmpty(dc.Id.Entry))
                        {
                            string dTok = SilentCardClassifier.NormalizeCardIdToken(dc.Id.Entry);
                            if (dTok.StartsWith("STRIKE_", StringComparison.Ordinal) || dTok.StartsWith("DEFEND_", StringComparison.Ordinal)
                                || dTok == "STRIKE" || dTok == "DEFEND")
                            {
                                shopBasicCount++;
                            }
                        }
                    }
                }
                double removalBonus = ComputeCoopShopRemovalLogitBonusPure(shopDeckSize, shopHasCurse, shopBasicCount, shopScale);

                bool hasHighValueOffer = false;
                bool hasDirectResidualOffer = false;
                bool hasAffordableRelicInShop = false;
                int minAffordableRelicCost = int.MaxValue;
                for (int c = 0; c < affordableOrig.Count && c < raw.AllLogits.Length; c++)
                {
                    AlphaDefectMacroObs.ShopOfferItem it = offers[affordableOrig[c]];
                    if (it == null) continue;
                    if (it.Category == 4)
                    {
                        hasHighValueOffer = true;
                        if (removalBonus > 0.0) hasDirectResidualOffer = true;
                    }
                    else if (it.Category == 2 && it.Relic != null)
                    {
                        if (it.Cost > 0 && it.Cost <= gold)
                        {
                            hasAffordableRelicInShop = true;
                            if (it.Cost < minAffordableRelicCost) minAffordableRelicCost = it.Cost;
                            if (ComputeCoopShopRelicLogitBonusPure(it.Cost, gold, shopActIdx, shopScale) > 0.0)
                            {
                                hasDirectResidualOffer = true;
                            }
                        }
                        if (raw.AllLogits[c] >= leaveRawLogit - 1.60 * shopScale)
                        {
                            hasHighValueOffer = true;
                        }
                    }
                    else if (it.Category == 3 && it.Potion != null && hasOpenPot)
                    {
                        double potScore = FlowCoordinator.EvaluateShopPotionScore(
                            it.Potion, shopActIdx, shopBeforeBoss, shopPartySize, shopHpRatio);
                        if (potScore >= 50.0)
                        {
                            hasHighValueOffer = true;
                        }
                        string pTok = (it.Potion.Id != null && !string.IsNullOrEmpty(it.Potion.Id.Entry))
                            ? it.Potion.Id.Entry
                            : "";
                        if (ComputeCoopShopBossPotionLogitBonusPure(pTok, shopActIdx, hasOpenPot, shopScale) > 0.0)
                        {
                            hasDirectResidualOffer = true;
                        }
                    }
                    else if (it.Category == 1 && it.Card != null)
                    {
                        int ownedShopCopies;
                        double coopCardBonus = ComputeCoopDraftLogitBonus(player, runState, it.Card, out ownedShopCopies);
                        double profileCardBonus = ComputeTeamProfileDraftBonus(shopProfile, runState, it.Card, shopScale);
                        if (coopCardBonus > 0.0 || profileCardBonus > 0.0 || DeckSynergyEvaluator.ScoreCardDraft(it.Card, player, runState) >= 60.0)
                        {
                            hasHighValueOffer = true;
                        }
                    }
                }

                bool applyLeavePenalty = (gold >= 160 && hasHighValueOffer);
                if (applyLeavePenalty || hasDirectResidualOffer)
                {
                    double leavePenalty = applyLeavePenalty ? (((gold >= 240) ? 0.70 : 0.45) * shopScale) : 0.0;
                    double adjLeaveLogit = leaveRawLogit - leavePenalty;
                    int bestShopCand = leaveCandIdx;
                    double bestShopLogit = adjLeaveLogit;
                    for (int c = 0; c < affordableOrig.Count && c < raw.AllLogits.Length; c++)
                    {
                        double lg = raw.AllLogits[c];
                        AlphaDefectMacroObs.ShopOfferItem it = offers[affordableOrig[c]];
                        if (it != null)
                        {
                            if (it.Category == 4 && removalBonus > 0.0)
                            {
                                lg += removalBonus;
                            }
                            else if (it.Category == 2 && it.Relic != null)
                            {
                                double relicBonus = ComputeCoopShopRelicLogitBonusPure(it.Cost, gold, shopActIdx, shopScale);
                                if (relicBonus > 0.0) lg += relicBonus;
                            }
                            else if (it.Category == 3 && it.Potion != null && hasOpenPot)
                            {
                                string pTok = (it.Potion.Id != null && !string.IsNullOrEmpty(it.Potion.Id.Entry))
                                    ? it.Potion.Id.Entry
                                    : "";
                                double potBonus = ComputeCoopShopBossPotionLogitBonusPure(pTok, shopActIdx, hasOpenPot, shopScale);
                                if (potBonus > 0.0) lg += potBonus;
                            }
                            else if (it.Category == 1 && it.Card != null)
                            {
                                int ownedShopCopies;
                                double cb = ComputeCoopDraftLogitBonus(player, runState, it.Card, out ownedShopCopies) * shopScale;
                                double pb = ComputeTeamProfileDraftBonus(shopProfile, runState, it.Card, shopScale);
                                bool cardHasCoopOrProfileBonus = (cb > 0.0 || pb > 0.0);
                                if (applyLeavePenalty && cardHasCoopOrProfileBonus)
                                {
                                    lg += Math.Min(1.20 * shopScale, (cb + pb) * 0.40);
                                }
                                double antiSiphon = ComputeCoopShopCardAntiSiphonPenaltyPure(
                                    hasAffordableRelicInShop,
                                    cardHasCoopOrProfileBonus,
                                    gold,
                                    it.Cost,
                                    minAffordableRelicCost,
                                    shopScale);
                                if (antiSiphon < 0.0) lg += antiSiphon;
                            }
                        }
                        if (lg > bestShopLogit)
                        {
                            bestShopLogit = lg;
                            bestShopCand = c;
                        }
                    }
                    bool flipped = (bestShopCand != chosenCandIdx);
                    string pickedDbg = (bestShopCand >= 0 && bestShopCand < affordableOrig.Count)
                        ? offers[affordableOrig[bestShopCand]].Label
                        : "LEAVE";
                    BattleTraceRecorder.SafePrint(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "[AiTeammate][AlphaDefect] coop-shop-leave-bias P{0} gold={1} act={2} deck={3} curse={4} remBonus=+{5:F2} std={6:F2} scale={7:F2} leaveRaw={8:F2} leaveAdj={9:F2} flipped={10} picked={11} hasRelic={12}",
                        player != null ? player.NetId : 0UL,
                        gold, shopActIdx, shopDeckSize, shopHasCurse, removalBonus, shopStd, shopScale, leaveRawLogit, adjLeaveLogit, flipped, pickedDbg ?? "unknown", hasAffordableRelicInShop));
                    chosenCandIdx = bestShopCand;
                    chosenCandLogit = bestShopLogit;
                }
            }

            if (chosenCandIdx == leaveCandIdx || chosenCandIdx < 0 || chosenCandIdx >= affordableOrig.Count)
            {
                raw.ChosenIndex = -1;
                raw.IsSkip = true;
                raw.ChosenLabel = "LEAVE";
                raw.ChosenLogit = (leaveCandIdx >= 0 && leaveCandIdx < raw.AllLogits.Length) ? raw.AllLogits[leaveCandIdx] : chosenCandLogit;
            }
            else
            {
                int origIdx = affordableOrig[chosenCandIdx];
                raw.ChosenIndex = origIdx;
                raw.IsSkip = false;
                raw.ChosenLogit = chosenCandLogit;
                AlphaDefectMacroObs.ShopOfferItem picked = offers[origIdx];
                raw.ChosenLabel = !string.IsNullOrEmpty(picked.Label) ? picked.Label : ("shop_" + origIdx);
            }

            return raw;
        }

        public static async Task<MacroDecisionResult> EvaluateShopAsync(
            Player player,
            RunState runState,
            IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers,
            int capturedRunGen,
            int capturedRoomGen,
            CancellationToken ct = default(CancellationToken))
        {
            AlphaDefectSessionManager.SessionLease lease = null;
            try
            {
                if (offers == null || offers.Count == 0) return Fail("empty-shop-offers");
                if (!AlphaDefectSessionManager.IsShopCanaryEnabled()) return Fail("shop-canary-disabled");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snShopAsync = TrySpireNetShop(player, runState, offers);
                    if (snShopAsync != null && snShopAsync.Success) return snShopAsync;
                    return Fail("spirenet-delegated-to-legacy");
                }

                lease = AcquireLeaseForPlayer(player);
                if (lease == null || !lease.IsValid || lease.Session == null)
                {
                    if (lease != null) lease.Dispose();
                    return Fail("session-unavailable");
                }
                AlphaDefectSessionManager.LoadedSession loaded = lease.Session;

                List<int> affordableOrig = CollectAffordableShopOfferIndices(player, offers);
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildShopFrame(player, runState, offers, loaded.Vocab, loaded.ObsFormat);
                ulong playerNetId = player != null ? player.NetId : 0UL;

                AlphaDefectSessionManager.SessionLease evalLease = lease;
                lease = null;
                MacroDecisionResult raw = await EvaluateFrameAsync(evalLease, frame, ct);

                if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen)
                    || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
                {
                    return Fail("stale-generation");
                }
                if (raw == null || !raw.Success) return raw ?? Fail("null-result");

                MacroDecisionResult res = PostProcessShopResult(player, runState, offers, affordableOrig, raw);
                return CommitAsyncDecisionIfFresh(
                    playerNetId,
                    res,
                    capturedRunGen,
                    capturedRoomGen,
                    ReloadGenerationWatchdog5_262.IsRunGenCurrent,
                    ReloadGenerationWatchdog5_262.IsRoomGenCurrent);
            }
            catch (Exception ex)
            {
                if (lease != null) lease.Dispose();
                LogEncodeFallbackOnce("ShopAsync", ex);
                BattleTraceRecorder.SafePrintErr("[AiTeammate][AlphaDefect] EvaluateShopAsync error: " + ex.GetType().Name + ": " + ex.Message);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult EvaluateShop(
            Player player,
            RunState runState,
            IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers)
        {
            try
            {
                if (offers == null || offers.Count == 0) return Fail("empty-shop-offers");
                if (!AlphaDefectSessionManager.IsShopCanaryEnabled()) return Fail("shop-canary-disabled");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snShop = TrySpireNetShop(player, runState, offers);
                    if (snShop != null && snShop.Success) return snShop;
                    return Fail("spirenet-delegated-to-legacy");
                }

                using (AlphaDefectSessionManager.SessionLease lease = AcquireLeaseForPlayer(player))
                {
                    if (lease == null || !lease.IsValid || lease.Session == null) return Fail("session-unavailable");
                    AlphaDefectSessionManager.LoadedSession loaded = lease.Session;

                    List<int> affordableOrig = CollectAffordableShopOfferIndices(player, offers);
                    MacroEncodedFrame frame = AlphaDefectMacroObs.BuildShopFrame(player, runState, offers, loaded.Vocab, loaded.ObsFormat);
                    MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                    if (!raw.Success) return raw;

                    MacroDecisionResult res = PostProcessShopResult(player, runState, offers, affordableOrig, raw);
                    if (!res.Success) return res;

                    SetLastAttribution(player, res);
                    return res;
                }
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("Shop", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static List<AlphaDefectMacroObs.ShopOfferItem> CollectShopOffersFromInventory(
            MegaCrit.Sts2.Core.Entities.Merchant.MerchantInventory inv,
            Player owner)
        {
            List<AlphaDefectMacroObs.ShopOfferItem> offers = new List<AlphaDefectMacroObs.ShopOfferItem>();
            if (inv == null) return offers;

            try
            {
                if (inv.CharacterCardEntries != null)
                {
                    for (int i = 0; i < inv.CharacterCardEntries.Count; i++)
                    {
                        var ce = inv.CharacterCardEntries[i];
                        if (ce == null) continue;
                        CardModel cm = ce.CreationResult != null ? ce.CreationResult.Card : null;
                        if (cm == null) continue;
                        AlphaDefectMacroObs.ShopOfferItem it = new AlphaDefectMacroObs.ShopOfferItem();
                        it.EntryObject = ce;
                        it.Category = 1;
                        it.Card = cm;
                        it.Cost = ce.Cost;
                        it.IsStocked = ce.IsStocked;
                        it.Label = "card:" + (cm.Id != null ? cm.Id.Entry : "unknown");
                        offers.Add(it);
                    }
                }
            }
            catch { }

            try
            {
                if (inv.ColorlessCardEntries != null)
                {
                    for (int i = 0; i < inv.ColorlessCardEntries.Count; i++)
                    {
                        var ce = inv.ColorlessCardEntries[i];
                        if (ce == null) continue;
                        CardModel cm = ce.CreationResult != null ? ce.CreationResult.Card : null;
                        if (cm == null) continue;
                        AlphaDefectMacroObs.ShopOfferItem it = new AlphaDefectMacroObs.ShopOfferItem();
                        it.EntryObject = ce;
                        it.Category = 1;
                        it.Card = cm;
                        it.Cost = ce.Cost;
                        it.IsStocked = ce.IsStocked;
                        it.Label = "card:" + (cm.Id != null ? cm.Id.Entry : "unknown");
                        offers.Add(it);
                    }
                }
            }
            catch { }

            try
            {
                if (inv.RelicEntries != null)
                {
                    for (int i = 0; i < inv.RelicEntries.Count; i++)
                    {
                        var re = inv.RelicEntries[i];
                        if (re == null || re.Model == null) continue;
                        if (!FlowCoordinator.IsShopRelicSafeForBackgroundPurchase(re.Model)) continue;
                        AlphaDefectMacroObs.ShopOfferItem it = new AlphaDefectMacroObs.ShopOfferItem();
                        it.EntryObject = re;
                        it.Category = 2;
                        it.Relic = re.Model;
                        it.Cost = re.Cost;
                        it.IsStocked = re.IsStocked;
                        it.Label = "relic:" + (re.Model.Id != null ? re.Model.Id.Entry : "unknown");
                        offers.Add(it);
                    }
                }
            }
            catch { }

            try
            {
                if (inv.PotionEntries != null)
                {
                    for (int i = 0; i < inv.PotionEntries.Count; i++)
                    {
                        var pe = inv.PotionEntries[i];
                        if (pe == null || pe.Model == null) continue;
                        AlphaDefectMacroObs.ShopOfferItem it = new AlphaDefectMacroObs.ShopOfferItem();
                        it.EntryObject = pe;
                        it.Category = 3;
                        it.Potion = pe.Model;
                        it.Cost = pe.Cost;
                        it.IsStocked = pe.IsStocked;
                        it.Label = "potion:" + (pe.Model.Id != null ? pe.Model.Id.Entry : "unknown");
                        offers.Add(it);
                    }
                }
            }
            catch { }

            try
            {
                var rem = inv.CardRemovalEntry;
                if (rem != null && !rem.Used)
                {
                    AlphaDefectMacroObs.ShopOfferItem it = new AlphaDefectMacroObs.ShopOfferItem();
                    it.EntryObject = rem;
                    it.Category = 4;
                    it.Cost = rem.Cost;
                    it.IsStocked = !rem.Used && rem.IsStocked;
                    it.Label = "remove_card";
                    offers.Add(it);
                }
            }
            catch { }

            return offers;
        }

        public static List<string> BuildShopCandidateLabels(IReadOnlyList<AlphaDefectMacroObs.ShopOfferItem> offers, Player owner)
        {
            List<string> labels = new List<string>();
            int gold = owner != null ? owner.Gold : 0;
            bool hasOpenPot = owner != null && owner.HasOpenPotionSlots;
            if (offers != null)
            {
                for (int i = 0; i < offers.Count; i++)
                {
                    AlphaDefectMacroObs.ShopOfferItem it = offers[i];
                    if (it == null || !it.IsStocked) continue;
                    if (it.Category == 3 && !hasOpenPot) continue;
                    if (it.Cost > gold) continue;
                    labels.Add(!string.IsNullOrEmpty(it.Label) ? it.Label : ("shop_" + i));
                }
            }
            labels.Add("LEAVE");
            return labels;
        }

        public static MacroDecisionResult EvaluateMapRouteVote(
            Player player,
            RunState runState,
            IReadOnlyList<MapPoint> travelableNodes)
        {
            try
            {
                if (travelableNodes == null || travelableNodes.Count == 0) return Fail("empty-map-nodes");
                if (!AlphaDefectSessionManager.IsMapCanaryEnabled()) return Fail("map-canary-disabled");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildMapRouteFrame(
                    player, runState, travelableNodes, loaded.Vocab, loaded.ObsFormat);
                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                int bestIdx = -1;
                double bestLogit = double.NegativeInfinity;
                for (int i = 0; i < travelableNodes.Count && i < raw.AllLogits.Length; i++)
                {
                    if (raw.AllLogits[i] > bestLogit)
                    {
                        bestLogit = raw.AllLogits[i];
                        bestIdx = i;
                    }
                }
                if (bestIdx < 0) return Fail("no-valid-map-cand");
                raw.ChosenIndex = bestIdx;
                raw.ChosenLogit = bestLogit;
                raw.IsSkip = false;
                MapPoint chosenPt = travelableNodes[bestIdx];
                raw.ChosenLabel = chosenPt != null ? chosenPt.PointType.ToString() : "unknown";
                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("MapRouteVote", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static MacroDecisionResult ConsensusMapVote(
            IReadOnlyList<Player> aiPlayers,
            RunState runState,
            IReadOnlyList<MapPoint> travelableNodes,
            out string consensusSummary)
        {
            consensusSummary = "";
            if (aiPlayers == null || aiPlayers.Count == 0) return Fail("no-ai-players");
            if (travelableNodes == null || travelableNodes.Count == 0) return Fail("empty-map-nodes");
            if (!AlphaDefectSessionManager.IsMapCanaryEnabled()) return Fail("map-canary-disabled");
            if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
            {
                int mapSeat = AiTeammate.SpireNetBrainAdapter.SeatOf(runState, aiPlayers[0]);
                SpireHost.Driver.LegalAction chosen;
                List<SpireHost.Driver.LegalAction> ranked;
                if (AiTeammate.SpireNetBrainAdapter.TryDecideMap(RunManager.Instance, mapSeat >= 0 ? mapSeat : 0, travelableNodes, out chosen, out ranked))
                {
                    for (int ri = 0; ri < ranked.Count; ri++)
                    {
                        var a = ranked[ri];
                        if (a.Verb != SpireHost.Driver.Verb.Travel || a.Source.Kind != SpireHost.Driver.RefKind.MapPoint) continue;
                        MapPoint mp = a.Source.MapPoint;
                        for (int ti = 0; ti < travelableNodes.Count; ti++)
                        {
                            if (travelableNodes[ti] != null && (ReferenceEquals(travelableNodes[ti], mp) || travelableNodes[ti].coord == mp.coord))
                            {
                                consensusSummary = "spirenet:map->idx" + ti;
                                var rMap = new MacroDecisionResult { Success = true, ChosenIndex = ti, IsSkip = false, ChosenLabel = "spirenet:map" };
                                SetLastAttribution(aiPlayers[0], rMap);
                                return rMap;
                            }
                        }
                    }
                }
                return Fail("spirenet-delegated-to-legacy");
            }

            int n = travelableNodes.Count;
            double[] sumProbs = new double[n];
            int voterCount = 0;
            int totalOov = 0;
            double sumValue = 0.0;
            List<string> voterLogs = new List<string>();
            Player firstVoter = null;

            for (int pi = 0; pi < aiPlayers.Count; pi++)
            {
                Player p = aiPlayers[pi];
                if (p == null) continue;
                MacroDecisionResult res = EvaluateMapRouteVote(p, runState, travelableNodes);
                if (!res.Success || res.AllLogits == null || res.AllLogits.Length < n) continue;

                double maxL = double.NegativeInfinity;
                for (int i = 0; i < n; i++)
                {
                    if (res.AllLogits[i] > maxL) maxL = res.AllLogits[i];
                }
                double sumExp = 0.0;
                double[] probs = new double[n];
                for (int i = 0; i < n; i++)
                {
                    probs[i] = Math.Exp(res.AllLogits[i] - maxL);
                    sumExp += probs[i];
                }
                if (sumExp <= 0.0) continue;
                for (int i = 0; i < n; i++)
                {
                    probs[i] /= sumExp;
                    sumProbs[i] += probs[i];
                }
                voterCount++;
                totalOov += res.FrameOovCount;
                sumValue += res.StateValue;
                if (firstVoter == null) firstVoter = p;
                string charName = (p.Character != null && p.Character.Id != null) ? p.Character.Id.Entry : ("P" + pi);
                voterLogs.Add(string.Format(CultureInfo.InvariantCulture, "{0}->idx{1}({2:F2})", charName, res.ChosenIndex, probs[res.ChosenIndex]));
            }

            if (voterCount == 0) return Fail("no-active-ai-voters");

            // #5.252 + v1.7.0-alpha5a M3: Act 1/2/3 Low-HP 2P+ Elite Guard when a non-Elite path exists
            bool vetoElites = false;
            double teamAvgHpRatio = 1.0;
            double teamMinHpRatio = 1.0;
            int mapActIndex = (runState != null) ? runState.CurrentActIndex : 0;
            if (runState != null && runState.Players != null && runState.Players.Count >= 2)
            {
                double hpSum = 0.0;
                double minRatio = 1.0;
                int aliveCnt = 0;
                for (int pi = 0; pi < runState.Players.Count; pi++)
                {
                    Player pl = runState.Players[pi];
                    if (pl != null && pl.Creature != null && pl.Creature.IsAlive && pl.Creature.MaxHp > 0)
                    {
                        double ratio = (double)pl.Creature.CurrentHp / (double)pl.Creature.MaxHp;
                        hpSum += ratio;
                        if (ratio < minRatio) minRatio = ratio;
                        aliveCnt++;
                    }
                }
                if (aliveCnt > 0)
                {
                    teamAvgHpRatio = hpSum / aliveCnt;
                    teamMinHpRatio = minRatio;
                    if (ShouldVetoEliteRoutePure(mapActIndex, teamAvgHpRatio, teamMinHpRatio, runState.Players.Count))
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if (travelableNodes[i] != null && travelableNodes[i].PointType != MapPointType.Elite)
                            {
                                vetoElites = true;
                                break;
                            }
                        }
                    }
                }
            }

            int bestNode = -1;
            double bestAvg = -1.0;
            for (int i = 0; i < n; i++)
            {
                if (vetoElites && travelableNodes[i] != null && travelableNodes[i].PointType == MapPointType.Elite) continue;
                double avg = sumProbs[i] / voterCount;
                if (avg > bestAvg)
                {
                    bestAvg = avg;
                    bestNode = i;
                }
            }
            if (bestNode < 0)
            {
                bestNode = 0;
                bestAvg = sumProbs[0] / voterCount;
            }

            float[] sumProbsF = new float[n];
            for (int i = 0; i < n; i++) sumProbsF[i] = (float)(sumProbs[i] / voterCount);

            MacroDecisionResult consensus = new MacroDecisionResult();
            consensus.Success = true;
            consensus.ChosenIndex = bestNode;
            consensus.ChosenLogit = bestAvg;
            consensus.StateValue = sumValue / voterCount;
            consensus.FrameOovCount = totalOov;
            consensus.AllLogits = sumProbsF;
            consensus.ChosenLabel = travelableNodes[bestNode] != null ? travelableNodes[bestNode].PointType.ToString() : "unknown";
            consensusSummary = string.Format(CultureInfo.InvariantCulture, "voters={0}{1} [{2}]",
                voterCount,
                vetoElites ? string.Format(CultureInfo.InvariantCulture, " act{0}_low_hp_elite_guard(avg={1:F2},min={2:F2})", mapActIndex + 1, teamAvgHpRatio, teamMinHpRatio) : "",
                string.Join(", ", voterLogs.ToArray()));
            if (firstVoter != null) SetLastAttribution(firstVoter, consensus);
            return consensus;
        }

        public static MacroDecisionResult EvaluateEvent(
            Player player,
            RunState runState,
            EventModel ev,
            IReadOnlyList<EventOption> options)
        {
            try
            {
                if (ev == null) return Fail("null-event-model");
                if (options == null || options.Count == 0) return Fail("empty-event-options");
                if (!AlphaDefectSessionManager.IsEventCanaryEnabled()) return Fail("event-canary-disabled");
                if (!IsActiveForPlayer(player)) return Fail("backend-disabled-or-unsupported");
                if (AiTeammate.SpireNetBrainAdapter.IsEnabled)
                {
                    MacroDecisionResult snEv2 = TrySpireNetEvent(player, runState, ev, options, null);
                    if (snEv2 != null && snEv2.Success) return snEv2;
                    return Fail("spirenet-delegated-to-legacy");
                }

                AlphaDefectSessionManager.LoadedSession loaded = GetSessionForPlayer(player);
                if (loaded == null) return Fail("session-unavailable");

                List<int> unlockedOrig = new List<int>();
                int unlockedNonProceed = 0;
                for (int i = 0; i < options.Count; i++)
                {
                    EventOption opt = options[i];
                    if (opt == null || opt.IsLocked) continue;
                    if (string.Equals(opt.TextKey, "TRIAL.pages.REJECT.options.DOUBLE_DOWN", StringComparison.Ordinal)) continue;
                    unlockedOrig.Add(i);
                    if (!opt.IsProceed && !string.Equals(opt.TextKey, "PROCEED", StringComparison.Ordinal))
                    {
                        unlockedNonProceed++;
                    }
                }
                if (unlockedOrig.Count == 0) return Fail("no-unlocked-options");
                MacroEncodedFrame frame = AlphaDefectMacroObs.BuildEventFrame(player, runState, ev, options, loaded.Vocab, loaded.ObsFormat);
                bool isAncient = ev is AncientEventModel;
                if (!isAncient && unlockedNonProceed > 0 && frame.FrameOovCount >= unlockedNonProceed && !(ev is MegaCrit.Sts2.Core.Models.Events.TheArchitect) && !(ev is MegaCrit.Sts2.Core.Models.Events.DollRoom))
                {
                    return Fail("unmapped-coop-or-oov-event:" + (ev.Id != null ? ev.Id.Entry : ev.GetType().Name));
                }

                MacroDecisionResult raw = EvaluateFrame(loaded, frame);
                if (!raw.Success) return raw;

                int bestCand = -1;
                double bestLogit = double.NegativeInfinity;
                for (int c = 0; c < unlockedOrig.Count && c < raw.AllLogits.Length; c++)
                {
                    if (raw.AllLogits[c] > bestLogit)
                    {
                        bestLogit = raw.AllLogits[c];
                        bestCand = c;
                    }
                }
                if (bestCand < 0) return Fail("no-valid-event-cand");

                raw.ChosenIndex = unlockedOrig[bestCand];
                raw.IsSkip = false;
                raw.ChosenLogit = bestLogit;
                EventOption picked = options[raw.ChosenIndex];
                raw.ChosenLabel = (picked != null && !string.IsNullOrEmpty(picked.TextKey)) ? picked.TextKey : ("opt_" + raw.ChosenIndex);

                SetLastAttribution(player, raw);
                return raw;
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("Event", ex);
                return Fail("encode-exception:" + ex.GetType().Name);
            }
        }

        public static bool ShouldAllowWuppyRestore(
            int wuppyCurHp,
            int wuppyMaxHp,
            double selfHpRatio,
            bool canSmith,
            bool isBeforeBoss)
        {
            if (wuppyMaxHp <= 0 || wuppyCurHp >= wuppyMaxHp) return false;
            if (!canSmith) return true;
            double wuppyRatio = (double)Math.Max(0, wuppyCurHp) / (double)wuppyMaxHp;
            if (selfHpRatio < 0.45) return false;
            if (!isBeforeBoss && wuppyRatio >= 0.55) return false;
            if (isBeforeBoss && wuppyRatio >= 0.65) return false;
            return true;
        }

        public static bool ShouldPrioritizeWuppyRestoreOod(
            int wuppyCurHp,
            int wuppyMaxHp,
            double selfHpRatio,
            bool isBeforeBoss)
        {
            if (wuppyMaxHp <= 0 || wuppyCurHp >= wuppyMaxHp) return false;
            if (selfHpRatio < 0.55) return false;
            double wuppyRatio = (double)Math.Max(0, wuppyCurHp) / (double)wuppyMaxHp;
            if (wuppyCurHp <= 0 || wuppyRatio <= 0.35) return true;
            if (isBeforeBoss && wuppyRatio <= 0.45) return true;
            return false;
        }

        public static bool ShouldBlockRestHealForSmith(
            double selfHpRatio,
            bool canSmith,
            int healActual,
            int healExtra,
            bool isBeforeBoss,
            bool isCoopParty)
        {
            if (!canSmith) return false;
            if (healActual <= 0 && healExtra == 0) return true;
            if (healExtra > 0) return selfHpRatio >= 0.85;
            if (selfHpRatio >= 0.75) return true;
            if (isCoopParty && !isBeforeBoss && selfHpRatio >= 0.62) return true;
            return false;
        }

        /// <summary>
        /// Directive #5.274 Task 1.1:
        /// Anti-overflow waste check + co-op Act 1 / Act 2-3 calibrated rest-heal thresholds.
        /// Preserves legacy 6-arg overload for existing regression suites.
        /// </summary>
        public static bool IsLowSustainCharacter(Player player)
        {
            if (player == null) return false;
            try
            {
                if (FoolCombatTracker.IsFoolPlayer(player)) return true;
                if (player.Character != null && player.Character.Id != null && !string.IsNullOrEmpty(player.Character.Id.Entry))
                {
                    string cid = player.Character.Id.Entry.Trim().ToUpperInvariant();
                    if (cid.Contains("REGENT") || cid.Contains("FOOL")) return true;
                }
            }
            catch { }
            return false;
        }

        public class TeamMacroProfile
        {
            public int AoeCount;
            public int VulnerableCount;
            public int WeakCount;
            public int TeamShieldCount;
            public int ScalingCount;
        }

        public static string ResolvePlayerCharUpper(Player player)
        {
            if (player == null) return "UNKNOWN";
            try
            {
                if (player.Character != null && player.Character.Id != null && !string.IsNullOrEmpty(player.Character.Id.Entry))
                {
                    return player.Character.Id.Entry.Trim().ToUpperInvariant();
                }
            }
            catch { }
            return "UNKNOWN";
        }

        public static double GetCharacterBaselineLogitStd(Player player)
        {
            string cid = ResolvePlayerCharUpper(player);
            if (cid.Contains("DEFECT")) return 2.20;
            if (cid.Contains("REGENT")) return 3.28;
            if (cid.Contains("FOOL")) return 6.33;
            if (cid.Contains("IRONCLAD")) return 6.47;
            if (cid.Contains("NECROBINDER")) return 7.87;
            if (cid.Contains("SILENT")) return 8.42;
            return 4.50;
        }

        public static double ComputeEffectiveLogitStd(Player player, float[] logits, int count)
        {
            double baseStd = GetCharacterBaselineLogitStd(player);
            double obsStd = 0.0;
            if (logits != null && count >= 2)
            {
                int n = Math.Min(count, logits.Length);
                double sum = 0.0;
                int valid = 0;
                for (int i = 0; i < n; i++)
                {
                    double v = logits[i];
                    if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                    sum += v;
                    valid++;
                }
                if (valid >= 2)
                {
                    double mean = sum / valid;
                    double sq = 0.0;
                    for (int i = 0; i < n; i++)
                    {
                        double v = logits[i];
                        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                        double d = v - mean;
                        sq += d * d;
                    }
                    obsStd = Math.Sqrt(sq / valid);
                }
            }
            double eff = (count >= 4 && obsStd > 0.0) ? Math.Max(obsStd, baseStd * 0.65) : Math.Max(obsStd, baseStd * 0.85);
            if (eff < 2.0) eff = 2.0;
            if (eff > 9.0) eff = 9.0;
            return eff;
        }

        public static double ComputeLogitScaleFromStd(double effectiveStd)
        {
            double scale = effectiveStd / 2.5;
            if (scale < 1.0) scale = 1.0;
            if (scale > 3.0) scale = 3.0;
            return scale;
        }

        private static bool IsTeamAoeToken(string token)
        {
            return token == "WHIRLWIND" || token == "DAGGER_SPRAY" || token == "SWEEPING_BEAM"
                || token == "HYPERBEAM" || token == "THUNDERCLAP" || token == "CLEAVE"
                || token == "ALL_OUT_ATTACK" || token == "ELECTRODYNAMICS" || token == "CONSECRATE"
                || token == "IMMOLATE" || token == "DIE_DIE_DIE" || token == "CORPSE_EXPLOSION"
                || token == "REAPER" || token == "BLIZZARD" || token == "SWEEP"
                || token == "STARFALL" || token == "CRASH_LANDING" || token == "VOLLEY"
                || token == "SCATTER";
        }

        private static bool IsTeamVulnToken(string token)
        {
            return token == "THUNDERCLAP" || token == "BASH" || token == "UPPERCUT"
                || token == "SHOCKWAVE" || token == "TERROR" || token == "BULLSEYE"
                || token == "BEAM_CELL" || token == "CRUSH_UNDER" || token == "SMASH";
        }

        private static bool IsTeamVulnCard(CardModel card, string token)
        {
            if (IsTeamVulnToken(token))
            {
                return true;
            }
            try
            {
                if (card != null && card.DynamicVars != null && card.DynamicVars.Vulnerable != null && card.DynamicVars.Vulnerable.BaseValue > 0)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsTeamWeakToken(string token)
        {
            return token == "PIERCING_WAIL" || token == "NEUTRALIZE" || token == "LEG_SWEEP"
                || token == "CLOTHESLINE" || token == "GO_FOR_THE_EYES" || token == "CRIPPLING_CLOUD"
                || token == "MALAISE" || token == "BLIND" || token == "INTIMIDATE"
                || token == "SUCKER_PUNCH" || token == "UPPERCUT" || token == "SHOCKWAVE";
        }

        private static bool IsTeamWeakCard(CardModel card, string token)
        {
            if (IsTeamWeakToken(token))
            {
                return true;
            }
            try
            {
                if (card != null && card.DynamicVars != null && card.DynamicVars.Weak != null && card.DynamicVars.Weak.BaseValue > 0)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsTeamShieldToken(string token)
        {
            return token == "DEMONIC_SHIELD" || token == "COVERING_FIRE" || token == "ENRAPTURE"
                || token == "YOGA" || token == "DEFEND_PARTY" || token == "STAND_TOGETHER"
                || token == "SHARED_SHIELD" || token == "BARRICADE" || token == "AFTERIMAGE"
                || token == "WRAITH_FORM" || token == "DARK_EMBRACE";
        }

        public static bool IsTeamScalingToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            return token == "INFLAME" || token == "DEMON_FORM" || token == "LIMIT_BREAK"
                || token == "SPOT_WEAKNESS" || token == "FOOTWORK" || token == "AFTERIMAGE"
                || token == "NOXIOUS_FUMES" || token == "CATALYST" || token == "ENVENOM"
                || token == "DEFRAGMENT" || token == "CAPACITOR" || token == "BIASED_COGNITION"
                || token == "LOOP" || token == "CREATIVE_AI" || token == "ELECTRODYNAMICS"
                || token == "CORRUPTION" || token == "DARK_EMBRACE" || token == "FEEL_NO_PAIN"
                || token == "BARRICADE" || token == "ACROBATICS" || token == "BATTLE_TRANCE"
                || token == "OFFERING" || token == "ADRENALINE" || token == "TURBO"
                || token == "AGGREGATE" || token == "DOUBLE_ENERGY" || token == "SEEING_RED"
                || token == "TACTICIAN" || token == "OUTMANEUVER" || token == "BURST"
                || token == "NIGHTMARE" || token == "WRAITH_FORM" || token == "APOTHEOSIS"
                || token == "ACCURACY" || token == "WELL_LAID_PLANS" || token == "TOOLS_OF_THE_TRADE"
                || token == "SONG_PATH" || token == "VIOLENT_CHORD" || token == "LULLABY"
                || token == "SERRATED_ARROWS" || token == "COVERING_FIRE" || token == "MYTHIC_FORM"
                || token == "FLORESCENCE" || token == "GROWTH" || token == "ECSTASY";
        }

        private static bool IsTeamScalingCard(CardModel card, string token)
        {
            if (IsTeamScalingToken(token)) return true;
            if (card == null) return false;
            if (card.Type == CardType.Power) return true;
            try
            {
                if (card.DynamicVars != null)
                {
                    if (card.DynamicVars.ContainsKey("Strength") && card.DynamicVars["Strength"].BaseValue > 0m) return true;
                    if (card.DynamicVars.ContainsKey("Dexterity") && card.DynamicVars["Dexterity"].BaseValue > 0m) return true;
                    if (card.DynamicVars.ContainsKey("Focus") && card.DynamicVars["Focus"].BaseValue > 0m) return true;
                    if (card.DynamicVars.ContainsKey("Poison") && card.DynamicVars["Poison"].BaseValue > 0m) return true;
                    if (card.DynamicVars.ContainsKey("Energy") && card.DynamicVars["Energy"].BaseValue > 0m) return true;
                    if (card.DynamicVars.ContainsKey("Cards") && card.DynamicVars["Cards"].BaseValue >= 2m) return true;
                }
            }
            catch (Exception ex)
            {
                LogEncodeFallbackOnce("IsTeamScalingCard", ex);
            }
            return false;
        }

        public static double ComputeCoopSkipInflationBiasPure(int deckSize, int actIndex, double draftScale)
        {
            if (draftScale <= 0.0) return 0.0;
            int softCap = (actIndex <= 0) ? 16 : (actIndex == 1 ? 20 : 24);
            if (deckSize <= softCap) return 0.0;
            return Math.Min(2.4, (deckSize - softCap) * 0.24) * draftScale;
        }

        public static bool IsFoolCoopSupportToken(string token)
        {
            return token == "COVERING_FIRE" || token == "ENRAPTURE" || token == "YOGA";
        }

        public static double ComputeCoopFoolSupportBonusCapPure(double totalBonus, double draftScale, int ownedCopies)
        {
            if (ownedCopies >= 1) return 0.0;
            double cap = 0.85 * draftScale;
            return (totalBonus > cap) ? cap : totalBonus;
        }

        public static double ComputeCoopFoolDraftGuardPure(string cardToken, bool hasSadnessConverter, double draftScale)
        {
            if (hasSadnessConverter || draftScale <= 0.0 || string.IsNullOrEmpty(cardToken)) return 0.0;
            string u = FoolSemantics5_196.NormalizeCardToken(cardToken);
            if (FoolDraftPolicy5_199.IsSadnessGenerator(u))
            {
                return -1.50 * draftScale;
            }
            if (FoolDraftPolicy5_199.IsDualSadnessJoyGenerator(u))
            {
                return -0.90 * draftScale;
            }
            return 0.0;
        }

        public static double ComputeCoopFoolFocusLogitBiasPure(double policyEvalScore, double draftScale)
        {
            if (draftScale <= 0.0 || Math.Abs(policyEvalScore) < 1e-6) return 0.0;
            double rawBias = (policyEvalScore / 22.0) * draftScale;
            double cap = 1.20 * draftScale;
            if (rawBias > cap) return cap;
            if (rawBias < -cap) return -cap;
            return rawBias;
        }

        public static bool ShouldVetoEliteRoutePure(int actIndex, double teamAvgHpRatio, double teamMinHpRatio, int partySize)
        {
            if (partySize < 2 || actIndex < 0) return false;
            if (actIndex == 0) return teamAvgHpRatio < 0.58;
            if (actIndex == 1) return teamAvgHpRatio < 0.62 || teamMinHpRatio < 0.42;
            return teamAvgHpRatio < 0.58 || teamMinHpRatio < 0.35;
        }

        public static double ComputeCoopShopRelicLogitBonusPure(
            int relicCost,
            int playerGold,
            int actIndex,
            double shopScale)
        {
            if (shopScale <= 0.0 || relicCost <= 0 || relicCost > playerGold) return 0.0;
            double bonus = (actIndex <= 0) ? 0.95 : ((actIndex == 1) ? 1.15 : 0.85);
            if (relicCost <= 180)
            {
                bonus += 0.25;
            }
            if (bonus > 1.40) bonus = 1.40;
            return bonus * shopScale;
        }

        public static double ComputeCoopShopCardAntiSiphonPenaltyPure(
            bool hasAffordableRelicInShop,
            bool cardHasCoopOrProfileBonus,
            int playerGold,
            int cardCost,
            int minAffordableRelicCost,
            double shopScale)
        {
            if (shopScale <= 0.0 || !hasAffordableRelicInShop || cardHasCoopOrProfileBonus) return 0.0;
            if (minAffordableRelicCost <= 0) return 0.0;
            if ((playerGold - cardCost) < minAffordableRelicCost)
            {
                return -0.55 * shopScale;
            }
            return 0.0;
        }

        private static bool PlayerHasSadnessConverterInDeck(Player player)
        {
            if (player == null || player.Deck == null || player.Deck.Cards == null) return false;
            for (int i = 0; i < player.Deck.Cards.Count; i++)
            {
                CardModel dc = player.Deck.Cards[i];
                if (dc == null || dc.Id == null || string.IsNullOrEmpty(dc.Id.Entry)) continue;
                string du = FoolSemantics5_196.NormalizeCardToken(dc.Id.Entry);
                if (FoolDraftPolicy5_199.IsSadnessConverter(du)) return true;
            }
            return false;
        }

        public static double ComputeCoopShopRemovalLogitBonusPure(int deckSize, bool hasCurse, int basicStrikeDefendCount, double shopScale)
        {
            if (shopScale <= 0.0) return 0.0;
            if (hasCurse) return 1.80 * shopScale;
            if (deckSize >= 18 && basicStrikeDefendCount >= 5)
            {
                return (0.85 + Math.Min(0.85, (deckSize - 17) * 0.12)) * shopScale;
            }
            return 0.0;
        }

        public static double ComputeCoopShopBossPotionLogitBonusPure(string potionToken, int actIndex, bool hasOpenPotionSlots, double shopScale)
        {
            if (actIndex < 1 || !hasOpenPotionSlots || shopScale <= 0.0 || string.IsNullOrEmpty(potionToken)) return 0.0;
            string u = potionToken.Trim().ToUpperInvariant();
            if (u.StartsWith("POTION.", StringComparison.Ordinal)) u = u.Substring(7);
            if (u == "GHOST_IN_A_JAR" || u == "FAIRY_IN_A_BOTTLE"
                || u == "STRENGTH_POTION" || u == "DEXTERITY_POTION" || u == "FOCUS_POTION"
                || u == "HEART_OF_IRON" || u == "CULTIST_POTION" || u == "DUPLICATION_POTION"
                || u == "LIQUID_MEMORIES" || u == "SNECKO_OIL")
            {
                return 1.20 * shopScale;
            }
            if (u == "REGEN_POTION" || u == "VULNERABLE_POTION" || u == "SHACKLING_POTION"
                || u == "ENERGY_POTION" || u == "BLOCK_POTION" || u == "BLOOD_POTION"
                || u == "SPEED_POTION" || u == "FEAR_POTION" || u == "WEAK_POTION"
                || u == "POWER_POTION" || u == "ANCIENT_POTION" || u == "ENTROPIC_BREW"
                || u == "ESSENCE_OF_STEEL" || u == "LIQUID_BRONZE" || u == "SHIP_IN_A_BOTTLE"
                || u == "FRUIT_JUICE")
            {
                return 0.75 * shopScale;
            }
            return 0.0;
        }

        public static bool ShouldForceCoopRestHealPure(
            double selfHpRatio,
            int actIndex,
            bool isBeforeBoss,
            bool isLowSustainChar)
        {
            double floorThresh;
            if (isBeforeBoss)
            {
                if (actIndex >= 2) floorThresh = 0.72;
                else if (actIndex == 1) floorThresh = 0.66;
                else floorThresh = 0.60;
            }
            else
            {
                floorThresh = 0.45;
            }
            if (isLowSustainChar) floorThresh += 0.05;
            return selfHpRatio < floorThresh;
        }

        public static double ComputeCoopSmithUpgradeDiffBonusPure(
            int costDelta,
            double upgradeQualityScore,
            bool isScalingOrPower,
            bool isBasicStrikeOrDefend,
            double scale)
        {
            if (isBasicStrikeOrDefend || scale <= 0.0) return 0.0;
            double bonus = 0.0;
            if (costDelta >= 1) bonus += 0.60 * scale;
            else if (upgradeQualityScore >= 24.0) bonus += 0.45 * scale;
            else if (upgradeQualityScore >= 14.0) bonus += 0.25 * scale;
            if (isScalingOrPower) bonus += 0.25 * scale;
            double cap = 0.95 * scale;
            if (bonus > cap) bonus = cap;
            return bonus;
        }

        public static TeamMacroProfile BuildTeamMacroProfile(RunState runState)
        {
            TeamMacroProfile prof = new TeamMacroProfile();
            if (runState == null || runState.Players == null || runState.Players.Count < 2) return prof;
            for (int p = 0; p < runState.Players.Count; p++)
            {
                Player pl = runState.Players[p];
                if (pl == null || pl.Deck == null || pl.Deck.Cards == null) continue;
                for (int i = 0; i < pl.Deck.Cards.Count; i++)
                {
                    CardModel c = pl.Deck.Cards[i];
                    if (c == null || c.Id == null || string.IsNullOrEmpty(c.Id.Entry)) continue;
                    string tok = SilentCardClassifier.NormalizeCardIdToken(c.Id.Entry);
                    if (IsTeamAoeToken(tok) || (c.Type == CardType.Attack && c.TargetType == TargetType.AllEnemies))
                        prof.AoeCount++;
                    if (IsTeamVulnCard(c, tok))
                        prof.VulnerableCount++;
                    if (IsTeamWeakCard(c, tok))
                        prof.WeakCount++;
                    if (IsTeamShieldToken(tok))
                        prof.TeamShieldCount++;
                    if (IsTeamScalingCard(c, tok))
                        prof.ScalingCount++;
                }
            }
            return prof;
        }

        public static double ComputeTeamProfileDraftBonus(
            TeamMacroProfile prof,
            RunState runState,
            CardModel card,
            double scale)
        {
            if (prof == null || runState == null || runState.Players == null || runState.Players.Count < 2) return 0.0;
            if (card == null || card.Id == null || string.IsNullOrEmpty(card.Id.Entry)) return 0.0;

            string tok = SilentCardClassifier.NormalizeCardIdToken(card.Id.Entry);
            int actIdx = runState.CurrentActIndex;
            int floor = runState.TotalFloor;
            double bonus = 0.0;

            bool isAoe = IsTeamAoeToken(tok) || (card.Type == CardType.Attack && card.TargetType == TargetType.AllEnemies);
            if (isAoe && (actIdx >= 1 || floor >= 8))
            {
                if (prof.AoeCount < 3) bonus += 0.75 * scale;
                else if (prof.AoeCount < 5) bonus += 0.35 * scale;
            }
            if (actIdx >= 1 || floor >= 6)
            {
                if (IsTeamWeakCard(card, tok))
                {
                    double wMul = (IsTeamWeakToken(tok) || card.TargetType == TargetType.AllEnemies) ? 1.0 : 0.5;
                    if (prof.WeakCount < 3) bonus += 0.45 * wMul * scale;
                    else if (prof.WeakCount == 3) bonus += 0.20 * wMul * scale;
                }
                if (IsTeamVulnCard(card, tok))
                {
                    double vMul = (IsTeamVulnToken(tok) || card.TargetType == TargetType.AllEnemies) ? 1.0 : 0.5;
                    if (prof.VulnerableCount < 3) bonus += 0.45 * vMul * scale;
                    else if (prof.VulnerableCount == 3) bonus += 0.20 * vMul * scale;
                }
                if (IsTeamShieldToken(tok))
                {
                    if (prof.TeamShieldCount < 2) bonus += 0.40 * scale;
                }
            }
            if ((actIdx >= 1 || floor >= 8) && IsTeamScalingCard(card, tok))
            {
                if (prof.ScalingCount < 4) bonus += 0.55 * scale;
                else if (prof.ScalingCount < 6) bonus += 0.25 * scale;
            }
            double maxProfileBonus = 1.60 * scale;
            if (bonus > maxProfileBonus) bonus = maxProfileBonus;
            return bonus;
        }

        public static double ComputeTeamProfileSmithBonus(
            TeamMacroProfile prof,
            CardModel card,
            double scale)
        {
            if (card == null || card.Id == null || string.IsNullOrEmpty(card.Id.Entry)) return 0.0;
            string tok = SilentCardClassifier.NormalizeCardIdToken(card.Id.Entry);
            if (tok.StartsWith("STRIKE_", StringComparison.Ordinal) || tok.StartsWith("DEFEND_", StringComparison.Ordinal)
                || tok == "STRIKE" || tok == "DEFEND")
            {
                return -0.65 * scale;
            }
            double bonus = 0.0;
            bool isAoe = IsTeamAoeToken(tok) || (card.Type == CardType.Attack && card.TargetType == TargetType.AllEnemies);
            bool isHighLev = isAoe || IsTeamVulnCard(card, tok) || IsTeamWeakCard(card, tok)
                || IsTeamShieldToken(tok) || card.Type == CardType.Power;
            if (isHighLev)
            {
                bonus += 0.80 * scale;
                if (isAoe && prof != null && prof.AoeCount < 4)
                {
                    bonus += 0.35 * scale;
                }
            }
            return bonus;
        }

        public static double ComputeCoopDraftLogitBonus(
            Player player,
            RunState runState,
            CardModel card,
            out int ownedCopies)
        {
            ownedCopies = 0;
            if (runState == null || runState.Players == null || runState.Players.Count < 2) return 0.0;
            if (card == null || card.Id == null || string.IsNullOrEmpty(card.Id.Entry)) return 0.0;

            string token = SilentCardClassifier.NormalizeCardIdToken(card.Id.Entry);
            double firstBonus = 0.0;
            double secondBonus = 0.0;
            if (token == "WHIRLWIND") { firstBonus = 1.85; secondBonus = 0.65; }
            else if (token == "DAGGER_SPRAY") { firstBonus = 1.65; secondBonus = 0.65; }
            else if (token == "HYPERBEAM") { firstBonus = 1.70; secondBonus = 0.55; }
            else if (token == "SWEEPING_BEAM") { firstBonus = 1.50; secondBonus = 0.55; }
            else if (token == "THUNDERCLAP") { firstBonus = 1.45; secondBonus = 0.45; }
            else if (token == "ENRAPTURE") { firstBonus = 1.60; secondBonus = 0.55; }
            else if (token == "DEMONIC_SHIELD") { firstBonus = 1.65; secondBonus = 0.60; }
            else if (token == "COVERING_FIRE") { firstBonus = 1.55; secondBonus = 0.55; }
            else if (token == "DARK_EMBRACE") { firstBonus = 1.60; secondBonus = 0.50; }
            else if (token == "YOGA") { firstBonus = 1.45; secondBonus = 0.45; }
            else return 0.0;

            if (player != null && player.Deck != null && player.Deck.Cards != null)
            {
                for (int i = 0; i < player.Deck.Cards.Count; i++)
                {
                    CardModel dc = player.Deck.Cards[i];
                    if (dc == null || dc.Id == null || string.IsNullOrEmpty(dc.Id.Entry)) continue;
                    if (SilentCardClassifier.NormalizeCardIdToken(dc.Id.Entry) == token)
                    {
                        ownedCopies++;
                    }
                }
            }
            if (ownedCopies <= 0) return firstBonus;
            if (ownedCopies == 1) return secondBonus;
            return 0.0;
        }

        public static bool ShouldBlockRestHealForSmith(
            double selfHpRatio,
            bool canSmith,
            int healActual,
            int healNominal,
            int healExtra,
            int missingHp,
            int actIndex,
            bool isBeforeBoss,
            bool isCoopParty)
        {
            return ShouldBlockRestHealForSmith(
                selfHpRatio, canSmith, healActual, healNominal, healExtra, missingHp, actIndex, isBeforeBoss, isCoopParty, false);
        }

        public static bool ShouldBlockRestHealForSmith(
            double selfHpRatio,
            bool canSmith,
            int healActual,
            int healNominal,
            int healExtra,
            int missingHp,
            int actIndex,
            bool isBeforeBoss,
            bool isCoopParty,
            bool lowSustainClass)
        {
            if (!canSmith) return false;
            if (healActual <= 0 && healExtra == 0) return true;

            int fullHeal = Math.Max(1, healNominal + healExtra);
            if (!isCoopParty)
            {
                if (selfHpRatio >= 0.75) return true;
                if (missingHp >= 0 && missingHp < fullHeal * 0.50) return true;
                return false;
            }

            if (missingHp >= 0 && missingHp < fullHeal * 0.25) return true;
            double thresh;
            if (actIndex <= 0)
            {
                thresh = isBeforeBoss ? 0.75 : 0.65;
            }
            else if (actIndex == 1)
            {
                thresh = isBeforeBoss ? 0.82 : 0.70;
            }
            else
            {
                thresh = isBeforeBoss ? 0.88 : 0.70;
            }
            double maxCap = (actIndex >= 2 && isBeforeBoss) ? 0.90 : 0.85;
            if (lowSustainClass) thresh = Math.Min(maxCap, thresh + 0.05);
            if (selfHpRatio >= thresh) return true;
            return false;
        }

        public static double ApplyCoopRestLogitBias(
            double rawLogit,
            bool isHealOption,
            bool isCoopParty,
            double minAllyHpRatio)
        {
            return ApplyCoopRestLogitBias(rawLogit, isHealOption, isCoopParty, minAllyHpRatio, minAllyHpRatio);
        }

        public static double ApplyCoopRestLogitBias(
            double rawLogit,
            bool isHealOption,
            bool isCoopParty,
            double minAllyHpRatio,
            double selfHpRatio)
        {
            if (isHealOption && isCoopParty && minAllyHpRatio >= 0.78 && selfHpRatio >= 0.75)
            {
                return rawLogit - 0.25;
            }
            return rawLogit;
        }

        public static double ApplyCoopRestLogitBias(
            double rawLogit,
            bool isHealOption,
            bool isCoopParty,
            double minAllyHpRatio,
            double selfHpRatio,
            int actIndex,
            bool isBeforeBoss)
        {
            if (actIndex >= 2 && isBeforeBoss)
            {
                return rawLogit;
            }
            return ApplyCoopRestLogitBias(rawLogit, isHealOption, isCoopParty, minAllyHpRatio, selfHpRatio);
        }

        public static bool TryReadWuppyHp(Player player, out int curHp, out int maxHp)
        {
            curHp = 0;
            maxHp = 0;
            if (player == null || player.Relics == null) return false;
            for (int i = 0; i < player.Relics.Count; i++)
            {
                RelicModel r = player.Relics[i];
                if (r == null || r.Id == null || !string.Equals(r.Id.Entry, "WUPPY", StringComparison.Ordinal)) continue;
                try
                {
                    System.Reflection.PropertyInfo pMax = r.GetType().GetProperty("MaxHp", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    System.Reflection.PropertyInfo pCur = r.GetType().GetProperty("CurrentHp", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (pMax != null && pCur != null)
                    {
                        maxHp = Convert.ToInt32(pMax.GetValue(r, null));
                        curHp = Convert.ToInt32(pCur.GetValue(r, null));
                        return maxHp > 0;
                    }
                }
                catch { }
            }
            return false;
        }

        private static bool IsMendRestOption(RestSiteOption ro)
        {
            if (ro == null) return false;
            if (ro is MendRestSiteOption) return true;
            return string.Equals(ClassifyRestOptionKind(ro), "mend", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRestoreRestOption(RestSiteOption ro)
        {
            if (ro == null) return false;
            if (ro is RestoreRestSiteOption) return true;
            return string.Equals(ClassifyRestOptionKind(ro), "restore", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryFindInjuredTeammateHpRatio(Player self, RunState runState, out double minAllyHpRatio)
        {
            minAllyHpRatio = 1.0;
            bool found = false;
            if (runState == null || runState.Players == null) return false;
            for (int i = 0; i < runState.Players.Count; i++)
            {
                Player p = runState.Players[i];
                if (p == null) continue;
                if (self != null && (object.ReferenceEquals(p, self) || p.NetId == self.NetId)) continue;
                if (p.Creature == null || !p.Creature.IsAlive || p.Creature.MaxHp <= 0) continue;
                double ratio = (double)p.Creature.CurrentHp / (double)p.Creature.MaxHp;
                if (!found || ratio < minAllyHpRatio)
                {
                    minAllyHpRatio = ratio;
                    found = true;
                }
            }
            return found;
        }

        private static string ClassifyRestOptionKind(RestSiteOption ro)
        {
            if (ro == null) return "other";
            if (ro is HealRestSiteOption) return "heal";
            if (ro is SmithRestSiteOption) return "smith";
            string id = ro.OptionId != null ? ro.OptionId.Trim().ToLowerInvariant() : "";
            return string.IsNullOrEmpty(id) ? ro.GetType().Name.ToLowerInvariant() : id;
        }

        /// <summary>
        /// Directive #5.297 Task 3.3: true when the option is a third-party campfire option that is
        /// outside the 11 vanilla kinds the mod already drives UI-free for AI bots.
        /// </summary>
        public static bool IsUnadaptedRestOption(RestSiteOption ro)
        {
            if (ro == null) return true;
            if (ro is HealRestSiteOption) return false;
            if (ro is SmithRestSiteOption) return false;
            return !RestSiteDecisionEvaluator.IsKnownKind(ClassifyRestOptionKind(ro));
        }

        // ================================================================ Raw ONNX Execution

        public static MacroDecisionResult EvaluateFrame(AlphaDefectSessionManager.LoadedSession loaded, MacroEncodedFrame frame)
        {
            try
            {
                OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered();
                if (loaded == null || loaded.RawSession == null) return Fail("session-null");
                if (frame == null || frame.NumCands <= 0 || frame.NumTokens <= 0) return Fail("empty-frame");
                float[] logits;
                float[] stateValArr;
                long onnxPerfStart = PerfDiagTracker.BeginTimestamp();
                OrtEvalBridge.RunNoInline(loaded, frame, out logits, out stateValArr);
                PerfDiagTracker.RecordOnnxEval(onnxPerfStart);

                if (logits == null || logits.Length < frame.NumCands || stateValArr == null || stateValArr.Length < 1)
                {
                    return Fail("output-shape-mismatch");
                }

                double stateVal = stateValArr[0];
                if (double.IsNaN(stateVal) || double.IsInfinity(stateVal))
                {
                    return Fail("nan-state-value");
                }

                int bestIdx = 0;
                double bestLogit = double.NegativeInfinity;
                for (int i = 0; i < frame.NumCands; i++)
                {
                    float lg = logits[i];
                    if (float.IsNaN(lg) || float.IsInfinity(lg))
                    {
                        return Fail("nan-cand-logit");
                    }
                    if (lg > bestLogit)
                    {
                        bestLogit = lg;
                        bestIdx = i;
                    }
                }

                MacroDecisionResult res = new MacroDecisionResult();
                res.Success = true;
                res.ChosenIndex = bestIdx;
                res.ChosenLogit = bestLogit;
                res.StateValue = stateVal;
                res.FrameOovCount = frame.FrameOovCount;
                res.AllLogits = logits;
                res.ChosenLabel = (frame.CandidateLabels != null && bestIdx < frame.CandidateLabels.Length)
                    ? frame.CandidateLabels[bestIdx]
                    : ("cand_" + bestIdx);
                return res;
            }
            catch (Exception ex)
            {
                string detail = ex.GetType().Name + ": " + ex.Message;
                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] EvaluateFrame error: " + detail);
                return Fail("ort-run-error:" + detail);
            }
        }

        private static class OrtEvalBridge
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void RunNoInline(AlphaDefectSessionManager.LoadedSession loaded, MacroEncodedFrame frame, out float[] logits, out float[] stateValArr)
            {
                logits = null;
                stateValArr = null;
                InferenceSession session = (loaded != null ? loaded.RawSession : null) as InferenceSession;
                if (session == null) throw new InvalidOperationException("InferenceSession handle is null");

                int tfStride = frame.TokFeatsStride > 0 ? frame.TokFeatsStride : AlphaDefectMacroObs.TokFeatsStride;
                int cfStride = frame.CandFeatsStride > 0 ? frame.CandFeatsStride : AlphaDefectMacroObs.CandFeatsStride;

                List<NamedOnnxValue> inputs = new List<NamedOnnxValue>(6);
                inputs.Add(NamedOnnxValue.CreateFromTensor("header", new DenseTensor<long>(frame.Header, new int[] { 34 })));
                inputs.Add(NamedOnnxValue.CreateFromTensor("tok_ints", new DenseTensor<long>(frame.TokInts, new int[] { frame.NumTokens, AlphaDefectMacroObs.TokIntsStride })));
                inputs.Add(NamedOnnxValue.CreateFromTensor("tok_feats", new DenseTensor<float>(frame.TokFeats, new int[] { frame.NumTokens, tfStride })));
                inputs.Add(NamedOnnxValue.CreateFromTensor("cand_ints", new DenseTensor<long>(frame.CandInts, new int[] { frame.NumCands, AlphaDefectMacroObs.CandIntsStride })));
                inputs.Add(NamedOnnxValue.CreateFromTensor("cand_feats", new DenseTensor<float>(frame.CandFeats, new int[] { frame.NumCands, cfStride })));
                if (loaded.RequiresContentFeats)
                {
                    AlphaDefectContentExtractor.CachedMatrix cm = loaded.ContentMatrix;
                    if (cm == null || cm.Data == null || cm.VocabRows <= 0 || cm.FeatureCols <= 0)
                    {
                        throw new InvalidOperationException("content_feats matrix unavailable for dynamic AlphaDefect model");
                    }
                    inputs.Add(NamedOnnxValue.CreateFromTensor("content_feats", new DenseTensor<float>(cm.Data, new int[] { cm.VocabRows, cm.FeatureCols })));
                }

                string[] outputNames = new string[] { "cand_logits", "state_value" };
                RunOptions runOpts = new RunOptions();
                try
                {
                    IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(inputs, outputNames, runOpts);
                    try
                    {
                        foreach (DisposableNamedOnnxValue outVal in outputs)
                        {
                            if (outVal == null) continue;
                            if (outVal.Name == "cand_logits") logits = ExtractFloatArray(outVal);
                            else if (outVal.Name == "state_value") stateValArr = ExtractFloatArray(outVal);
                        }
                    }
                    finally
                    {
                        if (outputs != null) outputs.Dispose();
                    }
                }
                finally
                {
                    runOpts.Dispose();
                }
            }

            private static float[] ExtractFloatArray(DisposableNamedOnnxValue val)
            {
                Tensor<float> tensor = val.AsTensor<float>();
                if (tensor == null) return new float[0];
                List<float> list = new List<float>((int)tensor.Length);
                foreach (float x in tensor) list.Add(x);
                return list.ToArray();
            }
        }

        private static AlphaDefectSessionManager.SessionLease AcquireLeaseForPlayer(Player player)
        {
            if (player == null || player.Character == null || player.Character.Id == null) return null;
            return AlphaDefectSessionManager.AcquireLeaseForCharacter(player.Character.Id.Entry);
        }

        private static AlphaDefectSessionManager.LoadedSession GetSessionForPlayer(Player player)
        {
            if (player == null || player.Character == null || player.Character.Id == null) return null;
            return AlphaDefectSessionManager.GetOrLoadForCharacter(player.Character.Id.Entry);
        }

        private static readonly HashSet<string> _loggedEncodeErrors = new HashSet<string>(StringComparer.Ordinal);

        private static void LogEncodeFallbackOnce(string stage, Exception ex)
        {
            string key = (stage ?? "unknown") + ":" + ex.GetType().Name;
            lock (_attrLock)
            {
                if (!_loggedEncodeErrors.Add(key)) return;
            }
            try
            {
                HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] fallback-to-neural stage=" + stage + " ex=" + ex.GetType().Name + ": " + ex.Message);
            }
            catch { }
        }

        private static MacroDecisionResult Fail(string reason)
        {
            MacroDecisionResult r = new MacroDecisionResult();
            r.Success = false;
            r.ChosenIndex = -1;
            r.FallbackReason = reason;
            return r;
        }
    }
}
