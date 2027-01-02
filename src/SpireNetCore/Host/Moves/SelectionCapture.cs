#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireCoach;

namespace SpireHost.Driver.Combat;

/// <summary>
/// All that the game told an entry point of CardSelectCmd about one card prompt, as <see cref="SelectionCapture"/> noted it.
/// </summary>
public sealed class SelectionPrompt
{
    public long Serial;

    /// <summary>The outermost From* overload the game called.</summary>
    public CardSelectEntry Entry;

    /// <summary>The innermost From* overload reached (differs from Entry for the delegating wrappers).</summary>
    public CardSelectEntry InnerEntry;

    public CardSelectKind Kind;
    public Player Player = null!;

    public bool HasPrefs;
    public CardSelectorPrefs Prefs;

    /// <summary>FromChooseACardScreen: the skip button is shown.</summary>
    public bool CanSkip;

    /// <summary>FromCombatPile: the pile object.</summary>
    public CardPile? Pile;

    /// <summary>Pile the candidates come from: the combat pile, Hand for the hand entries, Deck for the deck entries; null for generated lists.</summary>
    public PileType? PileType;

    /// <summary>The model that asked: the explicit <c>source</c> argument, else the model on top of the choice context's stack.</summary>
    public AbstractModel? SourceModel;

    public PlayerChoiceContext? ChoiceContext;
    public ChoiceContextKind ContextKind;

    /// <summary>The card list handed to the entry point (ChooseACard, SimpleGrid, SimpleGridForRewards, DeckForEnchantment(cards)).</summary>
    public IReadOnlyList<CardModel>? GivenCards;

    public List<CardCreationResult>? GivenResults;

    public bool HasFilter;

    /// <summary>
    /// The candidate filter the innermost entry received: the caller-supplied filter of the hand / combat-pile entries,
    /// the filter argument of FromDeckGeneric (for FromDeckForRemoval the lambda that wrapper builds).
    /// Null = none (the 4-argument FromCombatPile passes a constant "accept all", which is recorded as none).
    /// The game filters and hands the result to the local selector; the mod evaluates the same predicate itself only
    /// to rebuild the candidate list of a prompt (<see cref="RemoteCandidates"/>: the list for a REMOTE seat, whose
    /// prompt never reaches a selector, and the cross-check of that rebuild against every local prompt).
    /// </summary>
    public Func<CardModel, bool>? Filter;

    /// <summary>FromDeckGeneric: the sortingOrder argument (FromDeckForRemoval passes "curses first, then deck order"). Null = none.</summary>
    public Func<CardModel, int>? SortingOrder;

    /// <summary>the prompt is a remote seat's (the game waits in PlayerChoiceSynchronizer.WaitForRemoteChoice) and this is its choice id.</summary>
    public bool Remote;
    public uint RemoteChoiceId;

    public EnchantmentModel? Enchantment;
    public int EnchantmentAmount;

    /// <summary>FromDeckForTransformation: caller-supplied deterministic transformation factory (e.g. Claws -> Maul), or null.</summary>
    public Func<CardModel, CardTransformation>? CardToTransformation;

    /// <summary>What the game will pass to ICardSelector.GetSelectedCards for this entry point.</summary>
    public int ExpectMin;
    public int ExpectMax;

    /// <summary>The Task the outermost From* call returned (null while that call is still on the stack).</summary>
    public Task? Task;

    /// <summary>The selector was asked for this prompt (false = the game answered itself, or has not reached the selector yet).</summary>
    public bool Asked;

    internal CardSelectEntry AwaitingInner;
    internal CardSelectEntry AwaitingInner2;

    public override string ToString() => $"#{Serial} {Entry}/{Kind} player {Player?.NetId} min {ExpectMin} max {ExpectMax}";
}

/// <summary>Prefix -> postfix state of one patched From* call (Harmony __state).</summary>
public sealed class SelectionScope
{
    public SelectionPrompt Prompt = null!;
    public SelectionPrompt? Previous;
    public bool Created;
}

/// <summary>
/// Notes every card prompt the moment the game opens it. All prompts go through the CardSelectCmd.From... methods; what they
/// are given (kind, limits, filter, the card or relic behind it) is not kept anywhere by the game. So a prefix on each of
/// them writes it down and a postfix adds the task that ends with the player's answer. Arguments and results stay as they are.
/// 
/// Some entry points call another one ("discard from hand" calls "choose from hand"): the inner call completes the prompt of
/// the outer one instead of making a second one. Prompts of several players can be open at once, each in its own flow of
/// asynchronous calls; <see cref="Current"/> belongs to the flow that asks.
/// </summary>
public static class SelectionCapture
{
    private static readonly AsyncLocal<SelectionPrompt?> _current = new AsyncLocal<SelectionPrompt?>();
    private static long _serial;
    private static bool _installed;

    /// <summary>Number of captured overloads (= highest <see cref="CardSelectEntry"/> value).</summary>
    public const int EntryCount = 15;

    /// <summary>The prompt of the From* call the current async flow is inside of, or null.</summary>
    public static SelectionPrompt? Current => _current.Value;

    public static int PatchCount { get; private set; }

    public static void Install(Harmony harmony)
    {
        if (_installed)
        {
            return;
        }
        _installed = true;
        Type t = typeof(CardSelectCmd);
        Type ctx = typeof(PlayerChoiceContext);
        Type prefs = typeof(CardSelectorPrefs);
        Type player = typeof(Player);
        Type cards = typeof(IReadOnlyList<CardModel>);

        Patch(harmony, CardSelectEntry.ChooseACardScreen, nameof(CardSelectCmd.FromChooseACardScreen), nameof(PreChooseACard),
            ctx, cards, player, typeof(bool));
        Patch(harmony, CardSelectEntry.SimpleGridForRewards, nameof(CardSelectCmd.FromSimpleGridForRewards), nameof(PreSimpleGridForRewards),
            ctx, typeof(List<CardCreationResult>), player, prefs);
        Patch(harmony, CardSelectEntry.SimpleGrid, nameof(CardSelectCmd.FromSimpleGrid), nameof(PreSimpleGrid),
            ctx, cards, player, prefs);
        Patch(harmony, CardSelectEntry.CombatPile, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPile),
            ctx, typeof(CardPile), player, prefs);
        Patch(harmony, CardSelectEntry.CombatPileFiltered, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPileFiltered),
            ctx, typeof(CardPile), player, prefs, typeof(Func<CardModel, bool>));
        Patch(harmony, CardSelectEntry.DeckForUpgrade, nameof(CardSelectCmd.FromDeckForUpgrade), nameof(PreDeckForUpgrade),
            player, prefs);
        Patch(harmony, CardSelectEntry.DeckForTransformation, nameof(CardSelectCmd.FromDeckForTransformation), nameof(PreDeckForTransformation),
            player, prefs, typeof(Func<CardModel, CardTransformation>));
        Patch(harmony, CardSelectEntry.DeckForEnchantment, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantment),
            player, typeof(EnchantmentModel), typeof(int), prefs);
        Patch(harmony, CardSelectEntry.DeckForEnchantmentFiltered, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentFiltered),
            player, typeof(EnchantmentModel), typeof(int), typeof(Func<CardModel, bool>), prefs);
        Patch(harmony, CardSelectEntry.DeckForEnchantmentCards, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentCards),
            cards, typeof(EnchantmentModel), typeof(int), prefs);
        // The order matters: FromDeckGeneric is patched BEFORE its wrapper FromDeckForRemoval.
        // The wrapper is not async - it calls FromDeckGeneric directly - and Harmony compiles a patched method's
        // replacement with full optimisation at the moment it is patched: a callee that is not patched yet (so not yet flagged
        // "do not inline") is inlined into it, and its prefix never runs on that path. The async wrappers (FromHandForDiscard,
        // the 4-argument FromCombatPile, the FromDeckForEnchantment chain) call their inner overload from their state machine,
        // which is compiled after every patch is in place. RemoteCandidates.Rebuild needs the arguments of the INNER call
        // (the filter / sortingOrder lambdas the removal wrapper builds) and fails closed when the inner prefix did not run.
        Patch(harmony, CardSelectEntry.DeckGeneric, nameof(CardSelectCmd.FromDeckGeneric), nameof(PreDeckGeneric),
            player, prefs, typeof(Func<CardModel, bool>), typeof(Func<CardModel, int>));
        Patch(harmony, CardSelectEntry.DeckForRemoval, nameof(CardSelectCmd.FromDeckForRemoval), nameof(PreDeckForRemoval),
            player, prefs, typeof(Func<CardModel, bool>));
        Patch(harmony, CardSelectEntry.Hand, nameof(CardSelectCmd.FromHand), nameof(PreHand),
            ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        Patch(harmony, CardSelectEntry.HandForDiscard, nameof(CardSelectCmd.FromHandForDiscard), nameof(PreHandForDiscard),
            ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        Patch(harmony, CardSelectEntry.HandForUpgrade, nameof(CardSelectCmd.FromHandForUpgrade), nameof(PreHandForUpgrade),
            ctx, player, typeof(AbstractModel));

        // CardSelectCmd.FromChooseABundleScreen is left alone: it is another kind of screen, and there is no advice for it.
        if (PatchCount != EntryCount)
        {
            throw new InvalidOperationException($"SelectionCapture installed {PatchCount} of {EntryCount} CardSelectCmd.From* captures.");
        }
    }

    private static void Patch(Harmony harmony, CardSelectEntry entry, string method, string prefix, params Type[] signature)
    {
        MethodInfo? target = AccessTools.Method(typeof(CardSelectCmd), method, signature);
        if (target == null)
        {
            throw new MissingMethodException("CardSelectCmd." + method + " (" + entry + ") is not there");
        }
        // only looked at: arguments and result stay as they are
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(SelectionCapture), prefix), postfix: new HarmonyMethod(typeof(SelectionCapture), nameof(Post)));
        PatchCount++;
    }

    // -----------------------------------------------------------------------------------------------------
    //  Scope handling
    // -----------------------------------------------------------------------------------------------------

    /// <summary>Starts (or, for the inner overload of a wrapper, continues) the prompt of this From* call.</summary>
    private static SelectionPrompt Enter(CardSelectEntry entry, Player? player, out SelectionScope scope)
    {
        SelectionPrompt? previous = _current.Value;
        SelectionPrompt prompt;
        bool created;
        if (previous != null && !previous.Asked && previous.Task == null
            && (previous.AwaitingInner == entry || previous.AwaitingInner2 == entry)
            && (player == null || ReferenceEquals(previous.Player, player)))
        {
            // The wrapper that created 'previous' is still on the stack and is calling its inner overload.
            prompt = previous;
            prompt.AwaitingInner = CardSelectEntry.None;
            prompt.AwaitingInner2 = CardSelectEntry.None;
            created = false;
        }
        else
        {
            prompt = new SelectionPrompt { Serial = ++_serial, Entry = entry };
            if (player != null)
            {
                prompt.Player = player;
            }
            created = true;
        }
        prompt.InnerEntry = entry;
        scope = new SelectionScope { Prompt = prompt, Previous = previous, Created = created };
        _current.Value = prompt;
        return prompt;
    }

    /// <summary>Shared postfix: remembers the Task of the outermost call and gives the caller's flow its own value back.</summary>
    private static void Post(object __result, SelectionScope __state)
    {
        if (__state == null)
        {
            return;
        }
        try
        {
            if (__state.Created)
            {
                __state.Prompt.Task = __result as Task;
            }
            _current.Value = __state.Previous;
        }
        catch (Exception e)
        {
            Guard.Failed(Place, e);
        }
    }

    private const string Place = "card prompt";

    /// <summary>First thing in every prefix. False: the mod is off.</summary>
    private static bool Begin(out SelectionScope __state)
    {
        __state = null!;
        return !Guard.Off && Settings.Enabled;
    }

    /// <summary>An error of ours must not reach the game: the prompt is forgotten and gets no advice.</summary>
    private static void Fault(ref SelectionScope __state, Exception e)
    {
        if (__state != null)
        {
            _current.Value = __state.Previous;
            __state = null!;
        }
        Guard.Failed(Place, e);
    }

    private static void SetContext(SelectionPrompt p, PlayerChoiceContext? context, AbstractModel? explicitSource)
    {
        p.ChoiceContext = context;
        p.ContextKind = KindOf(context, p.Player);
        AbstractModel? source = explicitSource ?? context?.LastInvolvedModel;
        if (source == null)
        {
            source = context switch
            {
                HookPlayerChoiceContext hook => hook.Source,
                BranchingPlayerChoiceContext branching => branching.Source,
                _ => null,
            };
        }
        if (source != null)
        {
            p.SourceModel = source;
        }
    }

    /// <summary>
    /// Which signalling path the context will take for this chooser. A card's OnPlay always receives a
    /// BranchingPlayerChoiceContext around the context of whatever played it; it
    /// delegates to that context unless the chooser is not its owner, in which case it creates a hook context
    /// </summary>
    private static ChoiceContextKind KindOf(PlayerChoiceContext? context, Player? chooser)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            switch (context)
            {
                case null:
                    return ChoiceContextKind.None;
                case GameActionPlayerChoiceContext:
                    return ChoiceContextKind.GameAction;
                case HookPlayerChoiceContext:
                    return ChoiceContextKind.Hook;
                case BlockingPlayerChoiceContext:
                    return ChoiceContextKind.Blocking;
                case BranchingPlayerChoiceContext branching:
                {
                    PlayerChoiceContext original = branching._originalContext;
                    if (branching._createdContext != null)
                    {
                        return ChoiceContextKind.Hook;
                    }
                    if (!original.OwnerId.HasValue || !Versions.HasActionType(original) || chooser == null || chooser.NetId == original.OwnerId)
                    {
                        context = original;
                        continue;
                    }
                    return ChoiceContextKind.Hook;
                }
                default:
                    return ChoiceContextKind.Other;
            }
        }
        return ChoiceContextKind.Other;
    }

    private static void SetPrefs(SelectionPrompt p, CardSelectorPrefs prefs)
    {
        p.HasPrefs = true;
        p.Prefs = prefs;
        p.ExpectMin = prefs.MinSelect;
        p.ExpectMax = prefs.MaxSelect;
    }

    // -----------------------------------------------------------------------------------------------------
    //  Prefixes (parameter names must equal the game's parameter names)
    // -----------------------------------------------------------------------------------------------------

    private static void PreChooseACard(PlayerChoiceContext context, IReadOnlyList<CardModel> cards, Player player, bool canSkip, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.ChooseACardScreen, player, out __state);
            p.Kind = CardSelectKind.ChooseACard;
            p.CanSkip = canSkip;
            p.GivenCards = cards;
            p.ExpectMin = 0; // the selector is asked for (0, 1) whatever canSkip is
            p.ExpectMax = 1;
            SetContext(p, context, null);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreSimpleGridForRewards(PlayerChoiceContext context, List<CardCreationResult> cards, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.SimpleGridForRewards, player, out __state);
            p.Kind = CardSelectKind.SimpleGridRewards;
            p.GivenResults = cards;
            SetPrefs(p, prefs);
            SetContext(p, context, null);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreSimpleGrid(PlayerChoiceContext context, IReadOnlyList<CardModel> cardsIn, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.SimpleGrid, player, out __state);
            p.Kind = CardSelectKind.SimpleGrid;
            p.GivenCards = cardsIn;
            SetPrefs(p, prefs);
            SetContext(p, context, null);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreCombatPile(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.CombatPile, player, out __state);
            p.Kind = CardSelectKind.CombatPile;
            p.Pile = pile;
            p.PileType = pile?.Type;
            SetPrefs(p, prefs);
            SetContext(p, context, null);
            p.AwaitingInner = CardSelectEntry.CombatPileFiltered;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreCombatPileFiltered(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.CombatPileFiltered, player, out __state);
            p.Kind = CardSelectKind.CombatPile;
            p.Pile = pile;
            p.PileType = pile?.Type;
            // The 4-argument overload passes a constant "accept all" lambda; only a caller-supplied filter counts.
            p.HasFilter = filter != null && p.Entry == CardSelectEntry.CombatPileFiltered;
            p.Filter = p.HasFilter ? filter : null;
            SetPrefs(p, prefs);
            SetContext(p, context, null);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static Dictionary<Type, AbstractModel>? _modelsByType;

    private static Dictionary<Type, AbstractModel> ModelsByType()
    {
        if (_modelsByType != null)
        {
            return _modelsByType;
        }
        Dictionary<Type, AbstractModel> map = new Dictionary<Type, AbstractModel>();
        foreach (AbstractModel m in ModelDb.All)
        {
            if (m is RelicModel or EventModel or CardModel or PowerModel or PotionModel)
            {
                map.TryAdd(m.GetType(), m);
            }
        }
        _modelsByType = map;
        return map;
    }

    /// <summary>
    /// Best-effort source model attribution for FromDeck* overloads (which take no PlayerChoiceContext / source argument):
    /// walks the live call stack unwrapping async/closure compiler types to find the calling Relic/Event/Card/Power/Potion,
    /// stopping early if a RestSiteOption / MerchantEntry / Reward frame sits between it and CardSelectCmd, with a final
    /// fallback to the active EventRoom's EventModel.
    /// </summary>
    private static AbstractModel? InferDeckSourceModel(Player? player, AbstractModel? hint = null)
    {
        if (hint != null)
        {
            return hint;
        }
        try
        {
            Dictionary<Type, AbstractModel> models = ModelsByType();
            StackFrame[] frames = new StackTrace(false).GetFrames();
            for (int i = 0; i < frames.Length; i++)
            {
                Type? t = frames[i].GetMethod()?.DeclaringType;
                if (t == null)
                {
                    continue;
                }
                while (t.DeclaringType != null)
                {
                    t = t.DeclaringType;
                }
                if (t == typeof(SelectionCapture) || t == typeof(CardSelectCmd))
                {
                    continue;
                }
                if (typeof(RestSiteOption).IsAssignableFrom(t) || typeof(MerchantEntry).IsAssignableFrom(t) || typeof(Reward).IsAssignableFrom(t))
                {
                    return null;
                }
                if (models.TryGetValue(t, out AbstractModel? found))
                {
                    return found;
                }
            }
            if (player?.RunState?.CurrentRoom is EventRoom)
            {
                EventModel? ev = RunManager.Instance?.EventSynchronizer?.GetEventForPlayer(player);
                if (ev != null)
                {
                    return ev;
                }
            }
        }
        catch
        {
            // Never disrupt a selection prompt if stack/event inspection fails.
        }
        return null;
    }

    private static void PreDeckForUpgrade(Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckForUpgrade, player, out __state);
            p.Kind = CardSelectKind.DeckUpgrade;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckForTransformation(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckForTransformation, player, out __state);
            p.Kind = CardSelectKind.DeckTransform;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            p.CardToTransformation = cardToTransformation;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player, cardToTransformation?.Target as AbstractModel);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckForEnchantment(Player player, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantment, player, out __state);
            p.Kind = CardSelectKind.DeckEnchant;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            p.Enchantment = enchantment;
            p.EnchantmentAmount = amount;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player) ?? enchantment;
            p.AwaitingInner = CardSelectEntry.DeckForEnchantmentFiltered;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckForEnchantmentFiltered(Player player, EnchantmentModel enchantment, int amount, Func<CardModel?, bool>? additionalFilter, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantmentFiltered, player, out __state);
            p.Kind = CardSelectKind.DeckEnchant;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            p.Enchantment = enchantment;
            p.EnchantmentAmount = amount;
            p.HasFilter = additionalFilter != null;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player) ?? enchantment;
            p.AwaitingInner = CardSelectEntry.DeckForEnchantmentCards;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckForEnchantmentCards(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            // This overload has no player argument: the chooser is the owner of the cards (cards[0].Owner).
            Player? owner = cards != null && cards.Count > 0 ? cards[0].Owner : null;
            SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantmentCards, owner, out __state);
            p.Kind = CardSelectKind.DeckEnchant;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            p.Enchantment = enchantment;
            p.EnchantmentAmount = amount;
            p.GivenCards = cards;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(owner) ?? enchantment;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckForRemoval(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckForRemoval, player, out __state);
            p.Kind = CardSelectKind.DeckRemoval;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            p.HasFilter = filter != null;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player);
            p.AwaitingInner = CardSelectEntry.DeckGeneric;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreDeckGeneric(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.DeckGeneric, player, out __state);
            if (p.Entry == CardSelectEntry.DeckGeneric)
            {
                p.Kind = CardSelectKind.DeckGeneric;
                p.HasFilter = filter != null;
            }
            p.Filter = filter;
            p.SortingOrder = sortingOrder;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
            SetPrefs(p, prefs);
            p.SourceModel ??= InferDeckSourceModel(player);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreHand(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.Hand, player, out __state);
            if (p.Entry == CardSelectEntry.Hand)
            {
                p.Kind = CardSelectKind.Hand;
            }
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
            p.HasFilter = filter != null;
            p.Filter = filter;
            SetPrefs(p, prefs); // the wrapper's prefs plus ShouldGlowGold
            SetContext(p, context, source);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreHandForDiscard(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.HandForDiscard, player, out __state);
            p.Kind = CardSelectKind.HandDiscard;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
            p.HasFilter = filter != null;
            p.Filter = filter;
            SetPrefs(p, prefs);
            SetContext(p, context, source);
            p.AwaitingInner = CardSelectEntry.Hand;
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }

    private static void PreHandForUpgrade(PlayerChoiceContext context, Player player, AbstractModel source, out SelectionScope __state)
    {
        if (!Begin(out __state))
        {
            return;
        }
        try
        {
            SelectionPrompt p = Enter(CardSelectEntry.HandForUpgrade, player, out __state);
            p.Kind = CardSelectKind.HandUpgrade;
            p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
            p.ExpectMin = 1;
            p.ExpectMax = 1;
            SetContext(p, context, source);
            Guard.Fine(Place);
        }
        catch (Exception e)
        {
            Fault(ref __state, e);
        }
    }
}
