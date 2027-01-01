#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.TestSupport;

namespace SpireHost.Driver.Combat;

/// <summary>
/// One card prompt of the game ("choose a card to discard", a card out of a pile, a card of the deck to upgrade) as a row of
/// questions: each pick is one question, then "done" when the screen has such a button. Cards that look the same to the
/// network are one option with a count, in an order that does not depend on the order in the pile (that order is hidden from
/// the player). What may be finished with how many cards is worked out by <see cref="SelectionRules"/>.
/// The prompt is only read. The player answers it on the game's own screen.
/// </summary>
public sealed class CardSelectFrame
{
    private readonly int _seat;
    private readonly List<CardModel> _raw;
    private readonly int _rawMin;
    private readonly int _rawMax;
    private readonly CardSelectContext _context = new CardSelectContext();
    private readonly Decision _decision = new Decision();

    private bool _initialised;
    private List<CardModel> _options = new List<CardModel>();   // canonical representatives
    private List<int>? _counts;                                  // null = every class has one instance
    private List<List<CardModel>>? _members;                     // per option, instances in engine order (merged prompts only)
    private int _effMin;
    private int _effMax;
    private bool _needConfirm;
    private bool _cancelable;
    private bool _zeroAllowed;

    public SelectionPrompt Prompt { get; }

    public CardSelectContext Context => _context;

    /// <summary>
    /// The card behind a pick of this option when some of its equal cards are picked already.
    /// </summary>
    internal CardModel InstanceOf(int ordinal, int alreadyPicked) => _members != null ? _members[ordinal][alreadyPicked] : _options[ordinal];

    internal CardSelectFrame(int seat, SelectionPrompt prompt, List<CardModel> raw, int rawMin, int rawMax)
    {
        _seat = seat;
        Prompt = prompt;
        _raw = raw;
        _rawMin = rawMin;
        _rawMax = rawMax;
    }

    /// <summary>True for prompts whose candidates come out of a pile whose instances are interchangeable for the player.</summary>
    public static bool MergesCandidates(SelectionPrompt p)
    {
        switch (p.Kind)
        {
            case CardSelectKind.CombatPile:
            case CardSelectKind.DeckUpgrade:
            case CardSelectKind.DeckTransform:
            case CardSelectKind.DeckEnchant:
            case CardSelectKind.DeckRemoval:
            case CardSelectKind.DeckGeneric:
                return true;
            default:
                return false;
        }
    }

    private void Initialise(RunContext ctx)
    {
        _initialised = true;
        SelectionPrompt p = Prompt;
        int n = _raw.Count;

        // ---- candidates ----
        if (MergesCandidates(p))
        {
            bool unpowered = p.HasPrefs && p.Prefs.UnpoweredPreviews;
            CanonicalCandidates.Build(ctx, _raw, p.PileType ?? PileType.None, _seat, unpowered, out _options, out _counts, out _members);
            if (_counts != null)
            {
            }
        }
        else
        {
            _options = _raw;
            _counts = null;
            _members = null;
            if ((p.Kind == CardSelectKind.SimpleGrid || p.Kind == CardSelectKind.SimpleGridRewards) && p.HasPrefs && p.Prefs.Comparison != null && n > 1)
            {
                // The simple grid screen displays the cards sorted with prefs.Comparison when there is one
                // (NSimpleCardSelectScreen.Create: List.Sort on a copy of the list the selector
                // receives). The public order is the displayed one, so the same call is made on a copy here;
                // List.Sort is deterministic for a given input order, so ties come out as on the real screen.
                List<CardModel> shown = new List<CardModel>(_raw);
                shown.Sort(p.Prefs.Comparison);
                _options = shown;
                _context.SortedByComparison = true;
            }
        }

        // ---- effective bounds: what the real screen of this entry point lets the player finish with ----
        SelectionRules rules = SelectionRules.Compute(p, n);
        _cancelable = rules.Cancelable;
        _effMin = rules.EffMin;
        _effMax = rules.EffMax;
        _needConfirm = rules.NeedConfirm;
        _zeroAllowed = rules.ZeroAllowed;
        int min = rules.ContextMin;
        int max = rules.ContextMax;

        // ---- context for the encoder ----
        _context.Kind = p.Kind;
        _context.Player = p.Player;
        _context.Options = _options;
        _context.OptionCounts = _counts;
        _context.MinSelect = min;
        _context.MaxSelect = max;
        _context.Cancelable = _cancelable;
        _context.CanSkip = _zeroAllowed;
        _context.RequireManualConfirmation = _needConfirm;
        _context.Prefs = p.HasPrefs ? p.Prefs : null;
        _context.SourceModel = p.SourceModel;
        _context.Pile = p.PileType;

        // ---- : prompt identity, raw bounds, picks per option ----
        _context.Entry = p.Entry;
        _context.ContextKind = p.ContextKind;
        _context.RawMin = _rawMin;
        _context.RawMax = _rawMax;
        _context.InstanceCount = n;
        _context.Merged = _counts != null;
        _context.OptionPicked = new int[_options.Count];
        _context.Enchantment = p.Enchantment;
        _context.EnchantmentAmount = p.EnchantmentAmount;
        _context.CardToTransformation = p.CardToTransformation;
        if (p.HasPrefs && p.Prefs.Prompt != null)
        {
            _context.PromptTable = p.Prefs.Prompt.LocTable ?? "";
            _context.PromptKey = p.Prefs.Prompt.LocEntryKey ?? "";
        }
        else if (p.Kind == CardSelectKind.ChooseACard)
        {
            _context.PromptTable = "gameplay_ui";
            _context.PromptKey = "CHOOSE_CARD_HEADER";
        }
        else if (p.Kind == CardSelectKind.HandUpgrade)
        {
            _context.PromptTable = "gameplay_ui";
            _context.PromptKey = "CHOOSE_CARD_UPGRADE_HEADER";
        }
    }

    /// <summary>
    /// The player has chosen the option with this ordinal (SELECT_CARD) and the prompt wants more cards: the next
    /// <see cref="Build"/> shows what is left.
    /// </summary>
    public void Pick(int ordinal)
    {
        if ((uint)ordinal >= (uint)_context.OptionPicked.Length)
        {
            return;
        }
        int already = _context.OptionPicked[ordinal];
        CardModel instance = InstanceOf(ordinal, already);
        _context.OptionPicked[ordinal] = already + 1;
        _context.PickedOrdinals.Add(ordinal);
        _context.Picked.Add(instance);
    }

    /// <summary>
    /// With several players a teammate's card can change the hand while the prompt is open (a card is taken, upgraded or
    /// made unfit). The question would then speak of cards that are no longer there; the caller asks anew.
    /// </summary>
    private void CheckHand(RunContext ctx)
    {
        bool handExists = ctx.CombatManager.IsInProgress && Prompt.Player.PlayerCombatState != null;
        List<CardModel>? live = handExists ? RemoteCandidates.Rebuild(Prompt) : null;
        if (live == null || live.Count != _raw.Count || RemoteCandidates.FirstDifference(live, _raw) >= 0)
        {
            ctx.Fail("card_select_hand_changed", "the hand of seat " + _seat + " changed while its prompt was open (" + (live?.Count ?? 0) + " cards to choose from, " + _raw.Count + " before)");
        }
    }

    public Decision Build(RunContext ctx)
    {
        if (!_initialised)
        {
            Initialise(ctx);
        }
        if (ctx.SeatCount > 1 && Prompt.Kind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade)
        {
            CheckHand(ctx);
        }
        bool inCombat = ctx.CombatManager.IsInProgress;
        _context.InCombat = inCombat;
        if (inCombat)
        {
            MegaCrit.Sts2.Core.Combat.CombatState? state = ctx.CombatManager.DebugOnlyGetState();
            PlayerCombatState? pcs = Prompt.Player.PlayerCombatState;
            _context.DuringEnemyTurn = state != null && state.CurrentSide != MegaCrit.Sts2.Core.Combat.CombatSide.Player;
            _context.OutsidePlayPhase = _context.DuringEnemyTurn || pcs == null || pcs.Phase != MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play;
        }
        else
        {
            _context.DuringEnemyTurn = false;
            _context.OutsidePlayPhase = false;
        }

        int seat = _seat;
        int k = _context.Picked.Count;
        Decision d = _decision.Reset(DecisionKind.CardSelect, actingSeat: seat, subKind: (int)_context.Kind, context: _context);
        if (k < _effMax)
        {
            int[] taken = _context.OptionPicked;
            for (int i = 0; i < _options.Count; i++)
            {
                int size = _counts != null ? _counts[i] : 1;
                if (taken[i] < size)
                {
                    d.Add(Verb.SelectCard, seat, GameRef.OfCard(_options[i], i));
                }
            }
        }
        if (k == 0)
        {
            if (_zeroAllowed)
            {
                d.Add(Verb.Skip, seat);
            }
        }
        else if (k >= _effMin && _needConfirm)
        {
            d.Add(Verb.ConfirmSelection, seat);
        }
        if (_cancelable)
        {
            d.Add(Verb.Cancel, seat);
        }
        return d;
    }

}

/// <summary>
/// With how many cards the screen of a prompt lets the player finish, whether it has a button to confirm, and whether it can
/// be closed without a card. Follows from the kind of the prompt, its limits and the number of cards to choose from.
/// </summary>
public struct SelectionRules
{
    /// <summary>Final counts k > 0 the screen can complete with: EffMin..EffMax. EffMin > EffMax = none (the prompt can only be cancelled).</summary>
    public int EffMin;
    public int EffMax;

    /// <summary>A CONFIRM action is needed to finish (manual confirmation, or a real range); otherwise the pick that reaches EffMax completes the prompt.</summary>
    public bool NeedConfirm;

    /// <summary>The close button of a deck screen exists (prefs.Cancelable): CANCEL = empty result.</summary>
    public bool Cancelable;

    /// <summary>Finishing with nothing picked is allowed without a close button: SKIP (skip button of ChooseACard, or a lower bound of 0).</summary>
    public bool ZeroAllowed;

    /// <summary>The bounds published in CardSelectContext.MinSelect / MaxSelect.</summary>
    public int ContextMin;
    public int ContextMax;

    /// <summary>The real screen could not be completed (fewer candidates than the required count) but can be closed: CANCEL is the only action.</summary>
    public bool OnlyCancel;

    /// <summary>The real screen could neither be completed nor closed (it would soft-lock): the frame takes as many cards as there are ("defensively min(Min, n)").</summary>
    public bool SoftlockAvoided;

    /// <summary>Is "the prompt ends with k cards" (0 = skip / cancel) an outcome these rules can produce?</summary>
    public readonly bool Allows(int k) => k == 0 ? ZeroAllowed || Cancelable : k >= EffMin && k <= EffMax;

    public static bool IsDeckKind(CardSelectKind kind)
    {
        return kind == CardSelectKind.DeckUpgrade || kind == CardSelectKind.DeckTransform || kind == CardSelectKind.DeckEnchant
            || kind == CardSelectKind.DeckRemoval || kind == CardSelectKind.DeckGeneric;
    }

    public static SelectionRules Compute(SelectionPrompt p, int n)
    {
        // The interval [lo, hi] of final counts the real screen can complete with.
        bool manual;
        int lo;
        int hi;
        int prefMin = p.HasPrefs ? Math.Max(0, p.Prefs.MinSelect) : 0;
        int prefMax = p.HasPrefs ? p.Prefs.MaxSelect : 0;
        switch (p.Kind)
        {
            case CardSelectKind.ChooseACard:
                lo = 1; // the (0, 1) the game passes is not the rule: no skip button unless canSkip
                hi = 1;
                manual = false;
                break;
            case CardSelectKind.HandUpgrade:
                lo = 1;
                hi = 1;
                manual = false;
                break;
            case CardSelectKind.CombatPile:
                lo = Math.Min(prefMin, n);   // NCombatPileCardSelectScreen.UpdateConfirmButton / CheckIfSelectionComplete
                hi = Math.Min(prefMax, n);
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckUpgrade:
                lo = prefMax;                // completes only at MaxSelect
                hi = prefMax;
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckEnchant:
            case CardSelectKind.DeckTransform:
            case CardSelectKind.DeckRemoval:
            case CardSelectKind.DeckGeneric:
                // Preview opens at MaxSelect; the confirm button exists only when MinSelect != MaxSelect.
                lo = prefMin;
                hi = prefMin != prefMax ? Math.Min(prefMax, n) : prefMax;
                if (p.Kind == CardSelectKind.DeckEnchant && lo < 1)
                {
                    lo = 1;                  // NDeckEnchantSelectScreen.ConfirmSelection: never with zero cards
                }
                manual = p.Prefs.RequireManualConfirmation;
                break;
            default:                          // Hand, HandDiscard, SimpleGrid, SimpleGridRewards
                lo = prefMin;
                hi = Math.Min(prefMax, n);
                manual = p.HasPrefs && p.Prefs.RequireManualConfirmation;
                break;
        }
        SelectionRules r = default;
        r.Cancelable = p.HasPrefs && p.Prefs.Cancelable && IsDeckKind(p.Kind);
        bool completable = lo <= hi && hi <= n;
        if (!completable)
        {
            // The real screen cannot be completed here (fewer candidates than the required count).
            // Cancelable: the close button is the only exit. Otherwise the real game soft-locks; the frame takes
            // as many cards as there are - the game's own rule when no confirmation is required
            // (CardSelectCmd: "count <= MinSelect -> all") - and counts it.
            if (r.Cancelable)
            {
                r.OnlyCancel = true;
                lo = 1;
                hi = 0;
            }
            else
            {
                r.SoftlockAvoided = true;
                hi = Math.Min(Math.Max(prefMax, 1), n);
                lo = hi;
            }
        }
        r.EffMin = lo;
        r.EffMax = hi;
        bool fixedCount = p.Kind == CardSelectKind.ChooseACard || p.Kind == CardSelectKind.HandUpgrade;
        r.NeedConfirm = !fixedCount && (manual || lo != hi);
        r.ZeroAllowed = (lo == 0 || (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)) && !r.Cancelable;
        r.ContextMin = Math.Max(0, Math.Min(lo, hi));
        r.ContextMax = Math.Max(0, hi);
        if (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)
        {
            r.ContextMin = 0;
        }
        return r;
    }
}

/// <summary>
/// Puts cards that look the same into one class: one representative each (its first card), the size of the class (null when
/// every class has one card) and all its cards in the order given. The encoder says which cards are the same
/// (<see cref="CanonicalCardClasses"/>), because only it knows what the network sees of a card.
/// </summary>
public static class CanonicalCandidates
{
    public static void Build(RunContext ctx, IReadOnlyList<CardModel> raw, PileType pile, int seat, bool unpoweredPreviews, out List<CardModel> options, out List<int>? counts, out List<List<CardModel>>? members)
    {
        if (raw.Count == 0)
        {
            options = new List<CardModel>();
            counts = null;
            members = new List<List<CardModel>>();
            return;
        }
        CanonicalCardClasses? provider = ctx.CanonicalCardClasses;
        if (provider == null)
        {
            ctx.Fail("card_select_no_class_provider", "A pile-sourced CARD_SELECT prompt needs the canonical card-class provider, and none is set.");
        }
        BuildWithProvider(ctx, provider, raw, pile, seat, unpoweredPreviews, out options, out counts, out members);
    }

    /// <summary>
    /// The provider names representatives and sizes only. Which card belongs to which class is found by asking it about pairs:
    /// two cards are in one class exactly when the two together make one class. <see cref="CardClassKey"/> only decides which
    /// class is tried first. An answer that contradicts itself ends in an error instead of a question that is wrong.
    /// </summary>
    private static void BuildWithProvider(RunContext ctx, CanonicalCardClasses provider, IReadOnlyList<CardModel> raw, PileType pile, int seat, bool unpowered,
        out List<CardModel> options, out List<int>? counts, out List<List<CardModel>>? members)
    {
        int n = raw.Count;
        List<CardModel> representatives = new List<CardModel>(n);
        List<int> sizes = new List<int>(n);
        provider(ctx, raw, pile, seat, unpowered, representatives, sizes);
        int k = representatives.Count;
        if (k == 0 || sizes.Count != k)
        {
            ctx.Fail("card_select_class_provider", $"the class provider returned {k} classes and {sizes.Count} sizes for {n} candidates");
        }
        int total = 0;
        for (int j = 0; j < k; j++)
        {
            if (sizes[j] < 1)
            {
                ctx.Fail("card_select_class_provider", $"the class provider returned a class of size {sizes[j]}");
            }
            total += sizes[j];
        }
        if (total != n)
        {
            ctx.Fail("card_select_class_provider", $"the class sizes of the provider sum to {total} for {n} candidates");
        }
        int[] classOf = new int[n];
        Array.Fill(classOf, -1);
        int[] assigned = new int[k];
        for (int j = 0; j < k; j++)
        {
            int at = -1;
            for (int i = 0; i < n; i++)
            {
                if (ReferenceEquals(raw[i], representatives[j]))
                {
                    at = i;
                    break;
                }
            }
            if (at < 0 || classOf[at] >= 0)
            {
                ctx.Fail("card_select_class_provider", at < 0 ? "a class representative of the provider is not one of the candidates" : "the provider returned one card as the representative of two classes");
            }
            classOf[at] = j;
            assigned[j] = 1;
        }
        if (k < n)
        {
            string[] representativeKey = new string[k];
            for (int j = 0; j < k; j++)
            {
                representativeKey[j] = CardClassKey.Of(representatives[j]);
            }
            List<CardModel> pair = new List<CardModel>(2);
            List<CardModel> pairClasses = new List<CardModel>(2);
            List<int> pairCounts = new List<int>(2);
            for (int i = 0; i < n; i++)
            {
                if (classOf[i] >= 0)
                {
                    continue;
                }
                string key = CardClassKey.Of(raw[i]);
                int found = -1;
                for (int pass = 0; pass < 2 && found < 0; pass++)
                {
                    for (int j = 0; j < k; j++)
                    {
                        if (assigned[j] >= sizes[j] || (representativeKey[j] == key) != (pass == 0))
                        {
                            continue;
                        }
                        pair.Clear();
                        pair.Add(representatives[j]);
                        pair.Add(raw[i]);
                        pairClasses.Clear();
                        pairCounts.Clear();
                        provider(ctx, pair, pile, seat, unpowered, pairClasses, pairCounts);
                        bool same = pairClasses.Count == 1 && pairCounts.Count == 1 && pairCounts[0] == 2;
                        bool different = pairClasses.Count == 2 && pairCounts.Count == 2 && pairCounts[0] == 1 && pairCounts[1] == 1;
                        if (same == different)
                        {
                            ctx.Fail("card_select_class_provider", $"the class provider answered {pairClasses.Count} classes for a pair of cards");
                        }
                        if (same)
                        {
                            found = j;
                            break;
                        }
                    }
                }
                if (found < 0)
                {
                    ctx.Fail("card_select_class_provider", "a candidate belongs to none of the provider's classes that still has room: " + raw[i].Id.Entry);
                }
                classOf[i] = found;
                assigned[found]++;
            }
        }
        members = new List<List<CardModel>>(k);
        for (int j = 0; j < k; j++)
        {
            if (assigned[j] != sizes[j])
            {
                ctx.Fail("card_select_class_provider", $"class {j}: {assigned[j]} instances found, the provider said {sizes[j]}");
            }
            members.Add(new List<CardModel>(sizes[j]));
        }
        for (int i = 0; i < n; i++)
        {
            members[classOf[i]].Add(raw[i]); // input order inside a class
        }
        options = new List<CardModel>(k);
        bool anyMerged = false;
        for (int j = 0; j < k; j++)
        {
            options.Add(members[j][0]);
            anyMerged |= sizes[j] > 1;
        }
        counts = anyMerged ? sizes : null;
    }

}
