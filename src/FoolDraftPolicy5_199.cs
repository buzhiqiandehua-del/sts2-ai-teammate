using System;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.199: FOOL (愚者) draft gates & archetype focusing:
    /// 1) Reject Retain-SADNESS polluters (MOURNING_BLOW, JEST, RUMMAGE, SORROWFUL_STRIKE, VITRIOL)
    ///    when the deck has 0 Sadness->Joy converters (ECSTASY, PUNCH_OF_JOY).
    /// 2) Focus between Archery/Impale (*_SHOT / AIM / COVERING_FIRE / SERRATED_ARROWS) vs
    ///    Melody/Note (CHO / WAH / KI / SONG_PATH / VIOLENT_CHORD / LULLABY / RHYTHM_STRIKE).
    /// 3) Act-1 clean damage boost when non-basic non-polluting damage cards < 3.
    /// </summary>
    public static class FoolDraftPolicy5_199
    {
        public static string LastGateReason = "none";

        public static bool IsSadnessGenerator(string u)
        {
            return u == "MOURNING_BLOW" || u == "JEST" || u == "RUMMAGE"
                || u == "SORROWFUL_STRIKE" || u == "VITRIOL";
        }

        public static bool IsDualSadnessJoyGenerator(string u)
        {
            return u == "BRIGHTEN_UP" || u == "SELF_DEPRECATE";
        }

        public static bool IsSadnessConverter(string u)
        {
            return u == "ECSTASY" || u == "PUNCH_OF_JOY" || u == "OPTIMISM";
        }

        public static bool IsArcheryCore(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            return u.EndsWith("_SHOT", StringComparison.Ordinal)
                || u == "TAKE_AIM" || u == "AIM"
                || u == "SERRATED_ARROWS" || u == "EXPLOSIVE_ARROWS"
                || u == "COVERING_FIRE" || u == "TRACKING" || u == "YAH"
                || u == "ARROW_STAB" || u == "BOW_SMACK"
                || u == "NAIL" || u == "UPROOT" || u == "RECALL"
                || u == "EPIC_RETRIEVAL" || u == "WREST";
        }

        public static bool IsNoteCore(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            return u.StartsWith("CHO_", StringComparison.Ordinal)
                || u.StartsWith("WAH_", StringComparison.Ordinal)
                || u.StartsWith("KI_", StringComparison.Ordinal)
                || u == "SONG_PATH" || u == "VIOLENT_CHORD"
                || u == "LULLABY" || u == "RHYTHM_STRIKE"
                || u == "STEADY_CADENCE" || u == "ENCORE" || u == "LOST_LUTE";
        }

        public static bool IsAct1CleanDamage(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            if (IsSadnessGenerator(u) || IsDualSadnessJoyGenerator(u)) return false;
            return u.EndsWith("_SHOT", StringComparison.Ordinal)
                || u == "WAH_HAMMER" || u == "WAH_SWEEP" || u == "WAH_CHO"
                || u == "WAH_CHO_KI" || u == "KI_HOP"
                || u == "BOW_SMACK" || u == "ARROW_STAB"
                || u == "NAIL" || u == "EPIC_RETRIEVAL" || u == "RHYTHM_STRIKE";
        }

        public static double EvaluateFoolDraftAdjustment(
            string candToken,
            int deckSize,
            int sadnessConverters,
            int sadnessCreators,
            int archeryCount,
            int noteCount,
            int cleanDmgCount,
            int actIndex,
            int floor,
            out string gateReason)
        {
            gateReason = "none";
            string u = FoolSemantics5_196.NormalizeCardToken(candToken);
            if (string.IsNullOrEmpty(u)) return 0.0;

            double adj = 0.0;

            // 1. Sadness converter gate
            if (IsSadnessGenerator(u))
            {
                if (sadnessConverters <= 0)
                {
                    gateReason = "no_sadness_converter";
                    return -35.0;
                }
                adj += 10.0;
                gateReason = "sadness_synergy";
            }
            else if (IsDualSadnessJoyGenerator(u))
            {
                if (sadnessConverters <= 0)
                {
                    gateReason = "no_sadness_converter";
                    return -18.0;
                }
                adj += 8.0;
                gateReason = "sadness_synergy";
            }
            else if (IsSadnessConverter(u) && sadnessCreators > 0 && sadnessConverters <= 0)
            {
                adj += 18.0;
                gateReason = "need_sadness_converter";
            }

            // 2. Archery vs Note focusing
            if (archeryCount >= 3 && archeryCount >= noteCount + 2)
            {
                if (IsArcheryCore(u))
                {
                    adj += Math.Min(14.0, 8.0 + (archeryCount - noteCount) * 1.5);
                    if (gateReason == "none") gateReason = "focus_archery";
                }
                else if (IsNoteCore(u) && u != "WAH_HAMMER" && u != "KI_HOP" && u != "SONG_PATH")
                {
                    adj -= 8.0;
                    if (gateReason == "none") gateReason = "off_archetype_note";
                }
            }
            else if (noteCount >= 3 && noteCount >= archeryCount + 2)
            {
                if (IsNoteCore(u))
                {
                    adj += Math.Min(14.0, 8.0 + (noteCount - archeryCount) * 1.5);
                    if (gateReason == "none") gateReason = "focus_note";
                }
                else if (IsArcheryCore(u) && u != "HEAVY_SHOT" && u != "HOBBLING_SHOT")
                {
                    adj -= 8.0;
                    if (gateReason == "none") gateReason = "off_archetype_archery";
                }
            }

            // 3. Act-1 clean damage floor
            if (actIndex == 0 && floor <= 15 && cleanDmgCount < 3 && IsAct1CleanDamage(u))
            {
                adj += 12.0;
                if (gateReason == "none") gateReason = "act1_need_dmg";
            }

            return adj;
        }

        public static double EvaluateLive(CardModel card, Player actor, RunState runState)
        {
            LastGateReason = "none";
            if (card == null || card.Id == null || !FoolSemantics5_196.IsFoolCharacter(actor)) return 0.0;

            int deckSize = 0;
            int sadnessConverters = 0;
            int sadnessCreators = 0;
            int archeryCount = 0;
            int noteCount = 0;
            int cleanDmgCount = 0;

            if (actor.Deck != null && actor.Deck.Cards != null)
            {
                var cards = actor.Deck.Cards;
                deckSize = cards.Count;
                for (int i = 0; i < cards.Count; i++)
                {
                    var dc = cards[i];
                    if (dc == null || dc.Id == null) continue;
                    string du = FoolSemantics5_196.NormalizeCardToken(dc.Id.Entry);
                    if (IsSadnessConverter(du)) sadnessConverters++;
                    if (IsSadnessGenerator(du) || IsDualSadnessJoyGenerator(du)) sadnessCreators++;
                    if (IsArcheryCore(du)) archeryCount++;
                    if (IsNoteCore(du)) noteCount++;
                    if (IsAct1CleanDamage(du)) cleanDmgCount++;
                }
            }

            int actIndex = runState != null ? runState.CurrentActIndex : 0;
            int floor = runState != null ? runState.TotalFloor : 1;

            string reason;
            double res = EvaluateFoolDraftAdjustment(
                card.Id.Entry, deckSize, sadnessConverters, sadnessCreators,
                archeryCount, noteCount, cleanDmgCount, actIndex, floor, out reason);
            LastGateReason = reason;
            return res;
        }

        public static double EvaluateSadnessHandTax(
            int sadnessAdded,
            int totalSadnessInHand,
            bool hasConverter,
            bool boardCleared,
            bool savedFromLethal,
            bool isBossOrElite)
        {
            if (sadnessAdded <= 0 || hasConverter || boardCleared || savedFromLethal) return 0.0;
            double perCard = isBossOrElite ? 28.0 : 20.0;
            double tax = sadnessAdded * perCard;
            if (totalSadnessInHand >= 2)
            {
                tax += sadnessAdded * 10.0;
            }
            return tax;
        }

        public static bool ActorHasSadnessConverter(Player actor)
        {
            if (actor == null) return false;
            try
            {
                if (actor.Creature != null && LearnedValueStore.HasPowerExact(actor.Creature, "ECSTASY_POWER", "EcstasyPower"))
                    return true;
                var pcs = actor.PlayerCombatState;
                if (pcs != null)
                {
                    CardPile[] piles = new CardPile[] { pcs.Hand, pcs.DrawPile, pcs.DiscardPile };
                    for (int pi = 0; pi < piles.Length; pi++)
                    {
                        var pile = piles[pi];
                        if (pile == null || pile.Cards == null) continue;
                        for (int ci = 0; ci < pile.Cards.Count; ci++)
                        {
                            var c = pile.Cards[ci];
                            if (c == null || c.Id == null) continue;
                            string u = FoolSemantics5_196.NormalizeCardToken(c.Id.Entry);
                            if (IsSadnessConverter(u)) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
