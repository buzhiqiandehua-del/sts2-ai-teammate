// Directive #5.178 - out-of-combat permanent scaling / kill-yield card policy.
//
// Ground truth (sts2.dll read-only reflection, tests/probe_5_178_cards.cs):
//   FEED 1e  Damage=10 MaxHp=3   | HAND_OF_GREED 2e Damage=20 Gold=20
//   SHOW_OFF 1e ShowOffPower=2   | ALCHEMIZE 1e | GENETIC_ALGORITHM 1e Block=1 Increase=3
//   THE_SCYTHE 2e Damage=13 Increase=5 | ROYALTIES 1e Gold=30
//   FORBIDDEN_GRIMOIRE 2e | MAD_SCIENCE 1e (Improvement rider)
//   All Fatal cards only trigger on NON-minion deaths (HasPower(MinionPower) == false).
//
// Godot-free: reflection + arithmetic only. No Node / Control / scene access, so the whole
// module can be exercised in a standalone dotnet test process.

using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Combat;

namespace AiTeammate
{
    public enum MetaScalingCardKind
    {
        None = 0,
        FatalGain = 1,        // FEED / HAND_OF_GREED / SHOW_OFF
        PermanentGain = 2     // ALCHEMIZE / GENETIC_ALGORITHM / ...
    }

    public sealed class MetaScalingCardInfo
    {
        public string CardId = "";
        public MetaScalingCardKind Kind = MetaScalingCardKind.None;
        public bool Exhaust;
        public bool NeedsEmptyPotionSlot;
        public bool IsMinionSafe = true;   // Fatal cards only pay on non-minions
        public int Cost;
        public int EffectiveDamage;
        public double KillBonus;
        public double HoldPenalty;
        public double OpportunityCost;
    }

    public sealed class TeammateYieldInfo
    {
        public bool Viable;                 // there is a safe, ready teammate收割 window
        public bool TeammateReady;
        public bool TeammateHasPayableFatalCard;
        public bool TargetIsMinion;
        public int TeammateFatalDamage;
        public int TargetCurrentHp;
        public int TargetEffectiveHp;
        public int OurPlannedDamage;
        public int HpAfterOurSequence;
        public bool AlreadyInKillWindow;    // target HP <= teammate fatal damage before we act
        public bool PrecisionTrim;          // we trimmed it into [1, teammateFatalDamage]
        public bool StealsKill;             // we killed a target the teammate could have eaten
        public bool ShouldYield;            // leave this monster completely alone
        public double ScoreAdjust;

        public double StealPenaltyMagnitude { get { return ScoreAdjust < 0.0 ? -ScoreAdjust : 0.0; } }
        public double TrimBonusMagnitude { get { return ScoreAdjust > 0.0 ? ScoreAdjust : 0.0; } }
    }

    /// <summary>
    /// #5.178 Task 3: permanent out-of-combat value and two-player kill-yield coordination.
    /// Pure functions; every sts2.dll lookup is guarded so a canonical/offline model is safe.
    /// </summary>
    public static class MetaScalingCardPolicy
    {
        static string Id(CardModel card)
        {
            if (card == null || card.Id == null || card.Id.Entry == null) return "";
            return card.Id.Entry.ToUpperInvariant();
        }

        public static bool HasKeyword(CardModel card, string token)
        {
            if (card == null || string.IsNullOrEmpty(token)) return false;
            try
            {
                var kw = card.Keywords;
                if (kw == null) return false;
                foreach (CardKeyword k in kw)
                {
                    string ks = k.ToString();
                    if (ks != null && ks.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool HasMinionPower(Creature c)
        {
            if (c == null || c.Powers == null) return false;
            try
            {
                for (int i = 0; i < c.Powers.Count; i++)
                {
                    var p = c.Powers[i];
                    if (p == null) continue;
                    if (p.Id != null && p.Id.Entry != null &&
                        p.Id.Entry.IndexOf("MINION", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    if (p.GetType().Name.IndexOf("MinionPower", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch { }
            return false;
        }

        public static int CardCost(CardModel card)
        {
            if (card == null) return 99;
            try { return Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All)); }
            catch { return 99; }
        }

        public static int EstimateDamage(CardModel card, Player actor, Creature target,
            LearnedValueStore.SimCombatOverlay sim, int energy)
        {
            if (card == null) return 0;
            try
            {
                return (int)Math.Round(LearnedValueStore.EstimateCardEffectiveDamage(card, actor, target, 1, sim, energy));
            }
            catch
            {
                try
                {
                    if (card.DynamicVars != null && card.DynamicVars.ContainsKey("Damage"))
                        return Math.Max(0, (int)card.DynamicVars["Damage"].BaseValue + (card.IsUpgraded ? 3 : 0));
                }
                catch { }
            }
            return 0;
        }

        public static int AvailableEnergy(Player actor, LearnedValueStore.SimCombatOverlay sim)
        {
            if (sim != null) return Math.Max(0, sim.SimEnergy);
            try
            {
                if (actor != null && actor.PlayerCombatState != null) return Math.Max(0, actor.PlayerCombatState.Energy);
            }
            catch { }
            return 0;
        }

        public static MetaScalingCardInfo Classify(CardModel card, Player actor, Creature target,
            LearnedValueStore.SimCombatOverlay sim)
        {
            var info = new MetaScalingCardInfo();
            string id = Id(card);
            info.CardId = id;
            info.Cost = CardCost(card);
            info.Exhaust = HasKeyword(card, "Exhaust");
            info.EffectiveDamage = EstimateDamage(card, actor, target, sim, AvailableEnergy(actor, sim));
            switch (id)
            {
                case "FEED":
                    info.Kind = MetaScalingCardKind.FatalGain;
                    info.KillBonus = card != null && card.IsUpgraded ? 118.0 : 110.0;
                    info.HoldPenalty = 95.0;      // Exhaust: never spend it on a non-lethal turn
                    info.OpportunityCost = 0.0;
                    break;
                case "HAND_OF_GREED":
                    info.Kind = MetaScalingCardKind.FatalGain;
                    info.KillBonus = card != null && card.IsUpgraded ? 72.0 : 65.0;
                    info.HoldPenalty = 18.0;
                    break;
                case "SHOW_OFF":
                    info.Kind = MetaScalingCardKind.FatalGain;
                    info.KillBonus = 40.0;
                    info.HoldPenalty = 10.0;
                    break;
                case "ALCHEMIZE":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.NeedsEmptyPotionSlot = true;
                    info.OpportunityCost = 85.0;
                    break;
                case "GENETIC_ALGORITHM":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.OpportunityCost = 55.0;
                    break;
                case "THE_SCYTHE":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.OpportunityCost = 55.0;
                    break;
                case "ROYALTIES":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.OpportunityCost = 70.0;
                    break;
                case "FORBIDDEN_GRIMOIRE":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.OpportunityCost = 120.0;
                    break;
                case "MAD_SCIENCE":
                    info.Kind = MetaScalingCardKind.PermanentGain;
                    info.OpportunityCost = 65.0;
                    break;
            }
            return info;
        }

        /// <summary>
        /// Per-play adjustment. Returns a huge positive number when a Fatal card can finish a
        /// non-minion, a heavy negative when an Exhaust Fatal card would be wasted, and zero for
        /// ordinary cards (the caller keeps its existing scoring).
        /// </summary>
        public static double ScoreFatalCardPlay(CardModel card, Player actor, Creature target,
            LearnedValueStore.SimCombatOverlay sim, bool urgentSurvival, bool clearsOtherThreats)
        {
            var info = Classify(card, actor, target, sim);
            if (info.Kind != MetaScalingCardKind.FatalGain) return 0.0;
            if (target == null || HasMinionPower(target)) return 0.0;
            int effHp = target.CurrentHp + Math.Max(0, target.Block)
                + (sim != null && sim.SimEnemyAddedBlock.ContainsKey(target) ? sim.SimEnemyAddedBlock[target] : 0);
            bool canKill = info.EffectiveDamage >= effHp;
            if (canKill) return info.KillBonus;
            if (urgentSurvival || clearsOtherThreats) return 0.0;   // forced play is allowed
            return -info.HoldPenalty;
        }

        /// <summary>
        /// Terminal opportunity cost: a clearing sequence that leaves affordable permanent-gain
        /// cards unplayed in hand (or an empty potion slot with ALCHEMIZE) must be dominated.
        /// </summary>
        public static double ScoreUnplayedMetaCards(IEnumerable<CardModel> hand, int energy,
            int emptyPotionSlots, bool boardCleared)
        {
            if (!boardCleared || hand == null) return 0.0;
            double total = 0.0;
            foreach (CardModel card in hand)
            {
                var info = Classify(card, null, null, null);
                if (info.Kind != MetaScalingCardKind.PermanentGain) continue;
                if (info.Cost > energy) continue;
                if (info.NeedsEmptyPotionSlot && emptyPotionSlots <= 0) continue;
                total += info.OpportunityCost;
            }
            if (total <= 0.0) return 0.0;
            return -Math.Max(85.0, Math.Min(130.0, total));
        }

        // =====================================================================================
        // Directive #5.186 Task 1: non-lethal turn PLAY value for permanent-gain cards.
        //
        // Before #5.186 a PermanentGain card only ever earned value from the TERMINAL bias in
        // ScoreUnplayedMetaCards, which is gated on `boardCleared`. A 1-cost 0-damage / 0-Block
        // ALCHEMIZE therefore scored exactly 0.0 on every ordinary turn and lost to Strike/Defend
        // (and worse: ScoreUnplayedMetaCards returned 0.0 while the board was still alive, so the
        // card was simply held forever and eventually discarded unplayed).
        //
        // ALCHEMIZE Exhausts and hands over a free persistent potion (~30-60 macro value across the
        // rest of the run), so a strong human player burns it on the FIRST safe turn it is drawn as
        // long as one potion slot is empty. These tiers encode exactly that priority.
        // =====================================================================================
        public const double AlchemizeSuppressWhenFull = 45.0;   // no slot, no Exhaust synergy
        public const double PermanentGainHeavyPressure = 14;    // >= this unblocked: survive first

        /// <summary>Number of empty potion slots (null entries) on the actor, 0 when unknown.</summary>
        public static int CountEmptyPotionSlots(Player actor)
        {
            if (actor == null) return 0;
            try
            {
                var slots = actor.PotionSlots;
                if (slots == null) return 0;
                int empty = 0;
                for (int i = 0; i < slots.Count; i++) if (slots[i] == null) empty++;
                return empty;
            }
            catch { return 0; }
        }

        /// <summary>
        /// Per-play score for a permanent-gain card on a NON-lethal turn. Returns 0.0 when the card
        /// is not a permanent-gain card, when its precondition is missing (ALCHEMIZE with a full
        /// belt), or when this turn's unblocked damage is heavy/lethal (survive first).
        /// </summary>
        public static double ScorePermanentGainTurnPlay(CardModel card, Player actor,
            int unblockedDamage, bool fatalIncoming, int emptyPotionSlots)
        {
            var info = Classify(card, actor, null, null);
            if (info.Kind != MetaScalingCardKind.PermanentGain) return 0.0;
            if (info.NeedsEmptyPotionSlot && emptyPotionSlots <= 0) return 0.0;
            // Heavy / lethal pressure: Block and damage decide the turn, not a scaling card.
            if (fatalIncoming || unblockedDamage >= PermanentGainHeavyPressure) return 0.0;
            bool safe = unblockedDamage <= 6;    // no real threat this turn
            bool light = unblockedDamage <= 9;   // chip damage only
            switch (info.CardId)
            {
                case "ALCHEMIZE":
                    // A free persistent potion is worth more than a Strike/Defend on a safe turn.
                    return safe ? 75.0 : (light ? 58.0 : 22.0);
                case "GENETIC_ALGORITHM":
                    // Permanent +3 Block on the card itself; already gets Block value from the main
                    // scorer, so this rider only covers the permanent-growth side.
                    return safe ? 52.0 : (light ? 40.0 : 16.0);
                case "ROYALTIES":
                    // 30 Gold for 1 Energy: always worth a free turn, never worth a real one.
                    return safe ? 46.0 : (light ? 36.0 : 14.0);
                case "FORBIDDEN_GRIMOIRE":
                    return safe ? 50.0 : (light ? 38.0 : 15.0);
                case "MAD_SCIENCE":
                    return safe ? 44.0 : (light ? 34.0 : 13.0);
            }
            return 0.0;
        }

        static bool IsPayableFatalCard(CardModel card, Player teammate, Creature target,
            LearnedValueStore.SimCombatOverlay sim, out int dmg)
        {
            dmg = 0;
            string id = Id(card);
            if (id != "FEED" && id != "HAND_OF_GREED" && id != "SHOW_OFF") return false;
            int energy = AvailableEnergy(teammate, sim);
            if (CardCost(card) > energy) return false;
            dmg = EstimateDamage(card, teammate, target, sim, energy);
            return dmg > 0;
        }

        /// <summary>
        /// #5.178 Task 3.2 - should OUR action line deliberately leave a non-minion monster for a
        /// living teammate's FEED / HAND_OF_GREED? Safety first: only when the teammate is still in
        /// the fight, can pay for the Fatal card, and can actually finish the body (so its incoming
        /// disappears). Otherwise the ordinary kill path is untouched.
        /// </summary>
        public static TeammateYieldInfo EvaluateTeammateFatalYield(CombatState cs, Player actor,
            Player teammate, LearnedValueStore.SimCombatOverlay sim)
        {
            var result = new TeammateYieldInfo();
            if (cs == null || cs.Enemies == null || teammate == null || teammate.Creature == null
                || !teammate.Creature.IsAlive) return result;

            // Teammate must not have ended the turn. Offline tests drive this through the sim flag;
            // live games fall back to CombatManager (exactly the sts2.dll readiness signal).
            bool ready = false;
            if (sim != null && sim.SimTeammateReadyToEndTurn >= 0)
                ready = sim.SimTeammateReadyToEndTurn == 0;
            else
            {
                try { ready = !MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsPlayerReadyToEndTurn(teammate); }
                catch { ready = false; }
            }
            result.TeammateReady = ready;
            if (!ready) return result;

            Creature best = null;
            int bestHp = int.MaxValue;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                if (HasMinionPower(e)) continue;                 // Fatal never pays on minions
                int eff = e.CurrentHp + Math.Max(0, e.Block)
                    + (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e) ? sim.SimEnemyAddedBlock[e] : 0);
                if (eff < bestHp) { bestHp = eff; best = e; }
            }
            if (best == null) return result;
            result.TargetIsMinion = false;
            result.TargetCurrentHp = best.CurrentHp;
            result.TargetEffectiveHp = bestHp;

            int fatalDmg = 0;
            bool payable = false;
            try
            {
                var hand = teammate.PlayerCombatState != null ? teammate.PlayerCombatState.Hand : null;
                var cards = hand != null ? hand.Cards : null;
                if (cards != null)
                {
                    for (int hi = 0; hi < cards.Count; hi++)
                    {
                        int d = 0;
                        if (IsPayableFatalCard(cards[hi], teammate, best, sim, out d))
                        {
                            payable = true;
                            fatalDmg = Math.Max(fatalDmg, d);
                            result.TeammateHasPayableFatalCard = true;
                        }
                    }
                }
            }
            catch { }
            result.TeammateFatalDamage = fatalDmg;
            if (!payable || fatalDmg <= 0) return result;

            int ourDmg = (sim != null && sim.SimExtraDamage.ContainsKey(best)) ? sim.SimExtraDamage[best] : 0;
            result.OurPlannedDamage = ourDmg;
            int hpAfter = bestHp - ourDmg;
            result.HpAfterOurSequence = hpAfter;

            // The teammate's kill removes this body's whole intent, so leaving it alive is safe.
            result.Viable = true;
            result.AlreadyInKillWindow = bestHp > 0 && bestHp <= fatalDmg;

            if (result.AlreadyInKillWindow)
            {
                if (ourDmg <= 0)
                {
                    result.ShouldYield = true;
                    result.ScoreAdjust = 20.0;   // doing nothing to this body is the correct play
                }
                else if (hpAfter <= 0)
                {
                    result.StealsKill = true;
                    result.ScoreAdjust = IdBestFatal(teammate, best, sim) == "HAND_OF_GREED" ? -65.0 : -115.0;
                }
            }
            else if (ourDmg > 0 && hpAfter >= 1 && hpAfter <= fatalDmg)
            {
                result.PrecisionTrim = true;
                result.ScoreAdjust = IdBestFatal(teammate, best, sim) == "HAND_OF_GREED" ? 48.0 : 85.0;
            }
            else if (ourDmg > 0 && hpAfter <= 0)
            {
                // Killing a monster that was NOT in the teammate window is normal and unpenalised.
                result.ScoreAdjust = 0.0;
            }
            return result;
        }

        public static TeammateYieldInfo SelectMoreUrgentYield(TeammateYieldInfo currentBest, TeammateYieldInfo candidate)
        {
            if (candidate == null || !candidate.Viable) return currentBest ?? new TeammateYieldInfo();
            if (currentBest == null || !currentBest.Viable) return candidate;

            double candMag = Math.Abs(candidate.ScoreAdjust);
            double bestMag = Math.Abs(currentBest.ScoreAdjust);
            if (candMag > bestMag) return candidate;
            if (candMag < bestMag) return currentBest;

            int candRank = candidate.StealsKill ? 3 : (candidate.PrecisionTrim ? 2 : (candidate.ShouldYield ? 1 : 0));
            int bestRank = currentBest.StealsKill ? 3 : (currentBest.PrecisionTrim ? 2 : (currentBest.ShouldYield ? 1 : 0));
            if (candRank > bestRank) return candidate;
            if (candRank < bestRank) return currentBest;

            return candidate.TeammateFatalDamage > currentBest.TeammateFatalDamage ? candidate : currentBest;
        }

        public static TeammateYieldInfo EvaluateBestTeammateFatalYield(CombatState cs, Player actor,
            LearnedValueStore.SimCombatOverlay sim)
        {
            var best = new TeammateYieldInfo();
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2 || actor == null)
            {
                return best;
            }
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player mate = cs.Players[i];
                if (mate == null || mate == actor) continue;
                if (mate.Creature == null || !mate.Creature.IsAlive) continue;
                TeammateYieldInfo yi = EvaluateTeammateFatalYield(cs, actor, mate, sim);
                best = SelectMoreUrgentYield(best, yi);
            }
            return best;
        }

        static string IdBestFatal(Player teammate, Creature target, LearnedValueStore.SimCombatOverlay sim)
        {
            try
            {
                var hand = teammate.PlayerCombatState != null ? teammate.PlayerCombatState.Hand : null;
                var cards = hand != null ? hand.Cards : null;
                if (cards != null)
                {
                    for (int i = 0; i < cards.Count; i++)
                    {
                        int d = 0;
                        if (IsPayableFatalCard(cards[i], teammate, target, sim, out d))
                        {
                            string id = Id(cards[i]);
                            if (id == "FEED" || id == "HAND_OF_GREED") return id;
                        }
                    }
                }
            }
            catch { }
            return "FEED";
        }
    }
}
