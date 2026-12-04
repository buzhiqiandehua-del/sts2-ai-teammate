// Directive #5.171 Task 1 - StatusCardSemanticRegistry.
//
// A single, auditable knowledge base for EVERY non-abstract, non-Mock, non-Deprecated
// `CardType.Status` card (18) and the two PLAYABLE `CardType.Curse` cards in sts2.dll.
//
// Verified by reflection over the real assembly (tests/probe_5_171.cs):
//   STATUS_COUNT=20  -> 18 real + DEPRECATED_CARD + MOCK_STATUS_CARD
//   Curse            -> 18 real + MOCK_CURSE_CARD, of which only ENTHRALLED / SPORE_MIND
//                       carry no `Unplayable` keyword and a canonical cost >= 0.
//
// The registry is the single source of truth for three questions the rest of the mod used to
// answer with a blanket `card.Type == Status || card.Type == Curse`:
//   1. may the AI ever PLAY this card?            -> IsPlayableStatusOrCurse / PassesPlayabilityGate
//   2. what does it cost us to leave it in hand?   -> GetTurnEndHpLoss / GetTurnEndBlockableDamage
//   3. how badly do we want to discard/exhaust it? -> GetDiscardExhaustPriority
//
// Nothing here reads the immutable baselines; every value is either an id from sts2.dll or a
// DynamicVars / CanonicalVars lookup on the live card instance.

using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>What the card actually DOES when it is played (or when it is left in hand).</summary>
    public enum StatusPayoffKind
    {
        /// <summary>Unplayable, no turn-end effect: pure hand clog.</summary>
        HandClog,
        /// <summary>Unplayable + Ethereal: auto-exhausts at turn end, cheap to ignore.</summary>
        EtherealClog,
        /// <summary>Playable, playing it removes it from hand and prevents an end-of-turn HP loss.</summary>
        PlayableCleanseHpLoss,
        /// <summary>Playable, playing it removes it and prevents end-of-turn blockable damage.</summary>
        PlayableCleanseDamage,
        /// <summary>Playable + draws cards (SLIMED).</summary>
        PlayableDrawAndCleanse,
        /// <summary>Playable, pushes the Sandpit countdown (FRANTIC_ESCAPE).</summary>
        PlayableSandpitPush,
        /// <summary>Playable and MUST be played before any other card (ENTHRALLED).</summary>
        MandatoryPlayFirst,
        /// <summary>Playable Curse that permanently thins the deck (SPORE_MIND).</summary>
        PlayableCurseCleanse,
        /// <summary>KnowledgeDemon choice status: applied on pick, never sits in hand.</summary>
        KnowledgeDemonChoice
    }

    public class StatusCardProfile
    {
        public string Id;
        public string DisplayName;
        public bool IsCurse;
        public bool Playable;
        public int Cost;
        /// <summary>Unblockable HP loss taken at end of turn while still in hand (BECKON = 6).</summary>
        public int TurnEndHpLoss;
        /// <summary>Blockable damage taken at end of turn while still in hand (BURN / TOXIC / ...).</summary>
        public int TurnEndDamage;
        public bool Ethereal;
        public bool Unplayable;
        public bool Retain;
        public bool Eternal;
        public bool MandatoryPlayFirst;
        public bool ExhaustsItself;
        public int DrawOnPlay;
        public StatusPayoffKind Kind;
        public string Note;

        public StatusCardProfile(string id, string name, bool isCurse, bool playable, int cost, StatusPayoffKind kind, string note)
        {
            Id = id;
            DisplayName = name;
            IsCurse = isCurse;
            Playable = playable;
            Cost = cost;
            Kind = kind;
            Note = note;
        }
    }

    public static class StatusCardSemanticRegistry
    {
        private static readonly object _lock = new object();
        private static Dictionary<string, StatusCardProfile> _map;

        /// <summary>Entry values are the real `card.Id.Entry` strings from sts2.dll (no CARD. prefix).</summary>
        private static void Seed()
        {
            if (_map != null) return;
            lock (_lock)
            {
                if (_map != null) return;
                var m = new Dictionary<string, StatusCardProfile>(StringComparer.OrdinalIgnoreCase);

                // ---------------------------------------------------------------- 1. PLAYABLE STATUSES
                Add(m, "BECKON", "Beckon", false, true, 1, StatusPayoffKind.PlayableCleanseHpLoss,
                    "Turn end in hand: 6 unblockable HP loss. Playing/discarding/exhausting it prevents the loss.");
                m["BECKON"].TurnEndHpLoss = 6;

                Add(m, "TOXIC", "Toxic", false, true, 1, StatusPayoffKind.PlayableCleanseDamage,
                    "Turn end in hand: 5 blockable damage. Playing also Exhausts it permanently.");
                m["TOXIC"].TurnEndDamage = 5;
                m["TOXIC"].ExhaustsItself = true;

                Add(m, "SLIMED", "Slimed", false, true, 1, StatusPayoffKind.PlayableDrawAndCleanse,
                    "Play: draw 1 (Cards=1) and Exhaust it permanently.");
                m["SLIMED"].DrawOnPlay = 1;
                m["SLIMED"].ExhaustsItself = true;

                Add(m, "DEBRIS", "Debris", false, true, 1, StatusPayoffKind.PlayableCleanseDamage,
                    "Play: permanently Exhausts itself out of the deck (deck thinning + Exhaust synergies).");
                m["DEBRIS"].ExhaustsItself = true;

                Add(m, "FRANTIC_ESCAPE", "Frantic Escape", false, true, 1, StatusPayoffKind.PlayableSandpitPush,
                    "Sandpit countdown +1 and this combat's card cost +1. Target = Self.");

                // ---------------------------------------------------------------- 2. PLAYABLE CURSES
                Add(m, "ENTHRALLED", "Enthralled", true, true, 2, StatusPayoffKind.MandatoryPlayFirst,
                    "Eternal. sts2 locks every other card until Enthralled is played, so it MUST go first.");
                m["ENTHRALLED"].Eternal = true;
                m["ENTHRALLED"].MandatoryPlayFirst = true;

                Add(m, "SPORE_MIND", "Spore Mind", true, true, 1, StatusPayoffKind.PlayableCurseCleanse,
                    "Play: permanently Exhausts itself out of the combat deck.");
                m["SPORE_MIND"].ExhaustsItself = true;

                // ------------------------------------------------- 3. UNPLAYABLE TURN-END DAMAGE STATUSES
                Add(m, "BURN", "Burn", false, false, -1, StatusPayoffKind.HandClog,
                    "Unplayable. Turn end in hand: 2 blockable damage (Damage=2 / Burn+ via DynamicVars).");
                m["BURN"].TurnEndDamage = 2;
                m["BURN"].Unplayable = true;

                Add(m, "INFECTION", "Infection", false, false, -1, StatusPayoffKind.HandClog,
                    "Unplayable. Turn end in hand: 3 blockable damage (Damage=3).");
                m["INFECTION"].TurnEndDamage = 3;
                m["INFECTION"].Unplayable = true;

                Add(m, "WITHER", "Wither", false, false, -1, StatusPayoffKind.HandClog,
                    "Unplayable. Turn end in hand: 3 blockable damage (Damage=3).");
                m["WITHER"].TurnEndDamage = 3;
                m["WITHER"].Unplayable = true;

                // ------------------------------------- 4. UNPLAYABLE PASSIVE / HAND-CLOG / ON-DRAW STATUSES
                Add(m, "SADNESS", "Sadness", false, false, -1, StatusPayoffKind.HandClog,
                    "Retain + Unplayable: permanently clogs the hand. For the Fool it feeds Growth / "
                    + "BrightenUp / Sorrow-to-Joy converters, so it is worth keeping there.");
                m["SADNESS"].Unplayable = true;
                m["SADNESS"].Retain = true;

                Add(m, "WOUND", "Wound", false, false, -1, StatusPayoffKind.HandClog,
                    "Unplayable, non-Ethereal: real hand clog.");
                m["WOUND"].Unplayable = true;

                Add(m, "SOOT", "Soot", false, false, -1, StatusPayoffKind.HandClog,
                    "Unplayable, non-Ethereal: real hand clog.");
                m["SOOT"].Unplayable = true;

                Add(m, "DAZED", "Dazed", false, false, -1, StatusPayoffKind.EtherealClog,
                    "Ethereal + Unplayable: auto-exhausts at turn end, so manual Exhaust has low value.");
                m["DAZED"].Unplayable = true;
                m["DAZED"].Ethereal = true;

                Add(m, "VOID", "Void", false, false, -1, StatusPayoffKind.EtherealClog,
                    "Ethereal + Unplayable: AfterCardDrawn costs 1 Energy (Energy=1), then auto-exhausts.");
                m["VOID"].Unplayable = true;
                m["VOID"].Ethereal = true;

                // ------------------------------------------------- 5. KNOWLEDGEDEMON CHOICE STATUSES (OnChosen)
                Add(m, "AMNESIA", "Amnesia", false, false, -1, StatusPayoffKind.KnowledgeDemonChoice,
                    "KnowledgeDemon OnChosen: -2 draw and -1 Energy this turn (Cards=2, Energy=1).");
                Add(m, "DISINTEGRATION", "Disintegration", false, false, -1, StatusPayoffKind.KnowledgeDemonChoice,
                    "KnowledgeDemon OnChosen: 6 damage at end of turn (DisintegrationPower=6).");
                Add(m, "MIND_ROT", "Mind Rot", false, false, -1, StatusPayoffKind.KnowledgeDemonChoice,
                    "KnowledgeDemon OnChosen: -1 draw per turn (MindRotPower=1).");
                Add(m, "SLOTH", "Sloth", false, false, -1, StatusPayoffKind.KnowledgeDemonChoice,
                    "KnowledgeDemon OnChosen: at most 3 cards per turn (SlothPower=3).");
                Add(m, "WASTE_AWAY", "Waste Away", false, false, -1, StatusPayoffKind.KnowledgeDemonChoice,
                    "KnowledgeDemon OnChosen: -1 Energy per turn (WasteAwayPower=1).");

                _map = m;
            }
        }

        private static void Add(Dictionary<string, StatusCardProfile> m, string id, string name,
            bool isCurse, bool playable, int cost, StatusPayoffKind kind, string note)
        {
            m[id] = new StatusCardProfile(id, name, isCurse, playable, cost, kind, note);
        }

        public static int Count { get { Seed(); return _map.Count; } }

        /// <summary>Normalises "CARD.BECKON" / "Beckon" / "BECKON" to the registry key.</summary>
        public static string NormalizeKey(string idOrEntry)
        {
            if (string.IsNullOrEmpty(idOrEntry)) return "";
            string s = idOrEntry;
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < s.Length) s = s.Substring(dot + 1);
            return s.Trim().ToUpperInvariant();
        }

        public static StatusCardProfile Get(string idOrEntry)
        {
            Seed();
            string k = NormalizeKey(idOrEntry);
            if (k.Length == 0) return null;
            StatusCardProfile p;
            return _map.TryGetValue(k, out p) ? p : null;
        }

        public static StatusCardProfile Get(CardModel card)
        {
            if (card == null) return null;
            try
            {
                if (card.Id == null) return null;
                return Get(card.Id.Entry);
            }
            catch { return null; }
        }

        public static bool IsRegistered(string idOrEntry)
        {
            return Get(idOrEntry) != null;
        }

        /// <summary>Ids present in the assembly but missing here - the audit hook used by the tests.</summary>
        public static List<string> FindUnclassified(IEnumerable<string> ids)
        {
            Seed();
            var missing = new List<string>();
            if (ids == null) return missing;
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id)) continue;
                if (!IsRegistered(id)) missing.Add(id);
            }
            return missing;
        }

        /// <summary>
        /// THE playability whitelist: true only for the 7 cards sts2.dll actually lets you play
        /// out of a Status / Curse slot (BECKON, TOXIC, SLIMED, DEBRIS, FRANTIC_ESCAPE, ENTHRALLED,
        /// SPORE_MIND). Everything else in those two CardTypes is Unplayable by construction.
        /// </summary>
        public static bool IsPlayableStatusOrCurse(CardModel card)
        {
            StatusCardProfile p = Get(card);
            return p != null && p.Playable;
        }

        public static bool IsPlayableStatusOrCurseId(string idOrEntry)
        {
            StatusCardProfile p = Get(idOrEntry);
            return p != null && p.Playable;
        }

        /// <summary>
        /// Full gate used by TurnCoordinator.CheckIsPlayable for Status / Curse cards:
        /// known-playable id AND no `Unplayable` keyword AND a real (>= 0) canonical cost.
        /// Returns true for every non-Status/non-Curse card so the caller can use it unconditionally.
        /// </summary>
        public static bool PassesPlayabilityGate(CardModel card)
        {
            if (card == null) return false;
            CardType t;
            try { t = card.Type; } catch { return false; }
            if (t != CardType.Status && t != CardType.Curse) return true;
            StatusCardProfile p = Get(card);
            if (p == null || !p.Playable) return false;
            if (LearnedValueStore.CardHasUnplayable(card)) return false;
            try
            {
                if (card.EnergyCost != null)
                {
                    bool costsX = false;
                    try { costsX = card.EnergyCost.CostsX; } catch { }
                    if (!costsX && card.EnergyCost.Canonical < 0) return false;
                }
                else
                {
                    return false;
                }
            }
            catch { return false; }
            return true;
        }

        public static bool IsMandatoryPlayFirst(CardModel card)
        {
            StatusCardProfile p = Get(card);
            return p != null && p.MandatoryPlayFirst;
        }

        public static bool IsEtherealJunk(CardModel card)
        {
            StatusCardProfile p = Get(card);
            if (p == null) return false;
            return p.Ethereal;
        }

        public static bool HasTurnEndEffect(CardModel card)
        {
            StatusCardProfile p = Get(card);
            return p != null && (p.TurnEndHpLoss > 0 || p.TurnEndDamage > 0);
        }

        /// <summary>BECKON's 6 unblockable HP loss, reduced to 5 by Tungsten Rod (sts2 TungstenRod.ReduceHpLoss).</summary>
        public static int GetTurnEndHpLoss(CardModel card, Player actor)
        {
            StatusCardProfile p = Get(card);
            if (p == null || p.TurnEndHpLoss <= 0) return 0;
            int loss = p.TurnEndHpLoss;
            try
            {
                if (p.Id == "BECKON" && card != null && card.DynamicVars != null && card.DynamicVars.ContainsKey("HpLoss"))
                    loss = Math.Max(0, (int)card.DynamicVars["HpLoss"].BaseValue);
            }
            catch { }
            try
            {
                if (actor != null && LearnedValueStore.HasRelicExact(actor, "TUNGSTEN_ROD", "TungstenRod"))
                    loss = Math.Max(0, loss - 1);
            }
            catch { }
            return loss;
        }

        /// <summary>BURN / INFECTION / WITHER / TOXIC blockable end-of-turn damage, read live.</summary>
        public static int GetTurnEndBlockableDamage(CardModel card, Player actor)
        {
            StatusCardProfile p = Get(card);
            if (p == null || p.TurnEndDamage <= 0) return 0;
            int dmg = p.TurnEndDamage;
            try
            {
                if (card != null && card.DynamicVars != null && card.DynamicVars.ContainsKey("Damage"))
                    dmg = Math.Max(0, (int)card.DynamicVars["Damage"].BaseValue);
            }
            catch { }
            // Weak on the OWNER does not reduce self-inflicted status damage in sts2; Intangible does.
            try
            {
                if (actor != null && actor.Creature != null
                    && LearnedValueStore.GetPowerAmountExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower") > 0)
                {
                    dmg = Math.Min(dmg, 1);
                }
            }
            catch { }
            return dmg;
        }

        // =====================================================================================
        // Play-value scoring
        // =====================================================================================

        private static bool ExhaustSynergyActive(Player actor)
        {
            try
            {
                if (actor == null || actor.Creature == null) return false;
                if (LearnedValueStore.GetPowerAmount(actor.Creature, "FEEL_NO_PAIN") > 0) return true;
                if (LearnedValueStore.GetPowerAmount(actor.Creature, "DARK_EMBRACE") > 0) return true;
                if (LearnedValueStore.HasRelicExact(actor, "CHARONS_ASHES", "CharonsAshes")) return true;
                if (LearnedValueStore.HasRelicExact(actor, "FORGOTTEN_SOUL", "ForgottenSoul")) return true;
                if (LearnedValueStore.HasRelicExact(actor, "JOSS_PAPER", "JossPaper")) return true;
            }
            catch { }
            return false;
        }

        /// <summary>True when the team can end the fight this turn (so no end-of-turn status ever fires).</summary>
        public static bool IsFightOverThisTurn(CombatState cs, Player actor)
        {
            if (cs == null || cs.Enemies == null || actor == null) return false;
            try
            {
                int need = 0;
                int have = 0;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    if (LearnedValueStore.GetHardenedShellRemaining(e, null) >= 0
                        && LearnedValueStore.GetHardenedShellRemaining(e, null) < 900) return false;
                    need += e.CurrentHp + Math.Max(0, e.Block);
                }
                if (need <= 0) return false;
                have += LearnedValueStore.EstimatePlayableAttackDamage(actor, null, null);
                if (have < need)
                {
                    // Allies can contribute too.
                    if (cs.Players != null)
                    {
                        for (int i = 0; i < cs.Players.Count; i++)
                        {
                            Player pl = cs.Players[i];
                            if (pl == null || pl == actor) continue;
                            if (pl.Creature == null || !pl.Creature.IsAlive) continue;
                            have += LearnedValueStore.EstimatePlayableAttackDamage(pl, null, null);
                        }
                    }
                }
                return have >= need;
            }
            catch { return false; }
        }

        /// <summary>
        /// Tactical value of PLAYING a playable Status / Curse. Returns -1000 for anything the AI must
        /// never play, and a hard negative for "affordable but wrong right now" cases so that
        /// End-Turn / a real attack wins the beam comparison.
        /// </summary>
        public static double ScoreStatusCardPlay(CombatState cs, Player actor, CardModel card, Creature target, int energy)
        {
            StatusCardProfile p = Get(card);
            if (p == null || !p.Playable) return -1000.0;
            if (!PassesPlayabilityGate(card)) return -1000.0;

            int cost = 0;
            try { if (card.EnergyCost != null) cost = Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All)); }
            catch { cost = p.Cost > 0 ? p.Cost : 1; }

            bool lethalNow = IsFightOverThisTurn(cs, actor);
            int hp = (actor != null && actor.Creature != null) ? actor.Creature.CurrentHp : 50;
            int maxHp = (actor != null && actor.Creature != null) ? Math.Max(1, actor.Creature.MaxHp) : 50;
            double hpRatio = (double)hp / maxHp;
            double lowHpFactor = 1.0 - hpRatio;                 // 0 = full HP, 1 = near death
            bool exhaustSyn = ExhaustSynergyActive(actor);

            // ENTHRALLED: sts2 hard-locks the hand until it is played, so it is not optional.
            if (p.MandatoryPlayFirst)
            {
                if (cost > energy) return -120.0;
                return 350.0;
            }

            // FRANTIC_ESCAPE keeps its dedicated Sandpit handling in ScoreCombatCardPlay.
            if (p.Kind == StatusPayoffKind.PlayableSandpitPush) return 0.0;

            if (cost > energy) return -25.0;

            if (p.Kind == StatusPayoffKind.PlayableCleanseHpLoss)
            {
                if (lethalNow) return -40.0;
                // Prevents an unblockable 6 (5 w/ Tungsten Rod) HP loss for 1 Energy.
                double v = 40.0 + lowHpFactor * 25.0;
                int loss = GetTurnEndHpLoss(card, actor);
                v = Math.Max(34.0, Math.Min(65.0, v + (loss - 6) * 3.0));
                // Leaving it is free when we already have enough Block to soak the incoming attack,
                // but BECKON bypasses Block entirely, so the only real discount is a lethal race.
                return v;
            }

            if (p.Kind == StatusPayoffKind.PlayableCleanseDamage)
            {
                if (lethalNow) return -40.0;
                int prevention = GetTurnEndBlockableDamage(card, actor);   // TOXIC = 5
                double v = 28.0 + prevention * 2.4 + lowHpFactor * 14.0;
                if (exhaustSyn) v += 9.0;                                  // permanent Exhaust proc
                if (p.Kind == StatusPayoffKind.PlayableCleanseDamage && p.ExhaustsItself) v += 4.0;
                return Math.Max(20.0, Math.Min(58.0, v));
            }

            if (p.Kind == StatusPayoffKind.PlayableDrawAndCleanse)
            {
                // SLIMED: 1 Energy -> draw 1 + permanent Exhaust.
                if (lethalNow) return -40.0;
                double v = 14.0;
                if (energy >= 2 || exhaustSyn) v += 8.0;
                int handCount = 0;
                try
                {
                    if (actor != null && actor.PlayerCombatState != null && actor.PlayerCombatState.Hand != null
                        && actor.PlayerCombatState.Hand.Cards != null)
                        handCount = actor.PlayerCombatState.Hand.Cards.Count;
                }
                catch { }
                if (handCount >= 9) v -= 8.0;      // draw would be wasted by the 10-card cap
                return Math.Max(6.0, Math.Min(28.0, v));
            }

            if (p.Kind == StatusPayoffKind.PlayableCurseCleanse)
            {
                // SPORE_MIND: 1 Energy -> permanent Exhaust out of the deck.
                if (lethalNow) return -40.0;
                double v = 10.0 + (exhaustSyn ? 6.0 : 0.0);
                if (energy >= 3) v += 4.0;         // spare Energy: always worth thinning
                return Math.Max(8.0, Math.Min(20.0, v));
            }

            return -1000.0;
        }

        // =====================================================================================
        // Discard / Exhaust target priority (higher = better to throw away)
        // =====================================================================================

        /// <summary>
        /// Directive #5.171 Task 1C-2 ladder. Higher means "throw this away first".
        /// Order: POOR_SLEEP > BECKON > TOXIC > INFECTION/WITHER > BURN > SADNESS(no payoff)
        ///        > WOUND/SOOT/other non-Ethereal junk > basic STRIKE/DEFEND > DAZED/VOID/Ethereal
        ///        > ordinary playable card.
        /// </summary>
        public static double GetDiscardExhaustPriority(CardModel card, Player actor)
        {
            if (card == null) return -9999.0;
            string u = "";
            try { u = SilentCardClassifier.NormalizeCardIdToken(card.Id != null ? card.Id.Entry : ""); } catch { }
            if (u == "POOR_SLEEP") return 520.0;   // Retain + Unplayable: permanent hand clog

            StatusCardProfile p = Get(card);
            if (p != null)
            {
                if (p.Id == "BECKON") return 500.0;   // 6 unblockable HP loss
                if (p.Id == "TOXIC") return 470.0;    // 5 damage, and playing would cleanse it too
                if (p.Id == "INFECTION" || p.Id == "WITHER") return 450.0;   // 3 damage
                if (p.Id == "BURN") return 435.0;     // 2 damage
                if (p.Id == "SADNESS")
                {
                    // For the Fool this FEEDS Growth / BrightenUp / Sorrow->Joy, so keep it.
                    bool foolPayoff = false;
                    try
                    {
                        foolPayoff = FoolCombatTracker.IsFoolPlayer(actor)
                            && FoolCombatTracker.HasSorrowSynergyInHand(actor);
                    }
                    catch { }
                    return foolPayoff ? 120.0 : 425.0;
                }
                if (p.Ethereal) return 300.0;         // auto-exhausts at turn end: low value
                if (p.Unplayable) return 400.0;       // WOUND / SOOT / Amnesia-style clog
                // Playable statuses are NOT junk: clearing them by playing is cheaper than discarding
                // when the payoff (BECKON/TOXIC cleanse) is already modelled, so rank them low here.
                return 120.0;
            }

            CardType ct;
            try { ct = card.Type; } catch { ct = CardType.None; }
            if (ct == CardType.Curse || ct == CardType.Status)
            {
                bool ethereal = false;
                try { ethereal = LearnedValueStore.CardHasEthereal(card); } catch { }
                return ethereal ? 300.0 : 400.0;
            }
            if (u.StartsWith("STRIKE", StringComparison.Ordinal) || u.StartsWith("DEFEND", StringComparison.Ordinal))
                return 380.0;
            return 0.0;
        }

        /// <summary>True for the cards whose end-of-turn effect must be modelled in the beam.</summary>
        public static bool IsTurnEndThreat(CardModel card)
        {
            StatusCardProfile p = Get(card);
            if (p == null) return false;
            return p.TurnEndHpLoss > 0 || p.TurnEndDamage > 0;
        }

        /// <summary>One-line description used by the tests and the trace log.</summary>
        public static string Describe(CardModel card)
        {
            StatusCardProfile p = Get(card);
            if (p == null) return "unclassified";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} kind={1} playable={2} cost={3} hpLoss={4} dmg={5} ethereal={6} unplayable={7}",
                p.Id, p.Kind, p.Playable, p.Cost, p.TurnEndHpLoss, p.TurnEndDamage, p.Ethereal, p.Unplayable);
        }
    }
}
