// Directive #5.192 Task 2 - dynamic deck-thickness gate + shop basic-card removal priority.
//
// Pure helpers are Godot-free so the offline suite can assert exact thresholds/ordering. The live
// bridge is invoked from ScoreCardDraft / ShouldSkipCardReward (shared by P1 LocalDuo and P2
// fallback) and from the two shop planners (SpireStrategist-core plan + native RL loop).
// No game state is written here; the callers make the actual pick / skip / purchase.

using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    public static class DeckDietPolicy5_192
    {
        // ------------------------------------------------------------------------------------
        // Dynamic skip threshold. #5.194 gentle callback for 14..18 so Act 1 reaches Boss smoothly:
        //   12 => 20 · 14..18 => 38..54 · 19..21 => 66..74 · 22+ => 78
        // Still monotonic, still anti-bloat, but preserves Act 1 survival/tempo picks.
        // ------------------------------------------------------------------------------------
        public static double SkipThreshold(int deckSize, double skipRlBonus)
        {
            double t;
            if (deckSize <= 13) t = 20.0;
            else if (deckSize <= 18) t = 38.0 + (deckSize - 14) * 4.0;   // 38..54
            else if (deckSize <= 21) t = 66.0 + (deckSize - 19) * 4.0;   // 66..74
            else t = 78.0;
            double rl = Math.Max(-2.5, Math.Min(2.5, skipRlBonus)) * 4.0;
            if (deckSize <= 17 && rl > 3.5) rl = 3.5;
            t += rl;
            if (t < 12.0) t = 12.0;
            if (t > 88.0) t = 88.0;   // < the 94 must-pick floor, so S-tier cores are never lost
            return t;
        }

        /// <summary>
        /// #5.200: Act-aware elastic reference curve:
        ///   - Act 1 F1-3 floor guarantee (unless Neow already gave non-basic cards)
        ///   - Act 1 ref ~20, Act 2 ref ~25, Act 3+ ref ~30
        ///   - High cycle density (draw/discard/exhaust/orb >= 4) relaxes bloat penalty
        /// </summary>
        public static double SkipThreshold(
            int deckSize,
            double skipRlBonus,
            int actIndex,
            int floor,
            bool neowGaveNonBasic,
            int cycleDensity)
        {
            if (actIndex == 0 && floor <= 3 && !neowGaveNonBasic && deckSize <= 14)
            {
                return 5.0;
            }
            double t;
            if (actIndex <= 0)
            {
                if (deckSize <= 15) t = 24.0;
                else if (deckSize <= 21) t = 38.0 + (deckSize - 16) * 4.5;
                else t = 68.0 + Math.Min(12.0, (deckSize - 22) * 3.0);
            }
            else if (actIndex == 1)
            {
                if (deckSize <= 21) t = 30.0;
                else if (deckSize <= 26) t = 46.0 + (deckSize - 22) * 4.5;
                else t = 70.0 + Math.Min(12.0, (deckSize - 27) * 3.0);
            }
            else
            {
                if (deckSize <= 26) t = 34.0;
                else if (deckSize <= 31) t = 48.0 + (deckSize - 27) * 4.5;
                else t = 72.0 + Math.Min(12.0, (deckSize - 32) * 3.0);
            }

            if (cycleDensity >= 4)
            {
                t -= Math.Min(14.0, (cycleDensity - 3) * 3.5);
            }
            double rl = Math.Max(-2.5, Math.Min(2.5, skipRlBonus)) * 4.0;
            if (actIndex == 0 && deckSize <= 17 && rl > 3.5) rl = 3.5;
            t += rl;
            if (t < 5.0) t = 5.0;
            if (t > 88.0) t = 88.0;
            return t;
        }

        public static bool IsScalingCoreToken(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            return u == "DEMON_FORM" || u == "INFLAME" || u == "SPOT_WEAKNESS" || u == "LIMIT_BREAK"
                || u == "BRIMSTONE" || u == "BARRICADE" || u == "CORRUPTION" || u == "FEEL_NO_PAIN" || u == "DARK_EMBRACE"
                || u == "NOXIOUS_FUMES" || u == "ACCELERANT" || u == "ENVENOM" || u == "ACCURACY" || u == "AFTERIMAGE" || u == "FOOTWORK"
                || u == "DEFRAGMENT" || u == "CAPACITOR" || u == "BIASED_COGNITION" || u == "LOOP" || u == "CREATIVE_AI" || u == "ECHO_FORM" || u == "CONSUME"
                || u == "ORBIT" || u == "SEEKING_EDGE" || u == "THE_SEALED_THRONE" || u == "CHILD_OF_THE_STARS"
                || u == "CALCIFY" || u == "COVERING_FIRE" || u == "SERRATED_ARROWS" || u == "EXPLOSIVE_ARROWS"
                || u == "SONG_PATH" || u == "VIOLENT_CHORD" || u == "LULLABY" || u == "ECSTASY" || u == "APOTHEOSIS";
        }

        public static bool IsCycleCardToken(string u)
        {
            if (string.IsNullOrEmpty(u)) return false;
            return u.Contains("ACROBATICS") || u.Contains("BACKFLIP") || u.Contains("PREPARED")
                || u.Contains("CALCULATED_GAMBLE") || u.Contains("TOOLS_OF_THE_TRADE") || u.Contains("SHRUG")
                || u.Contains("POMMEL") || u.Contains("BATTLE_TRANCE") || u.Contains("OFFERING")
                || u.Contains("BURNING_PACT") || u.Contains("COOLHEADED") || u.Contains("SKIM")
                || u.Contains("SEEK") || u.Contains("HOLOGRAM") || u.Contains("OVERCLOCK")
                || u.Contains("ADRENALINE") || u.Contains("MASTER_OF_STRATEGY") || u.Contains("RUMMAGE")
                || u.Contains("DEEP_STRETCH") || u.Contains("ENCORE") || u.Contains("KI_HOP");
        }

        public static double EvaluateGrandFinaleAndScaling(string candToken, int deckSize, bool hasDeckManip, int scalingCount, int actIndex, int floor)
        {
            string u = (candToken ?? "").Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            double adj = 0.0;
            if (u == "GRAND_FINALE" && (deckSize > 12 || !hasDeckManip))
            {
                adj -= 45.0;
            }
            if (((actIndex == 0 && floor >= 8) || actIndex >= 1) && scalingCount < 2 && IsScalingCoreToken(u))
            {
                adj += (scalingCount == 0) ? 20.0 : 15.0;
            }
            return adj;
        }

        public static bool ShouldSkip(int deckSize, double bestCardScore, double skipRlBonus, out double threshold)
        {
            threshold = SkipThreshold(deckSize, skipRlBonus);
            if (bestCardScore < 1.0) return true;
            if (bestCardScore >= 94.0) return false;
            return bestCardScore < threshold;
        }

        /// <summary>
        /// Decaying penalty on mediocre transitional cards as the deck inflates. Genuine cores
        /// (90+) and worthless cards (<=0) are untouched: this only flattens the "meh" middle.
        /// </summary>
        public static double MediocrityPenalty(int deckSize, double score)
        {
            // #5.193: gentle decay only - a 55-75 score transitional damage card is still
            // legitimate while the deck is 14-18 cards; only flat filler gets discounted.
            if (deckSize <= 13 || score <= 0.0 || score >= 85.0) return 0.0;
            if (deckSize <= 18) return score >= 75.0 ? 0.0 : -(deckSize - 13) * 1.0;
            if (deckSize <= 21) return score >= 80.0 ? 0.0 : -10.0;
            return score >= 85.0 ? 0.0 : -18.0;
        }

        // ------------------------------------------------------------------------------------
        // Shop card-removal urgency. Higher = more urgent. Curses always win; among the basic
        // pair we remove whichever is redundant by count, but never strip the last 2 attackers
        // or the last blocker (class tilt: Necrobinder's DEFEND is worse than BODYGUARD).
        // ------------------------------------------------------------------------------------
        public static bool IsBasicStrike(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            string u = id.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u == "STRIKE" || u.StartsWith("STRIKE_", StringComparison.Ordinal);
        }

        public static bool IsBasicDefend(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            string u = id.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u == "DEFEND" || u.StartsWith("DEFEND_", StringComparison.Ordinal);
        }

        public static int CountBasicCards(IEnumerable<CardModel> deck)
        {
            if (deck == null) return 0;
            int cnt = 0;
            foreach (CardModel c in deck)
            {
                if (c == null) continue;
                string id = IdOf(c);
                if (IsBasicStrike(id) || IsBasicDefend(id)) cnt++;
            }
            return cnt;
        }

        public static int CountBasicCardsFromIds(IEnumerable<string> cardIds)
        {
            if (cardIds == null) return 0;
            int cnt = 0;
            foreach (string id in cardIds)
            {
                if (IsBasicStrike(id) || IsBasicDefend(id)) cnt++;
            }
            return cnt;
        }

        private static string IdOf(CardModel c)
        {
            try { return c != null && c.Id != null && c.Id.Entry != null ? c.Id.Entry.ToUpperInvariant() : ""; }
            catch { return ""; }
        }

        /// <summary>Pure numeric core (offline-testable): curse > redundant basic (>=5 basics) > other.</summary>
        public static double RemovalUrgency(bool isCurse, bool isStatus, bool strike, bool defend,
            int strikes, int defends, int attackers, int blockers, string className)
        {
            if (isCurse) return 1000.0;
            if (isStatus || (!strike && !defend)) return 0.0;
            int basics = strikes + defends;
            if (basics < 5) return 0.0;
            double urgency;
            if (strike)
            {
                if (attackers - strikes < 2) return 0.0;
                urgency = 600.0 + (strikes - defends) * 10.0 + (basics - 5) * 4.0;
                if (className != null && className.IndexOf("NECROBINDER", StringComparison.OrdinalIgnoreCase) >= 0)
                    urgency -= 8.0;
            }
            else
            {
                if (blockers - defends < 1) return 0.0;
                urgency = 600.0 + (defends - strikes) * 10.0 + (basics - 5) * 4.0;
                if (className != null && className.IndexOf("NECROBINDER", StringComparison.OrdinalIgnoreCase) >= 0)
                    urgency += 12.0;
            }
            return Math.Max(0.0, urgency);
        }

        public static double RemovalUrgency(CardModel card, IEnumerable<CardModel> deck, string className)
        {
            if (card == null) return 0.0;
            string id = IdOf(card);
            bool isCurse = false, isStatus = false;
            try
            {
                isCurse = card.Type == CardType.Curse;
                isStatus = card.Type == CardType.Status;
            }
            catch { }
            if (isCurse || isStatus)
                return RemovalUrgency(isCurse, isStatus, false, false, 0, 0, 0, 0, className);
            bool strike = IsBasicStrike(id);
            bool defend = IsBasicDefend(id);
            if (!strike && !defend) return 0.0;

            int strikes = 0, defends = 0, attackers = 0, blockers = 0;
            if (deck != null)
            {
                foreach (CardModel d in deck)
                {
                    if (d == null) continue;
                    string di = IdOf(d);
                    if (IsBasicStrike(di)) strikes++;
                    if (IsBasicDefend(di)) defends++;
                    try
                    {
                        if (d.Type == CardType.Attack) attackers++;
                        if (d.GainsBlock || di.Contains("DEFEND") || di.Contains("BLOCK")) blockers++;
                    }
                    catch { }
                }
            }
            // #5.168: Defend_Necrobinder is a known inferior keep (Bodyguard is permanent HP).
            string tilt = id == "DEFEND_NECROBINDER" ? "NECROBINDER" : className;
            return RemovalUrgency(false, false, strike, defend, strikes, defends, attackers, blockers, tilt);
        }

        public static string ClassNameOf(Player player)
        {
            try
            {
                if (player == null || player.Character == null || player.Character.Id == null) return "";
                return player.Character.Id.Entry ?? "";
            }
            catch { return ""; }
        }

        /// <summary>Boost for the high-score-is-better core shop planner (removal vs cards/relics).</summary>
        public static double PlanRemovalBoost(int deckSize, double urgency)
        {
            return PlanRemovalBoost(deckSize, urgency, 0);
        }

        /// <summary>Basic-count aware overload: when basic cards >= 5, strongly prioritize shop removal.</summary>
        public static double PlanRemovalBoost(int deckSize, double urgency, int basicCount)
        {
            if (urgency <= 0.0) return 0.0;
            double basicSurge = (basicCount >= 5) ? (22.0 + Math.Min(12.0, (basicCount - 5) * 3.0)) : 0.0;
            return Math.Min(115.0, 32.0 + urgency * 0.045 + Math.Min(20.0, Math.Max(0, deckSize - 10) * 1.2) + basicSurge);
        }

        /// <summary>Boost for the native RL shop loop (removal starts at 52/64; beats cards/relics when basics >= 5).</summary>
        public static double NativeRemovalScore(int deckSize, double urgency)
        {
            return NativeRemovalScore(deckSize, urgency, 0);
        }

        /// <summary>Basic-count aware overload: beats ordinary shop cards and mid/low relics when basics >= 5.</summary>
        public static double NativeRemovalScore(int deckSize, double urgency, int basicCount)
        {
            if (urgency <= 0.0) return 0.0;
            double basicSurge = (basicCount >= 5) ? (18.0 + Math.Min(12.0, (basicCount - 5) * 3.0)) : 0.0;
            return Math.Min(108.0, 52.0 + urgency * 0.035 + Math.Min(18.0, Math.Max(0, deckSize - 10)) + basicSurge);
        }
    }

    /// <summary>
    /// Directive #5.202: 3-stage anti-stall state machine for P1 NCardRewardSelectionScreen skip,
    /// keyed by RuntimeHelpers.GetHashCode(screenInstance).
    ///   Stage 1: ForceClick() / OnAlternateRewardSelected(0)
    ///   Stage 2: TrySetResult(null) + NOverlayStack.Remove
    ///   Stage 3: Force SelectCard(bestHolder) fallback so skip can never stall > 3s.
    /// </summary>
    public static class P1CardRewardSkipGuard5_202
    {
        private static int _lastScreenHash;
        private static int _attemptCount;

        public static void Reset()
        {
            _lastScreenHash = 0;
            _attemptCount = 0;
        }

        public static int NextStage(int screenInstanceHash)
        {
            if (screenInstanceHash == 0 || screenInstanceHash != _lastScreenHash)
            {
                _lastScreenHash = screenInstanceHash;
                _attemptCount = 1;
                return 1;
            }
            _attemptCount++;
            return _attemptCount >= 3 ? 3 : _attemptCount;
        }
    }
}
