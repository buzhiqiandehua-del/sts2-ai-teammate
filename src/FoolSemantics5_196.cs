using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.196: IL-verified sts2.dll FOOL character mechanics, Beam simulation bridges,
    /// and draft synergy scoring. Pure static helpers; zero external DLL dependencies.
    /// </summary>
    public static class FoolSemantics5_196
    {
        public static string NormalizeCardToken(string rawId)
        {
            if (string.IsNullOrEmpty(rawId)) return "";
            string u = rawId.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u;
        }

        public static bool IsFoolCharacter(Player p)
        {
            if (p == null || p.Character == null || p.Character.Id == null) return false;
            string e = p.Character.Id.Entry ?? "";
            return e.IndexOf("FOOL", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsFoolCardToken(string normToken)
        {
            if (string.IsNullOrEmpty(normToken)) return false;
            return normToken.EndsWith("_FOOL", StringComparison.Ordinal)
                || normToken.EndsWith("_SHOT", StringComparison.Ordinal)
                || normToken.StartsWith("WAH_", StringComparison.Ordinal)
                || normToken.StartsWith("KI_", StringComparison.Ordinal)
                || normToken.StartsWith("CHO_", StringComparison.Ordinal)
                || normToken == "BOW_SMACK" || normToken == "MOURNING_BLOW"
                || normToken == "SONG_PATH" || normToken == "COVERING_FIRE"
                || normToken == "RHYTHM_STRIKE" || normToken == "ARROW_STAB"
                || normToken == "RUMMAGE" || normToken == "VIOLENT_CHORD"
                || normToken == "LULLABY" || normToken == "LOST_LUTE"
                || normToken == "YAH" || normToken == "EXPLOSIVE_ARROWS"
                || normToken == "SERRATED_ARROWS" || normToken == "STRETCH"
                || normToken == "TAKE_AIM" || normToken == "AIM"
                || normToken == "OPTIMISM" || normToken == "RECALL"
                || normToken == "TWIN_SHOT" || normToken == "GROWTH"
                || normToken == "YOGA" || normToken == "ENRAPTURE"
                || normToken == "LOCKED_IN" || normToken == "BLOT_OUT_THE_SKY"
                || normToken == "WHISTLING_ARROWS" || normToken == "FLORESCENCE"
                || normToken == "ENCORE" || normToken == "KI_VERSE"
                || normToken == "ALL_IS_WELL" || normToken == "MOTIF"
                || normToken == "TUNE" || normToken == "HIDDEN_ROOTS"
                || normToken == "ECSTASY" || normToken == "SIMPLETON"
                || normToken == "MYTHIC_FORM" || normToken == "ENNUI"
                || normToken == "QUIETUS" || normToken == "DISLIKE_YOU";
        }

        /// <summary>
        /// sts2.dll IL: HeavyShot.ModifyAimAmount multiplies AimPower.Amount by DynamicVars["AimMultiplier"] (default 2).
        /// </summary>
        public static double GetAimMultiplier(CardModel card, string normToken)
        {
            if (normToken == "HEAVY_SHOT")
            {
                try
                {
                    if (card != null && card.DynamicVars != null && card.DynamicVars.ContainsKey("AimMultiplier"))
                    {
                        double mv = (double)card.DynamicVars["AimMultiplier"].BaseValue;
                        if (mv > 1.0) return mv;
                    }
                }
                catch { }
                return 2.0;
            }
            return 1.0;
        }

        /// <summary>
        /// sts2.dll IL: AimPower.ModifyDamageAdditive adds +Amount to ANY Powered Attack (IsPoweredAttack),
        /// scaled by HeavyShot.ModifyAimAmount when applicable, and AimPower.AfterAttack consumes it.
        /// </summary>
        public static double GetAimAdditiveDamage(Creature actorCreature, CardModel card, LearnedValueStore.SimCombatOverlay sim)
        {
            if (card == null || card.Type != CardType.Attack) return 0.0;
            int baseAim = 0;
            if (actorCreature != null)
            {
                baseAim = LearnedValueStore.GetPowerAmount(actorCreature, "AIM_POWER");
                if (baseAim <= 0) baseAim = LearnedValueStore.GetPowerAmount(actorCreature, "AIM");
            }
            int effAim = (sim != null && sim.SimConsumedAim) ? 0 : (baseAim + (sim != null ? sim.SimAimDelta : 0));
            if (effAim <= 0) return 0.0;
            string u = NormalizeCardToken(card.Id != null ? card.Id.Entry : "");
            return effAim * GetAimMultiplier(card, u);
        }

        public static bool IsTargetImpaled(Creature target, LearnedValueStore.SimCombatOverlay sim)
        {
            if (target == null) return false;
            if (LearnedValueStore.HasPowerEntry(target, "IMPALED")) return true;
            return sim != null && sim.SimAddedImpaled != null && sim.SimAddedImpaled.Contains(target);
        }

        /// <summary>
        /// sts2.dll IL:
        /// - WahHammer.ModifyDamageMultiplicative: 2x when target HasPower&lt;ImpaledPower&gt;()
        /// (TrackingPower checks WeakPower and is already folded in BattleTraceRecorder.)
        /// </summary>
        public static double GetFoolCardDamageMultiplier(Creature actorCreature, Creature target, CardModel card, LearnedValueStore.SimCombatOverlay sim)
        {
            double mult = 1.0;
            if (card == null) return mult;
            string u = NormalizeCardToken(card.Id != null ? card.Id.Entry : "");
            bool impaled = IsTargetImpaled(target, sim);
            if (u == "WAH_HAMMER" && impaled)
            {
                mult *= 2.0;
            }
            return mult;
        }

        /// <summary>
        /// sts2.dll IL: RhythmStrike uses CalculatedHits = 1 + notes/melodies played this turn.
        /// </summary>
        public static int GetRhythmStrikeHitCount(CardModel card, LearnedValueStore.SimCombatOverlay sim)
        {
            if (card == null || card.Id == null) return 1;
            string u = NormalizeCardToken(card.Id.Entry);
            if (u != "RHYTHM_STRIKE") return 1;
            int notes = 0;
            if (sim != null)
            {
                notes = Math.Max(0, sim.SimPlayedWahThisTurn + sim.SimPlayedChoThisTurn + sim.SimPlayedKiThisTurn);
            }
            else
            {
                var snap = FoolCombatTracker.GetSnapshot();
                if (snap.IsActive) notes = Math.Max(0, snap.WahCount + snap.ChoCount + snap.KiCount);
            }
            return Math.Max(1, 1 + notes);
        }

        /// <summary>
        /// sts2.dll IL: CoveringFirePower.AfterArrowShot grants Amount Block to each alive teammate
        /// (excluding owner). Returns the per-teammate block amount for SimTeamBlockGained.
        /// </summary>
        public static int EstimateCoveringFireTeamBlock(Creature actorCreature, bool isArcheryShot, LearnedValueStore.SimCombatOverlay sim, int aliveTeammates)
        {
            if (!isArcheryShot || aliveTeammates <= 0) return 0;
            int baseCf = actorCreature != null ? LearnedValueStore.GetPowerAmountExact(actorCreature, "COVERING_FIRE_POWER", "CoveringFirePower") : 0;
            int simCf = sim != null ? sim.SimCoveringFireDelta : 0;
            int total = baseCf + simCf;
            return total > 0 ? total : 0;
        }

        public static int EstimateHarmonicShieldBlock(CardModel card, int wahCount, int choCount, int kiCount)
        {
            int baseBlk = 4;
            int extraBlk = 4;
            try
            {
                if (card != null && card.DynamicVars != null)
                {
                    if (card.DynamicVars.ContainsKey("CalculationBase") && card.DynamicVars["CalculationBase"].BaseValue > 0)
                        baseBlk = (int)card.DynamicVars["CalculationBase"].BaseValue;
                    else if (card.DynamicVars.ContainsKey("Block") && card.DynamicVars["Block"].BaseValue > 0)
                        baseBlk = (int)card.DynamicVars["Block"].BaseValue;
                    if (card.DynamicVars.ContainsKey("CalculationExtra") && card.DynamicVars["CalculationExtra"].BaseValue > 0)
                        extraBlk = (int)card.DynamicVars["CalculationExtra"].BaseValue;
                    else if (card.IsUpgraded)
                        extraBlk = 6;
                }
            }
            catch { }
            int noteTypes = (wahCount > 0 ? 1 : 0) + (choCount > 0 ? 1 : 0) + (kiCount > 0 ? 1 : 0);
            return baseBlk + extraBlk * noteTypes;
        }

        public static int CountAliveTeammates(CombatState cs, Player actor)
        {
            if (cs == null || cs.Players == null) return 0;
            int cnt = 0;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                var pl = cs.Players[i];
                if (pl == null || object.ReferenceEquals(pl, actor) || pl.Creature == null) continue;
                if (pl.Creature.IsAlive && pl.Creature.CurrentHp > 0) cnt++;
            }
            return cnt;
        }

        /// <summary>
        /// Evaluates Yoga (AllAllies Stretch) and Enrapture (AnyAlly Stretch + Vigor) teammate synergy.
        /// Stretch amplifies each teammate's next Block skill; Vigor adds flat attack damage if mate can still act.
        /// </summary>
        public static double EstimateAllyStretchSynergyValue(
            CombatState cs,
            Player actor,
            Creature targetAlly,
            int stretchGain,
            bool allAllies,
            int vigorGain)
        {
            if (cs == null || cs.Players == null || (stretchGain <= 0 && vigorGain <= 0)) return 0.0;
            double total = 0.0;
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player pl = cs.Players[i];
                if (pl == null || object.ReferenceEquals(pl, actor) || pl.Creature == null) continue;
                if (!pl.Creature.IsAlive || pl.Creature.CurrentHp <= 0) continue;
                if (!allAllies && targetAlly != null && !object.ReferenceEquals(pl.Creature, targetAlly)) continue;

                bool canAct = !LearnedValueStore.IsMateReadyToEndTurn(pl);
                int handBlockSkills = 0;
                try
                {
                    if (pl.PlayerCombatState != null && pl.PlayerCombatState.Hand != null && pl.PlayerCombatState.Hand.Cards != null)
                    {
                        var h = pl.PlayerCombatState.Hand.Cards;
                        for (int hi = 0; hi < h.Count; hi++)
                        {
                            CardModel hc = h[hi];
                            if (hc != null && hc.Type == CardType.Skill && hc.GainsBlock) handBlockSkills++;
                        }
                    }
                }
                catch { }
                double mateFactor = canAct ? (handBlockSkills > 0 ? 1.0 : 0.75) : 0.35;
                if (stretchGain > 0) total += stretchGain * 2.8 * mateFactor;
                if (vigorGain > 0) total += vigorGain * (canAct ? 2.4 : 0.5);
                if (!allAllies) break;
            }
            return total;
        }

        /// <summary>
        /// sts2.dll IL: SongPathPower (first Cho -> +Block), ViolentChordPower (first Wah -> +AoE),
        /// LullabyPower (first time Cho+Wah+Ki all played -> +Block).
        /// </summary>
        public static void EstimateMelodyPowerBonuses(
            Creature actorCreature,
            FoolNoteKind noteKind,
            LearnedValueStore.SimCombatOverlay sim,
            out int blockGain,
            out int aoeDmg)
        {
            EstimateMelodyPowerBonuses(
                actorCreature,
                noteKind == FoolNoteKind.Wah,
                noteKind == FoolNoteKind.Cho,
                noteKind == FoolNoteKind.Ki,
                sim,
                out blockGain,
                out aoeDmg);
        }

        public static void EstimateMelodyPowerBonuses(
            Creature actorCreature,
            bool hasWah,
            bool hasCho,
            bool hasKi,
            LearnedValueStore.SimCombatOverlay sim,
            out int blockGain,
            out int aoeDmg)
        {
            blockGain = 0;
            aoeDmg = 0;
            if (!hasWah && !hasCho && !hasKi) return;

            int wah = sim != null ? sim.SimPlayedWahThisTurn : 0;
            int cho = sim != null ? sim.SimPlayedChoThisTurn : 0;
            int ki = sim != null ? sim.SimPlayedKiThisTurn : 0;

            if (hasCho && cho == 0)
            {
                int sp = (actorCreature != null ? LearnedValueStore.GetPowerAmountExact(actorCreature, "SONG_PATH_POWER", "SongPathPower") : 0)
                    + (sim != null ? sim.SimSongPathDelta : 0);
                if (sp > 0) blockGain += sp;
            }
            if (hasWah && wah == 0)
            {
                int vc = (actorCreature != null ? LearnedValueStore.GetPowerAmountExact(actorCreature, "VIOLENT_CHORD_POWER", "ViolentChordPower") : 0)
                    + (sim != null ? sim.SimViolentChordDelta : 0);
                if (vc > 0) aoeDmg += vc;
            }
            bool proccd = sim != null && sim.SimLullabyProccd;
            if (!proccd)
            {
                int nW = wah + (hasWah ? 1 : 0);
                int nC = cho + (hasCho ? 1 : 0);
                int nK = ki + (hasKi ? 1 : 0);
                if (nW > 0 && nC > 0 && nK > 0)
                {
                    int lul = (actorCreature != null ? LearnedValueStore.GetPowerAmountExact(actorCreature, "LULLABY_POWER", "LullabyPower") : 0)
                        + (sim != null ? sim.SimLullabyDelta : 0);
                    if (lul > 0) blockGain += lul;
                }
            }
        }

        /// <summary>
        /// Calibrated draft bonus for FOOL cards missing from baseline card_scores.json.
        /// Keeps deck synergy monotonic and protects thin decks from junk.
        /// </summary>
        public static double ScoreFoolDraftCard(
            string normToken,
            int deckSize,
            int archeryShotCount,
            int impalePayoffCount,
            int noteCardCount,
            int aimSourceCount,
            int partySize)
        {
            if (string.IsNullOrEmpty(normToken)) return 0.0;
            if (normToken == "STRIKE_FOOL" || normToken == "DEFEND_FOOL") return -12.0;

            // High-value Archery shots (Impale + Aim multipliers + Covering Fire triggers)
            if (normToken == "HEAVY_SHOT") return 26.0 + aimSourceCount * 5.0;
            if (normToken == "HOBBLING_SHOT") return 28.0 + impalePayoffCount * 3.0;
            if (normToken == "TRICK_SHOT") return 25.0 + impalePayoffCount * 2.5;
            if (normToken == "TWIN_SHOT" || normToken == "QUICK_SHOT") return 26.0 + impalePayoffCount * 2.5;
            if (normToken == "OPTIMISM") return 22.0;
            if (normToken == "RECALL") return 18.0 + Math.Min(10.0, archeryShotCount * 2.5);
            if (normToken == "SKY_SHOT") return 22.0 + aimSourceCount * 3.5;
            if (normToken == "FOOLISH_SHOT") return 16.0;

            // Duo & Power engines
            if (normToken == "COVERING_FIRE") return (partySize >= 2 ? 28.0 : 8.0) + Math.Min(12.0, archeryShotCount * 3.0);
            if (normToken == "SONG_PATH") return 22.0 + Math.Min(12.0, noteCardCount * 2.5);
            if (normToken == "VIOLENT_CHORD" || normToken == "LULLABY") return 22.0 + Math.Min(12.0, noteCardCount * 2.5);
            if (normToken == "SERRATED_ARROWS" || normToken == "EXPLOSIVE_ARROWS" || normToken == "YAH")
                return 22.0 + Math.Min(14.0, archeryShotCount * 3.5);

            // Impale payoffs & note tempo
            if (normToken == "WAH_HAMMER") return 20.0 + Math.Min(12.0, archeryShotCount * 3.0);
            if (normToken == "WAH_SWEEP") return 21.0; // AoE note attack
            if (normToken == "WAH_CHO") return 22.0;   // 0-cost dual-note Block+Damage
            if (normToken == "KI_HOP") return 20.0 + Math.Min(10.0, archeryShotCount * 2.5);
            if (normToken == "KI_REST") return 18.0 + Math.Min(10.0, noteCardCount * 2.0);
            if (normToken == "BOW_SMACK") return 16.0 + Math.Min(10.0, archeryShotCount * 2.5);
            if (normToken == "MOURNING_BLOW") return 6.0;
            if (normToken == "RHYTHM_STRIKE") return 18.0 + Math.Min(14.0, noteCardCount * 3.0);
            if (normToken == "ARROW_STAB") return 20.0 + Math.Min(10.0, archeryShotCount * 2.5);
            if (normToken == "RUMMAGE") return 6.0;
            if (normToken == "TAKE_AIM" || normToken.Contains("AIM")) return 18.0 + Math.Min(12.0, archeryShotCount * 3.0);
            if (IsFoolCardToken(normToken)) return 14.0;
            return 0.0;
        }
    }
}
