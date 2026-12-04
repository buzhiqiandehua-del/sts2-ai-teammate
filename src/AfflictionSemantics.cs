// Directive #5.174 Task 2 - full semantic model for EVERY AfflictionModel in sts2.dll.
//
// Reflection audit (tests/probe_5_174.cs / probe_5_174b.cs):
//   concrete AfflictionModel subclasses = 10
//     Bound, Entangled, Galvanized, Hexed, Ringing, Smog, Tainted        <- 7 real
//     MockNoUnplayableAffliction, MockSelfDamageAffliction, MockUselessAffliction  <- 3 test mocks
//   => unclassified == 0 once the Mocks.* namespace is excluded.
//
// Every rule below is taken from sts2.dll IL, not from documentation:
//
//  Bound      ChainsOfBindingPower.BeforeCardPlayed: if (card.Affliction is Bound) internalData
//             .boundCardPlayed = 1.  ChainsOfBindingPower.ShouldPlay: a Bound card is playable only
//             while boundCardPlayed == 0  => at most ONE Bound card per turn.
//  Entangled  TangledPower.TryModifyEnergyCostInCombat: if (card.Affliction is Entangled &&
//             card.Owner == power.Owner) modifiedCost = originalCost + power.Amount
//             => additive energy surcharge, equal to the affliction Amount.
//  Galvanized GalvanicPower.AfterCardPlayed: if (playedCard.Affliction is Galvanized)
//             CreatureCmd.Damage(HookPlayerChoiceContext, ownerCreature, power.Amount,
//                                ValueProp = 12 /* Move|SkipHurtAnim: BLOCKABLE self damage */)
//  Hexed      HexPower.TryModifyKeywordsInCombat: adds CardKeyword.Ethereal (== 2) to the card.
//  Ringing    RingingPower.ShouldPlay: any Ringing card is unplayable once a Ringing card was
//             already played this turn => 1 card per turn.
//  Smog       SmoggyPower.AfterCardPlayed / AfterCardEnteredCombat: after ANY Skill was played this
//             turn, every other Skill gets the Smog affliction => 1 Skill per turn.
//  Tainted    VitalSparkPower.AfterCardPlayed: playing a Tainted card applies power.Amount of
//             VitalSpark; TaintedPower.ModifyDamageAdditive: for every POWERED ATTACK hit on the
//             owner, damage += TaintedPower.Amount  => extraIncoming = amount * poweredHits.
//
// The registry is pure data + pure math so the search tree, the greedy scorer and the unit tests
// all share one implementation.

using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Powers;

namespace AiTeammate
{
    public enum AfflictionKind
    {
        None = 0,
        Bound = 1,
        Entangled = 2,
        Galvanized = 3,
        Hexed = 4,
        Ringing = 5,
        Smog = 6,
        Tainted = 7
    }

    public class AfflictionProfile
    {
        public string Id;
        public string TypeName;
        public string DisplayName;
        public AfflictionKind Kind;
        /// <summary>The sts2 power that drives this affliction ("" when the rule lives in the affliction).</summary>
        public string BackingPower;
        /// <summary>Only 1 card carrying this affliction may be played per turn.</summary>
        public bool OnePerTurn;
        /// <summary>Adds `Amount` to the card's energy cost.</summary>
        public bool AddsEnergyCost;
        /// <summary>Playing the card damages its own owner for `Amount` (blockable).</summary>
        public bool SelfDamageOnPlay;
        /// <summary>The card permanently gains Ethereal while afflicted.</summary>
        public bool GrantsEthereal;
        /// <summary>Skill cards become unplayable once another Skill was played this turn.</summary>
        public bool BlocksLaterSkills;
        /// <summary>Playing the card stacks `Amount` of damage-taken amplification for this turn.</summary>
        public bool AmplifiesIncomingDamage;
        public string Rule;

        public AfflictionProfile(string id, string typeName, string display, AfflictionKind kind, string power, string rule)
        {
            Id = id;
            TypeName = typeName;
            DisplayName = display;
            Kind = kind;
            BackingPower = power == null ? "" : power;
            Rule = rule;
        }
    }

    /// <summary>
    /// What already happened this turn, per player. The game itself answers the "first card" question
    /// from `CombatManager.Instance.History.CardPlaysStarted`, so we read the exact same source
    /// instead of keeping a fragile shadow counter.
    /// </summary>
    public class AfflictionTurnState
    {
        public int CardsPlayedThisTurn;
        public int SkillsPlayedThisTurn;
        public int AttacksPlayedThisTurn;
        public int BoundCardsPlayedThisTurn;
        public int RingingCardsPlayedThisTurn;

        public static AfflictionTurnState Empty()
        {
            return new AfflictionTurnState();
        }

        /// <summary>Reads the live combat history for `player`. Never throws; returns Empty on any failure.</summary>
        public static AfflictionTurnState ForPlayer(Player player)
        {
            AfflictionTurnState cached;
            if (AfflictionSemanticRegistry.TryGetCachedTurnState(player, out cached)) return cached;

            AfflictionTurnState st = Empty();
            try
            {
                if (player != null && player.Creature != null && player.Creature.CombatState != null)
                {
                    ICombatState cs = player.Creature.CombatState;
                    // Bound is also mirrored in the power's internal data; trust history first.
                    var cm = CombatManager.Instance;
                    if (cm != null && cm.History != null)
                    {
                        foreach (object entryObj in cm.History.CardPlaysStarted)
                        {
                            if (entryObj == null) continue;
                            MegaCrit.Sts2.Core.Combat.History.Entries.CardPlayStartedEntry e =
                                entryObj as MegaCrit.Sts2.Core.Combat.History.Entries.CardPlayStartedEntry;
                            if (e == null) continue;
                            // CardPlay.Player / .Card carry a CLS-incompatible modifier, so read the
                            // entry Actor (same Creature) and reflect the Card once per entry.
                            if (e.Actor == null || player.Creature == null || e.Actor != player.Creature) continue;
                            if (!e.HappenedThisTurn(cs)) continue;
                            CardModel c = AfflictionSemanticRegistry.GetPlayedCard(e);
                            if (c == null) continue;
                            st.CardsPlayedThisTurn++;
                            if (c.Type == CardType.Skill) st.SkillsPlayedThisTurn++;
                            else if (c.Type == CardType.Attack) st.AttacksPlayedThisTurn++;
                            if (c.Affliction is Bound) st.BoundCardsPlayedThisTurn++;
                            if (c.Affliction is Ringing) st.RingingCardsPlayedThisTurn++;
                        }
                    }
                }
            }
            catch { }
            AfflictionSemanticRegistry.StoreCachedTurnState(player, st);
            return st;
        }

        public bool PlayedAnyCard { get { return CardsPlayedThisTurn > 0; } }
        public bool PlayedAnySkill { get { return SkillsPlayedThisTurn > 0; } }

        /// <summary>
        /// Adds the cards already played inside a BEAM sequence on top of the live history. This
        /// never mutates the cached live state (the same cache is reused for all sibling branches).
        /// </summary>
        public AfflictionTurnState WithSim(int simCards, int simSkills, int simBound, int simRinging)
        {
            AfflictionTurnState s = new AfflictionTurnState();
            s.CardsPlayedThisTurn = CardsPlayedThisTurn + Math.Max(0, simCards);
            s.SkillsPlayedThisTurn = SkillsPlayedThisTurn + Math.Max(0, simSkills);
            s.AttacksPlayedThisTurn = AttacksPlayedThisTurn;
            s.BoundCardsPlayedThisTurn = BoundCardsPlayedThisTurn + Math.Max(0, simBound);
            s.RingingCardsPlayedThisTurn = RingingCardsPlayedThisTurn + Math.Max(0, simRinging);
            return s;
        }
    }

    /// <summary>Everything the affliction math needs about the current board, all pure inputs.</summary>
    public class AfflictionPlayContext
    {
        public double SelfHpRatio = 1.0;
        public int SelfHp = 1;
        public int SelfBlock;
        /// <summary>Telegraphed enemy damage this turn (before our block).</summary>
        public int IncomingDamage;
        /// <summary>Number of POWERED ATTACK hits telegraphed this turn (multi-hit aware).</summary>
        public int PoweredAttackHits;
        /// <summary>Current TaintedPower stack count on the owner.</summary>
        public int ExistingTaintedStacks;
        public bool LethalAvailable;
        /// <summary>0..1 - how core this card is to the deck's plan.</summary>
        public double CardValue;

        public static AfflictionPlayContext Neutral()
        {
            return new AfflictionPlayContext();
        }
    }

    public static class AfflictionSemanticRegistry
    {
        public const int ExpectedCount = 7;

        private static readonly Dictionary<string, AfflictionProfile> ById =
            new Dictionary<string, AfflictionProfile>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, AfflictionProfile> ByType =
            new Dictionary<string, AfflictionProfile>(StringComparer.OrdinalIgnoreCase);

        // --- turn-state cache: the greedy scorer calls CheckIsPlayable thousands of times per frame.
        private static ulong _cacheNetId;
        private static int _cacheTurn;
        private static DateTime _cacheAtUtc = DateTime.MinValue;
        private static AfflictionTurnState _cacheState;
        private const double CacheTtlMs = 30.0;

        public static int Count { get { return ById.Count; } }

        static AfflictionSemanticRegistry()
        {
            Build();
        }

        private static void Build()
        {
            Add(new AfflictionProfile("BOUND", "Bound", "Bound (Chains)", AfflictionKind.Bound,
                "ChainsOfBindingPower", "Only ONE Bound-afflicted card may be played per turn."));
            Add(new AfflictionProfile("ENTANGLED", "Entangled", "Entangled", AfflictionKind.Entangled,
                "TangledPower", "Energy cost +Amount (TangledPower.TryModifyEnergyCostInCombat)."));
            Add(new AfflictionProfile("GALVANIZED", "Galvanized", "Galvanized", AfflictionKind.Galvanized,
                "GalvanicPower", "Playing it damages its owner for Amount (blockable self damage)."));
            Add(new AfflictionProfile("HEXED", "Hexed", "Hexed", AfflictionKind.Hexed,
                "HexPower", "Card gains Ethereal; unplayed copies are consumed at end of turn."));
            Add(new AfflictionProfile("RINGING", "Ringing", "Ringing", AfflictionKind.Ringing,
                "RingingPower", "Only ONE card may be played this turn."));
            Add(new AfflictionProfile("SMOG", "Smog", "Smog", AfflictionKind.Smog,
                "SmoggyPower", "After the first Skill, other Skills are unplayable this turn."));
            Add(new AfflictionProfile("TAINTED", "Tainted", "Tainted", AfflictionKind.Tainted,
                "VitalSparkPower/TaintedPower", "Playing it stacks +Amount damage on every powered enemy attack hit."));

            // flag wiring
            ById["BOUND"].OnePerTurn = true;
            ById["ENTANGLED"].AddsEnergyCost = true;
            ById["GALVANIZED"].SelfDamageOnPlay = true;
            ById["HEXED"].GrantsEthereal = true;
            ById["RINGING"].OnePerTurn = true;
            ById["SMOG"].BlocksLaterSkills = true;
            ById["TAINTED"].AmplifiesIncomingDamage = true;
        }

        private static void Add(AfflictionProfile p)
        {
            ById[p.Id] = p;
            ByType[p.TypeName] = p;
        }

        public static AfflictionProfile GetById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            AfflictionProfile p;
            return ById.TryGetValue(id, out p) ? p : null;
        }

        public static AfflictionProfile GetByTypeName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            AfflictionProfile p;
            return ByType.TryGetValue(typeName, out p) ? p : null;
        }

        /// <summary>Profile for a live card's affliction (null when the card is clean).</summary>
        public static AfflictionProfile Get(CardModel card)
        {
            if (card == null) return null;
            try
            {
                AfflictionModel aff = card.Affliction;
                if (aff == null) return null;
                AfflictionProfile p = GetByTypeName(aff.GetType().Name);
                if (p != null) return p;
                try
                {
                    if (aff.Id != null) return GetById(aff.Id.Entry);
                }
                catch { }
            }
            catch { }
            return null;
        }

        public static int GetAmount(CardModel card)
        {
            if (card == null) return 0;
            try
            {
                AfflictionModel aff = card.Affliction;
                if (aff == null) return 0;
                return Math.Max(0, aff.Amount);
            }
            catch { return 0; }
        }

        public static IEnumerable<string> AllTypeNames()
        {
            yield return "Bound";
            yield return "Entangled";
            yield return "Galvanized";
            yield return "Hexed";
            yield return "Ringing";
            yield return "Smog";
            yield return "Tainted";
        }

        public static IEnumerable<string> AllIds()
        {
            yield return "BOUND";
            yield return "ENTANGLED";
            yield return "GALVANIZED";
            yield return "HEXED";
            yield return "RINGING";
            yield return "SMOG";
            yield return "TAINTED";
        }

        /// <summary>
        /// Audit hook: every supplied type name / id must resolve. Mocks and any other helper
        /// affliction are ignored by the caller; here we simply count the misses.
        /// </summary>
        public static int FindUnclassified(IEnumerable<string> namesOrIds)
        {
            if (namesOrIds == null) return 0;
            int missing = 0;
            foreach (string n in namesOrIds)
            {
                if (string.IsNullOrEmpty(n)) continue;
                if (GetByTypeName(n) != null) continue;
                if (GetById(n) != null) continue;
                missing++;
            }
            return missing;
        }

        public static bool IsRegistered(CardModel card)
        {
            return Get(card) != null;
        }

        // ------------------------------------------------------------------
        // Pure rules
        // ------------------------------------------------------------------

        /// <summary>Extra energy the affliction adds on top of the printed cost.</summary>
        public static int GetEffectiveCostDelta(AfflictionProfile p, int amount)
        {
            if (p == null) return 0;
            if (!p.AddsEnergyCost) return 0;
            return Math.Max(0, amount);
        }

        public static int GetEffectiveCostDelta(CardModel card)
        {
            return GetEffectiveCostDelta(Get(card), GetAmount(card));
        }

        public static bool GrantsEthereal(AfflictionProfile p)
        {
            return p != null && p.GrantsEthereal;
        }

        /// <summary>Hexed cards behave as Ethereal even though CardKeyword does not list it.</summary>
        public static bool CardHasEtherealAffliction(CardModel card)
        {
            return GrantsEthereal(Get(card));
        }

        public static int GetSelfDamageOnPlay(AfflictionProfile p, int amount)
        {
            if (p == null || !p.SelfDamageOnPlay) return 0;
            return Math.Max(0, amount);
        }

        /// <summary>
        /// Extra incoming damage from playing a Tainted card now:
        /// `(afflictionAmount + existingStacks) * poweredAttackHits`.
        /// </summary>
        public static int PendingTaintedExtraDamage(int afflictionAmount, int existingStacks, int poweredAttackHits)
        {
            if (poweredAttackHits <= 0) return 0;
            int stacks = Math.Max(0, afflictionAmount) + Math.Max(0, existingStacks);
            if (stacks <= 0) return 0;
            return stacks * poweredAttackHits;
        }

        /// <summary>Does the block this card grants still beat the extra damage it invites?</summary>
        public static bool TaintedPlayIsNetLoss(int blockGain, int extraIncoming)
        {
            return extraIncoming > Math.Max(0, blockGain);
        }

        /// <summary>
        /// Playability: is this card blocked by an affliction this turn?
        /// `smoggyPowerActive` lets the caller treat SmoggyPower as an implicit Smog source.
        /// </summary>
        public static bool IsPlayBlocked(CardModel card, AfflictionTurnState st, bool smoggyPowerActive)
        {
            if (card == null) return false;
            if (st == null) st = AfflictionTurnState.Empty();

            if (smoggyPowerActive && card.Type == CardType.Skill && st.SkillsPlayedThisTurn >= 1)
                return true;

            AfflictionProfile p = Get(card);
            if (p == null) return false;

            switch (p.Kind)
            {
                case AfflictionKind.Bound:
                    return st.BoundCardsPlayedThisTurn >= 1;
                case AfflictionKind.Ringing:
                    // Every card gets Ringing while the power is up; the first play consumes the turn.
                    return st.RingingCardsPlayedThisTurn >= 1 || st.CardsPlayedThisTurn >= 1;
                case AfflictionKind.Smog:
                    return card.Type == CardType.Skill && st.SkillsPlayedThisTurn >= 1;
                default:
                    return false;
            }
        }

        public static bool IsPlayBlocked(CardModel card, AfflictionTurnState st)
        {
            return IsPlayBlocked(card, st, false);
        }

        /// <summary>True when the player currently carries SmoggyPower (skills get Smog'd).</summary>
        public static bool PlayerHasSmoggyPower(Player player)
        {
            return HasPowerNamed(player, "SmoggyPower");
        }

        public static bool PlayerHasRingingPower(Player player) { return HasPowerNamed(player, "RingingPower"); }
        public static bool PlayerHasChainsPower(Player player) { return HasPowerNamed(player, "ChainsOfBindingPower"); }
        public static bool PlayerHasHexPower(Player player) { return HasPowerNamed(player, "HexPower"); }
        public static bool PlayerHasGalvanicPower(Player player) { return HasPowerNamed(player, "GalvanicPower"); }
        public static bool PlayerHasTangledPower(Player player) { return HasPowerNamed(player, "TangledPower"); }

        public static int GetPowerAmount(Player player, string typeName)
        {
            if (player == null || player.Creature == null || player.Creature.Powers == null) return 0;
            try
            {
                for (int i = 0; i < player.Creature.Powers.Count; i++)
                {
                    PowerModel pw = player.Creature.Powers[i];
                    if (pw == null) continue;
                    if (string.Equals(pw.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase))
                        return Math.Max(0, pw.Amount);
                }
            }
            catch { }
            return 0;
        }

        public static bool HasPowerNamed(Player player, string typeName)
        {
            if (player == null || player.Creature == null || player.Creature.Powers == null) return false;
            try
            {
                for (int i = 0; i < player.Creature.Powers.Count; i++)
                {
                    PowerModel pw = player.Creature.Powers[i];
                    if (pw == null) continue;
                    if (string.Equals(pw.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Greedy-scorer adjustment for playing `card` right now. Negative = worse than the raw value,
        /// +1000-class negatives are "never play unless it is the last line of defence".
        /// </summary>
        public static double ScorePlayAdjustment(CardModel card, AfflictionTurnState st, AfflictionPlayContext ctx)
        {
            AfflictionProfile p = Get(card);
            if (p == null) return 0.0;
            if (ctx == null) ctx = AfflictionPlayContext.Neutral();
            int amount = GetAmount(card);

            switch (p.Kind)
            {
                case AfflictionKind.Galvanized:
                {
                    int selfDmg = GetSelfDamageOnPlay(p, amount);
                    if (selfDmg <= 0) return 0.0;
                    // Blockable self damage: our own block eats it first.
                    int throughBlock = Math.Max(0, selfDmg - Math.Max(0, ctx.SelfBlock));
                    if (throughBlock <= 0) return -1.0;                     // block soaks it: almost free
                    if (!ctx.LethalAvailable && throughBlock >= Math.Max(1, ctx.SelfHp))
                        return -5000.0;                                     // suicide, not worth any tempo
                    double weight = 2.4 + (1.0 - Math.Max(0.0, Math.Min(1.0, ctx.SelfHpRatio))) * 5.0;
                    return -(throughBlock * weight);
                }

                case AfflictionKind.Tainted:
                {
                    int extra = PendingTaintedExtraDamage(amount, ctx.ExistingTaintedStacks, ctx.PoweredAttackHits);
                    if (extra <= 0) return 0.0;                            // enemy is not attacking: free
                    int netAfterBlock = Math.Max(0, extra - Math.Max(0, ctx.SelfBlock));
                    if (!ctx.LethalAvailable && netAfterBlock >= Math.Max(1, ctx.SelfHp))
                        return -5000.0;
                    double weight = 2.6 + (1.0 - Math.Max(0.0, Math.Min(1.0, ctx.SelfHpRatio))) * 4.5;
                    double penalty = -(extra * weight);
                    // A defensive card whose block is smaller than the damage it invites is a real loss.
                    if (ctx.IncomingDamage > 0 && extra > 0) penalty -= 6.0;
                    return penalty;
                }

                case AfflictionKind.Hexed:
                {
                    // The card evaporates at end of turn: play core cards NOW, let junk vanish.
                    if (ctx.CardValue <= 0.20) return -6.0;
                    return 6.0 + 14.0 * Math.Max(0.0, Math.Min(1.0, ctx.CardValue));
                }

                case AfflictionKind.Entangled:
                    // The surcharge is already charged by GetEffectiveCostDelta; no second penalty.
                    return 0.0;

                case AfflictionKind.Bound:
                case AfflictionKind.Ringing:
                case AfflictionKind.Smog:
                    return 0.0;   // blocked outright via IsPlayBlocked

                default:
                    return 0.0;
            }
        }

        // ------------------------------------------------------------------
        // Live-state glue (used by the greedy scorer and CheckIsPlayable)
        // ------------------------------------------------------------------

        /// <summary>Live playability gate: native-affliction + this-turn state + SmoggyPower.</summary>
        public static bool PassesAfflictionGate(CardModel card, bool readLiveState)
        {
            if (card == null) return true;
            if (!readLiveState) return true;
            try
            {
                Player owner = card.Owner;
                if (owner == null) return true;
                AfflictionTurnState st = AfflictionTurnState.ForPlayer(owner);
                bool smog = PlayerHasSmoggyPower(owner);
                return !IsPlayBlocked(card, st, smog);
            }
            catch { return true; }
        }

        public static AfflictionPlayContext BuildPlayContext(Player actor, CardModel card, int incomingDamage, int poweredHits)
        {
            AfflictionPlayContext ctx = AfflictionPlayContext.Neutral();
            try
            {
                if (actor != null && actor.Creature != null)
                {
                    ctx.SelfHp = Math.Max(1, actor.Creature.CurrentHp);
                    ctx.SelfBlock = Math.Max(0, actor.Creature.Block);
                    ctx.SelfHpRatio = actor.Creature.MaxHp > 0
                        ? (double)actor.Creature.CurrentHp / (double)actor.Creature.MaxHp : 1.0;
                }
                ctx.IncomingDamage = Math.Max(0, incomingDamage);
                ctx.PoweredAttackHits = Math.Max(0, poweredHits);
                ctx.ExistingTaintedStacks = GetPowerAmount(actor, "TaintedPower");
            }
            catch { }
            return ctx;
        }

        private static System.Reflection.PropertyInfo _cardPlayCardProp;
        private static bool _cardPlayCardPropResolved;

        /// <summary>Reflects `CardPlay.Card` (the typed property is CLS-incompatible).</summary>
        internal static CardModel GetPlayedCard(object cardPlayStartedEntry)
        {
            if (cardPlayStartedEntry == null) return null;
            try
            {
                MegaCrit.Sts2.Core.Combat.History.Entries.CardPlayStartedEntry e =
                    cardPlayStartedEntry as MegaCrit.Sts2.Core.Combat.History.Entries.CardPlayStartedEntry;
                if (e == null) return null;
                System.Reflection.PropertyInfo playProp = e.GetType().GetProperty("CardPlay");
                if (playProp == null) return null;
                object play = playProp.GetValue(e, null);
                if (play == null) return null;
                if (!_cardPlayCardPropResolved)
                {
                    _cardPlayCardProp = play.GetType().GetProperty("Card");
                    _cardPlayCardPropResolved = true;
                }
                if (_cardPlayCardProp == null) return null;
                return _cardPlayCardProp.GetValue(play, null) as CardModel;
            }
            catch { return null; }
        }

        // --- tiny TTL cache -------------------------------------------------
        internal static bool TryGetCachedTurnState(Player player, out AfflictionTurnState st)
        {
            st = null;
            if (player == null) return false;
            int turn = 0;
            try { if (player.PlayerCombatState != null) turn = player.PlayerCombatState.TurnNumber; } catch { }
            if (_cacheState != null && _cacheNetId == player.NetId && _cacheTurn == turn
                && (DateTime.UtcNow - _cacheAtUtc).TotalMilliseconds < CacheTtlMs)
            {
                st = _cacheState;
                return true;
            }
            return false;
        }

        internal static void StoreCachedTurnState(Player player, AfflictionTurnState st)
        {
            if (player == null || st == null) return;
            int turn = 0;
            try { if (player.PlayerCombatState != null) turn = player.PlayerCombatState.TurnNumber; } catch { }
            _cacheNetId = player.NetId;
            _cacheTurn = turn;
            _cacheState = st;
            _cacheAtUtc = DateTime.UtcNow;
        }

        public static void InvalidateCache()
        {
            _cacheState = null;
            _cacheAtUtc = DateTime.MinValue;
        }
    }
}
