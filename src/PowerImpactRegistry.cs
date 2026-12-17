using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>Directive #5.172 Task 3: calibrated multi-turn impact class of a `CardType.Power` card.</summary>
    public enum PowerImpactTier
    {
        Situational = 0,
        B = 1,
        A = 2,
        S = 3
    }

    public sealed class PowerImpactEntry
    {
        public string Id = "";
        public PowerImpactTier Tier = PowerImpactTier.Situational;
        /// <summary>Undiscounted value of having this Power up for the REST of the fight, per turn.</summary>
        public double BasePerTurnValue;
        /// <summary>Ethereal Powers are permanently lost if skipped this turn (EchoForm / VoidForm / ...).</summary>
        public bool Ethereal;
        /// <summary>Survival Powers stay worth playing even at critical HP (WraithForm / Buffer / ...).</summary>
        public bool DefensiveSurvival;
        public string Note = "";
    }

    /// <summary>
    /// Directive #5.172 Task 3.1 — registry of EVERY `CardType.Power` card in the installed
    /// `sts2.dll` (134 entries instantiated by reflection, 133 real + `MOCK_POWER_CARD`).
    ///
    /// Why this exists: blocking 12 incoming damage is worth `12 * (2.15 + 2.65) = 57.6` in
    /// `EvaluateTerminalBeamScore`, while installing a fight-winning Power only contributed
    /// `32 * 0.15 = 4.8`. The AI therefore never tanked a single hit to land SERPENT_FORM /
    /// ECHO_FORM / DEMON_FORM. This registry gives each Power a calibrated per-turn value, and
    /// `EvaluatePowerInvestment` folds in the deck/enemy synergy that decides whether the Power is
    /// actually worth anything on THIS board.
    /// </summary>
    public static class PowerImpactRegistry
    {
        public static readonly Dictionary<string, PowerImpactEntry> Entries =
            new Dictionary<string, PowerImpactEntry>(StringComparer.OrdinalIgnoreCase);

        static PowerImpactRegistry()
        {
            // =================================================================================
            // Tier S — fight transformers. High recurring value; worth real HP when the fight is
            // long enough and the actor is not about to die.
            // =================================================================================
            Add("ECHO_FORM", PowerImpactTier.S, 74.0, true, false, "First card each turn resolves twice.");
            Add("DEMON_FORM", PowerImpactTier.S, 70.0, false, false, "+2 Strength every turn, permanent ramp.");
            Add("CORRUPTION", PowerImpactTier.S, 68.0, false, false, "Skills cost 0 and exhaust: infinite block loops.");
            Add("SERPENT_FORM", PowerImpactTier.S, 72.0, false, false, "4 (6) damage on EVERY card played.");
            Add("WRAITH_FORM", PowerImpactTier.S, 58.0, false, true, "Intangible: total damage immunity for 2-3 turns.");
            Add("VOID_FORM", PowerImpactTier.S, 62.0, true, false, "Energy refills every card played.");
            Add("REAPER_FORM", PowerImpactTier.S, 60.0, false, false, "Scaling drain engine.");
            Add("MYTHIC_FORM", PowerImpactTier.S, 64.0, false, false, "Every card is upgraded: global multiplier.");
            Add("BARRICADE", PowerImpactTier.S, 56.0, false, true, "Block never expires: infinite defence scaling.");
            Add("AFTERIMAGE", PowerImpactTier.S, 54.0, false, true, "Block on EVERY card played.");
            Add("FOOTWORK", PowerImpactTier.S, 48.0, false, true, "+2 (3) Dexterity = permanent Block ramp.");
            Add("WELL_LAID_PLANS", PowerImpactTier.S, 58.0, false, false, "Retains the ENTIRE hand (Runic Pyramid).");
            Add("BIASED_COGNITION", PowerImpactTier.S, 56.0, false, false, "+4 Focus now, decays 1/turn.");
            Add("DEFRAGMENT", PowerImpactTier.S, 46.0, false, false, "+1 (2) Focus: every orb scales.");
            Add("CREATIVE_AI", PowerImpactTier.S, 44.0, false, false, "Free Power every turn.");
            Add("FEEL_NO_PAIN", PowerImpactTier.S, 46.0, false, true, "Block per Exhaust card.");
            Add("DARK_EMBRACE", PowerImpactTier.S, 44.0, false, false, "Draw per Exhaust card.");
            Add("ACCURACY", PowerImpactTier.S, 50.0, false, false, "+4 (6) Shiv damage, every Shiv.");
            Add("FAN_OF_KNIVES", PowerImpactTier.S, 52.0, false, false, "Shivs hit ALL enemies + 4 Shivs now.");
            Add("PHANTOM_BLADES", PowerImpactTier.S, 54.0, false, false, "+8 (11) on the first Shiv each turn.");
            Add("ACCELERANT", PowerImpactTier.S, 46.0, false, false, "Poison ticks an extra time.");
            Add("NOXIOUS_FUMES", PowerImpactTier.S, 48.0, false, false, "Poison to ALL enemies every turn.");
            Add("ENVENOM", PowerImpactTier.S, 44.0, false, false, "Every unblocked hit applies Poison.");
            Add("NECRO_MASTERY", PowerImpactTier.S, 46.0, false, false, "Osty scaling engine.");
            Add("DEMESNE", PowerImpactTier.S, 50.0, true, false, "+1 Energy and +1 card every turn.");
            Add("GENESIS", PowerImpactTier.S, 46.0, false, false, "Star engine: free resources every turn.");
            Add("PYRE", PowerImpactTier.S, 44.0, false, false, "Card-play payoff engine.");
            Add("HONING", PowerImpactTier.S, 44.0, false, false, "Permanent weapon scaling.");
            Add("QUIVER", PowerImpactTier.S, 40.0, false, false, "Archery scaling engine.");
            Add("LOST_LUTE", PowerImpactTier.S, 46.0, false, false, "Melody engine: recurring value.");
            Add("THE_SEALED_THRONE", PowerImpactTier.S, 44.0, false, false, "+1 Star on EVERY card played.");
            Add("MONARCHS_GAZE", PowerImpactTier.S, 42.0, false, false, "Strength scaling engine.");
            Add("SWORD_SAGE", PowerImpactTier.S, 44.0, false, false, "Sovereign Blade scaling.");
            Add("FURNACE", PowerImpactTier.S, 42.0, false, false, "Forge every turn.");
            Add("UNMOVABLE", PowerImpactTier.S, 42.0, false, true, "Block retention / damage reduction engine.");
            Add("TRASH_TO_TREASURE", PowerImpactTier.S, 44.0, false, false, "Turns junk into value every turn.");
            Add("BUFFER", PowerImpactTier.S, 40.0, false, true, "Negates the next N HP losses.");

            // =================================================================================
            // Tier A — strong, archetype-defining but narrower than S.
            // =================================================================================
            Add("ABRASIVE", PowerImpactTier.A, 24.0, false, true, "Thorns + Dexterity Sly engine.");
            Add("AGGRESSION", PowerImpactTier.A, 20.0, false, false, "Attack tutoring / cost reduction.");
            Add("ARSENAL", PowerImpactTier.A, 22.0, false, false, "Recurring card generation.");
            Add("AUTOMATION", PowerImpactTier.A, 18.0, false, false, "Free card each turn.");
            Add("BEACON_OF_HOPE", PowerImpactTier.A, 18.0, false, false, "Ally support power (needs a teammate).");
            Add("BLACK_HOLE", PowerImpactTier.A, 20.0, false, false, "Orb / void payoff engine.");
            Add("BULK_UP", PowerImpactTier.A, 20.0, false, false, "Strength ramp.");
            Add("CACOPHONY", PowerImpactTier.A, 22.0, false, false, "Melody / free-card engine.");
            Add("CALAMITY", PowerImpactTier.A, 20.0, false, false, "High-cost payoff engine.");
            Add("CALCIFY", PowerImpactTier.A, 20.0, false, false, "Osty damage bonus ramp.");
            Add("CALL_OF_THE_VOID", PowerImpactTier.A, 18.0, false, false, "Void / orb payoff.");
            Add("CALTROPS", PowerImpactTier.A, 22.0, false, true, "Thorns vs multi-hit enemies.");
            Add("CAPACITOR", PowerImpactTier.A, 18.0, false, false, "+2 orb slots (needs orb cards).");
            Add("CHILD_OF_THE_STARS", PowerImpactTier.A, 20.0, false, true, "Block per Star spent.");
            Add("COMPOST", PowerImpactTier.A, 16.0, false, false, "Exhaust-to-value engine.");
            Add("CONSUMING_SHADOW", PowerImpactTier.A, 20.0, false, false, "Shadow / scaling engine.");
            Add("COOLANT", PowerImpactTier.A, 18.0, false, true, "Frost / Block engine.");
            Add("COUNTDOWN", PowerImpactTier.A, 18.0, false, false, "Delayed burst payoff.");
            Add("COVERING_FIRE", PowerImpactTier.A, 18.0, false, false, "Ally / covering damage engine.");
            Add("CRIMSON_MANTLE", PowerImpactTier.A, 18.0, false, true, "Defensive scaling.");
            Add("CRUELTY", PowerImpactTier.A, 20.0, false, false, "Vulnerable / damage amplification.");
            Add("DANSE_MACABRE", PowerImpactTier.A, 18.0, false, false, "Damage-on-play engine.");
            Add("DEVOUR_LIFE", PowerImpactTier.A, 22.0, false, false, "Lifesteal / sustain engine.");
            Add("ECSTASY", PowerImpactTier.A, 16.0, false, false, "Tempo burst engine.");
            Add("ENCORE", PowerImpactTier.B, 10.0, false, false, "Replay / card budget engine.");
            Add("ENNUI", PowerImpactTier.A, 14.0, false, false, "Slow / stall engine.");
            Add("ENTROPY", PowerImpactTier.A, 14.0, false, false, "Randomised value engine.");
            Add("ETERNAL_ARMOR", PowerImpactTier.A, 22.0, false, true, "Permanent armour.");
            Add("EXPLOSIVE_ARROWS", PowerImpactTier.A, 22.0, false, false, "AoE on every arrow.");
            Add("FASTEN", PowerImpactTier.A, 16.0, false, true, "Block scaling.");
            Add("FERAL", PowerImpactTier.A, 20.0, false, false, "Attack scaling engine.");
            Add("FORBIDDEN_GRIMOIRE", PowerImpactTier.A, 18.0, false, false, "Extra card / power engine.");
            Add("FRIENDSHIP", PowerImpactTier.A, 14.0, false, false, "Ally support engine.");
            Add("HAILSTORM", PowerImpactTier.A, 20.0, false, false, "Frost damage engine.");
            Add("HAMMER_TIME", PowerImpactTier.A, 18.0, false, false, "Heavy-hit payoff.");
            Add("HAUNT", PowerImpactTier.A, 16.0, false, false, "Debuff engine.");
            Add("HELLO_WORLD", PowerImpactTier.A, 20.0, false, false, "Free common card every turn.");
            Add("HELLRAISER", PowerImpactTier.A, 22.0, false, false, "Attack tutoring.");
            Add("HIDDEN_ROOTS", PowerImpactTier.A, 18.0, false, true, "Block / root engine.");
            Add("INFERNO", PowerImpactTier.A, 18.0, false, false, "Self-damage payoff.");
            Add("INFINITE_BLADES", PowerImpactTier.A, 24.0, false, false, "A free Shiv every turn.");
            Add("INFLAME", PowerImpactTier.A, 20.0, false, false, "+2 (3) Strength permanently.");
            Add("ITERATION", PowerImpactTier.A, 16.0, false, false, "Draw engine.");
            Add("JUGGERNAUT", PowerImpactTier.A, 24.0, false, false, "6 (8) damage per Block gain.");
            Add("JUGGLING", PowerImpactTier.A, 16.0, false, false, "Hand / draw engine.");
            Add("KI_VERSE", PowerImpactTier.A, 18.0, false, false, "Double-plays Wah/Cho melody cards.");
            Add("LETHALITY", PowerImpactTier.A, 20.0, true, false, "Ethereal damage amplifier.");
            Add("LOOP", PowerImpactTier.A, 18.0, false, false, "Extra orb passive each turn.");
            Add("MACHINE_LEARNING", PowerImpactTier.A, 18.0, false, false, "+1 card every turn.");
            Add("MASTER_PLANNER", PowerImpactTier.A, 24.0, false, false, "Skills are free / repeated.");
            Add("MAYHEM", PowerImpactTier.A, 20.0, false, false, "Auto-plays the top card every turn.");
            Add("MOTIF", PowerImpactTier.A, 16.0, false, false, "Pattern payoff engine.");
            Add("NEUTRON_AEGIS", PowerImpactTier.A, 20.0, false, true, "Defensive scaling.");
            Add("NOSTALGIA", PowerImpactTier.A, 16.0, false, false, "Repeat / echo engine.");
            Add("ONE_FOR_ALL", PowerImpactTier.A, 16.0, false, false, "Ally buff.");
            Add("ORBIT", PowerImpactTier.A, 16.0, false, false, "Star-to-Energy conversion.");
            Add("PAGESTORM", PowerImpactTier.A, 16.0, false, false, "Draw engine.");
            Add("PALE_BLUE_DOT", PowerImpactTier.A, 16.0, false, false, "Orb / draw engine.");
            Add("PANACHE", PowerImpactTier.A, 26.0, false, false, "10 (14) AoE every 5th card.");
            Add("PARRY", PowerImpactTier.A, 18.0, false, true, "Block on Attack plays.");
            Add("PILLAR_OF_CREATION", PowerImpactTier.A, 18.0, false, false, "Creation engine.");
            Add("PREP_TIME", PowerImpactTier.A, 18.0, false, true, "Pre-combat Block ramp.");
            Add("PROWESS", PowerImpactTier.A, 18.0, false, false, "Stat ramp.");
            Add("ROLLING_BOULDER", PowerImpactTier.A, 20.0, false, false, "Scaling AoE engine.");
            Add("ROYALTIES", PowerImpactTier.A, 18.0, false, false, "Star income engine.");
            Add("SEEKING_EDGE", PowerImpactTier.A, 20.0, false, false, "Forge / Blade payoff.");
            Add("SENTRY_MODE", PowerImpactTier.A, 20.0, false, true, "Defensive payoff engine.");
            Add("SERRATED_ARROWS", PowerImpactTier.A, 18.0, false, false, "Arrow payoff.");
            Add("SHROUD", PowerImpactTier.A, 18.0, false, true, "Block / shroud engine.");
            Add("SIMPLETON", PowerImpactTier.A, 14.0, false, false, "Simplification payoff.");
            Add("SLEIGHT_OF_FLESH", PowerImpactTier.A, 20.0, false, false, "HP-for-value engine.");
            Add("SMOKESTACK", PowerImpactTier.A, 18.0, false, false, "Exhaust-to-damage engine.");
            Add("SNEAKY", PowerImpactTier.A, 22.0, false, false, "Sly damage amplifier.");
            Add("SONG_PATH", PowerImpactTier.A, 16.0, false, false, "Melody engine.");
            Add("SPECTRUM_SHIFT", PowerImpactTier.A, 16.0, false, false, "Orb / element shift engine.");
            Add("SPEEDSTER", PowerImpactTier.A, 22.0, false, false, "Draw-to-damage engine.");
            Add("SPINNER", PowerImpactTier.A, 16.0, false, false, "Spinner payoff.");
            Add("SPIRIT_OF_ASH", PowerImpactTier.A, 18.0, false, false, "Exhaust payoff.");
            Add("STAMPEDE", PowerImpactTier.A, 18.0, false, false, "Auto-attack engine.");
            Add("STONE_ARMOR", PowerImpactTier.A, 18.0, false, true, "Plated armour ramp.");
            Add("STORM", PowerImpactTier.A, 20.0, false, false, "Lightning per Power played.");
            Add("STRATAGEM", PowerImpactTier.A, 16.0, false, false, "Tutor engine.");
            Add("TANK", PowerImpactTier.A, 18.0, false, true, "Ally-protection engine (needs a teammate).");
            Add("THUNDER", PowerImpactTier.A, 18.0, false, false, "Lightning payoff.");
            Add("TOOLS_OF_THE_TRADE", PowerImpactTier.A, 24.0, false, false, "Draw + discard every turn.");
            Add("TRACKING", PowerImpactTier.A, 26.0, false, false, "+50% Attack damage vs Weak enemies.");
            Add("TUNE", PowerImpactTier.A, 16.0, false, false, "Tuning engine.");
            Add("TYRANNY", PowerImpactTier.A, 20.0, false, false, "Damage amplification engine.");
            Add("VICIOUS", PowerImpactTier.A, 16.0, false, false, "Draw on self-damage.");
            Add("VIOLENT_CHORD", PowerImpactTier.A, 16.0, false, false, "Melody payoff.");

            // =================================================================================
            // Tier B — situational but real; worth playing when the board supports it.
            // =================================================================================
            Add("ALL_IS_WELL", PowerImpactTier.B, 10.0, false, true, "Block / heal payoff.");
            Add("SUBROUTINE", PowerImpactTier.A, 18.0, false, false, "Energy per Power played.");            Add("ARCHERY", PowerImpactTier.B, 12.0, false, false, "Arrow scaling.");
            Add("LULLABY", PowerImpactTier.B, 8.0, false, false, "Sleep / stall.");
            Add("NEUROSURGE", PowerImpactTier.B, 8.0, false, false, "Card-quality payoff.");
            Add("RUPTURE", PowerImpactTier.B, 10.0, false, false, "Strength from self-damage.");
            Add("SOULBOUND", PowerImpactTier.B, 8.0, false, false, "Ally link.");
            Add("YAH", PowerImpactTier.B, 8.0, false, false, "Melody payoff.");

            // =================================================================================
            // Situational — deliberately tiny so the beam never trades HP for them.
            // =================================================================================
            Add("MOCK_POWER_CARD", PowerImpactTier.Situational, 1.0, false, false, "Mock / unreachable card.");
        }

        private static void Add(string id, PowerImpactTier tier, double perTurn, bool ethereal, bool defensive, string note)
        {
            Entries[id] = new PowerImpactEntry
            {
                Id = id,
                Tier = tier,
                BasePerTurnValue = perTurn,
                Ethereal = ethereal,
                DefensiveSurvival = defensive,
                Note = note
            };
        }

        public static int Count { get { return Entries.Count; } }

        public static PowerImpactEntry Get(string cardId)
        {
            string u = SilentCardClassifier.NormalizeCardIdToken(cardId);
            PowerImpactEntry e;
            if (!string.IsNullOrEmpty(u) && Entries.TryGetValue(u, out e)) return e;
            return null;
        }

        public static PowerImpactEntry Get(CardModel card)
        {
            if (card == null || card.Id == null) return null;
            return Get(card.Id.Entry);
        }

        public static bool IsRegistered(string cardId)
        {
            return Get(cardId) != null;
        }

        /// <summary>Audit hook: any `CardType.Power` id the registry does not know about.</summary>
        public static List<string> FindUnclassified(IEnumerable<string> powerCardIds)
        {
            var missing = new List<string>();
            if (powerCardIds == null) return missing;
            foreach (string id in powerCardIds)
            {
                if (!IsRegistered(id)) missing.Add(SilentCardClassifier.NormalizeCardIdToken(id));
            }
            return missing;
        }

        /// <summary>
        /// Directive #5.172 Task 3.1: synergy-aware value of installing <paramref name="card"/>.
        /// The base per-turn value is scaled by whether the CURRENT board/deck can actually cash the
        /// Power in (Shiv count for Accuracy/FanOfKnives, Exhaust count for FeelNoPain/DarkEmbrace,
        /// orb count for BiasedCognition/Defragment, Poison for Accelerant/NoxiousFumes, enemy count
        /// for ElectroDynamics-style AoE engines, a living teammate for Tank/BeaconOfHope).
        /// </summary>
        public static double EvaluatePowerInvestment(CombatState cs, Player actor, CardModel card, LearnedValueStore.SimCombatOverlay sim)
        {
            PowerImpactEntry e = Get(card);
            if (e == null) return 8.0;   // unknown Power: small positive so it is never -infinity
            double v = e.BasePerTurnValue;
            if (v <= 0.0) return 0.0;
            double syn = EvaluateSynergy(cs, actor, card, sim, e);
            return v * syn;
        }

        private static double EvaluateSynergy(CombatState cs, Player actor, CardModel card, LearnedValueStore.SimCombatOverlay sim, PowerImpactEntry e)
        {
            string id = e.Id;
            double mul = 1.0;
            int aliveEnemies = LearnedValueStore.CountAliveEnemies(cs);
            Creature actorC = actor != null ? actor.Creature : null;

            // ---- Shiv archetype -------------------------------------------------------------
            if (id == "ACCURACY" || id == "FAN_OF_KNIVES" || id == "INFINITE_BLADES" || id == "PHANTOM_BLADES")
            {
                int shivs = LearnedValueStore.CountHandShivs(actor, null) + (sim != null ? sim.SimShivsCreatedThisTurn : 0);
                bool shivDeck = LearnedValueStore.DeckHasShivGenerator(actor);
                mul *= shivDeck ? 1.25 : 0.35;
                if (shivs > 0) mul *= 1.15;
            }
            // ---- Exhaust archetype ---------------------------------------------------------
            if (id == "FEEL_NO_PAIN" || id == "DARK_EMBRACE" || id == "SMOKESTACK" || id == "SPIRIT_OF_ASH" || id == "COMPOST")
            {
                int exhaustCards = LearnedValueStore.CountDeckCardsWithExhaust(actor);
                mul *= (0.35 + Math.Min(1.0, exhaustCards / 6.0) * 1.1);
            }
            // ---- Poison archetype ----------------------------------------------------------
            if (id == "ACCELERANT" || id == "NOXIOUS_FUMES" || id == "ENVENOM")
            {
                int poisonCards = LearnedValueStore.CountDeckPoisonCards(actor);
                mul *= (0.45 + Math.Min(1.0, poisonCards / 5.0) * 1.05);
            }
            // ---- Orb / Focus ---------------------------------------------------------------
            if (id == "BIASED_COGNITION" || id == "DEFRAGMENT" || id == "CAPACITOR" || id == "LOOP" || id == "COOLANT" || id == "HAILSTORM" || id == "STORM" || id == "THUNDER")
            {
                int orbCards = LearnedValueStore.CountDeckOrbCards(actor);
                mul *= (0.30 + Math.Min(1.0, orbCards / 6.0) * 1.20);
                if (id == "BIASED_COGNITION" && actorC != null
                    && LearnedValueStore.GetPowerAmountExact(actorC, "ARTIFACT_POWER", "ArtifactPower") > 0)
                {
                    mul *= 1.25;   // Artifact eats the Focus decay
                }
                if (id == "BIASED_COGNITION") mul *= 0.85;  // short horizon penalty folded in
            }
            // ---- AoE / multi-enemy scaling -------------------------------------------------
            if (id == "JUGGERNAUT" || id == "PANACHE" || id == "CALTROPS" || id == "ROLLING_BOULDER")
            {
                if (aliveEnemies >= 2) mul *= (1.0 + 0.18 * Math.Min(3, aliveEnemies - 1));
            }
            // ---- Ally support --------------------------------------------------------------
            if (id == "TANK" || id == "BEACON_OF_HOPE" || id == "ONE_FOR_ALL" || id == "FRIENDSHIP" || id == "SOULBOUND" || id == "COVERING_FIRE")
            {
                Player mate = LearnedValueStore.FindTeammatePlayer(cs, actor);
                bool mateAlive = mate != null && mate.Creature != null && mate.Creature.IsAlive && mate.Creature.CurrentHp > 0;
                mul *= mateAlive ? 1.20 : 0.20;
            }
            // ---- Strength / Attack-scaling decks -------------------------------------------
            if (id == "DEMON_FORM" || id == "INFLAME" || id == "BULK_UP" || id == "MONARCHS_GAZE" || id == "FERAL")
            {
                double strSynergy = LearnedValueStore.ComputeTeammateStrengthSynergy(actor);
                mul *= (0.75 + Math.Min(1.0, strSynergy / 8.0) * 0.55);
            }
            // ---- A short fight makes almost every engine worthless -------------------------
            int totalEnemyHp = LearnedValueStore.SumAliveEnemyEffectiveHp(cs, sim);
            if (totalEnemyHp > 0 && totalEnemyHp <= 18) mul *= 0.25;
            return Math.Max(0.0, mul);
        }

        /// <summary>
        /// Directive #5.172 Task 3 (last paragraph): greedy `ScoreCombatCardPlay` fallback must price
        /// Tier-S / Tier-A Powers the same way the beam does — but only when it is SAFE to spend the
        /// Energy (never when the incoming damage is lethal or the actor is already critical).
        /// </summary>
        public static double ScoreCombatPowerPlay(CombatState cs, Player actor, CardModel card, int unblockedDamage, double hpRatio)
        {
            PowerImpactEntry e = Get(card);
            if (e == null) return 0.0;
            double baseVal = e.BasePerTurnValue;
            if (baseVal <= 0.0) return 0.0;
            double syn = EvaluateSynergy(cs, actor, card, null, e);
            double v = baseVal * syn;
            // Compress into a single-card bonus: a Power is one play, not the whole fight.
            double bonus = Math.Min(64.0, v * 0.55);
            bool lethalIncoming = actor != null && actor.Creature != null && unblockedDamage >= actor.Creature.CurrentHp;
            if (lethalIncoming) return bonus * 0.05;
            if (hpRatio < 0.28 && !e.DefensiveSurvival) bonus *= 0.35;
            if (e.Ethereal) bonus *= 1.25;
            if (e.Tier == PowerImpactTier.S) bonus += 10.0;
            else if (e.Tier == PowerImpactTier.A) bonus += 4.0;
            return bonus;
        }
    }
}
