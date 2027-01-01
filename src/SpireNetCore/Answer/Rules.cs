// The rules that stand between the network and the star.
#nullable disable
using System;
using System.Collections.Generic;
using SpireHost.Obs.Schema;
using T = SpireHost.Obs.Schema.T;

namespace SpireNet.Brain;

/// <summary>What the training forbade although the game allows it, and the best option of an event that brings no curse.</summary>
internal sealed class Rules
{
    /// <summary>Options that bring a curse for certain. Without them 253 of 300 test runs with two players were won, with them 259: no difference that could be
    /// measured, so the player may choose (setting "no curses").</summary>
    private static readonly string[] CurseOptions =
    {
        "THIS_OR_THAT.pages.INITIAL.options.ORNATE", "SUNKEN_TREASURY.pages.INITIAL.options.SECOND_CHEST",
        "WATERFALL_OF_OBVIOUS_SECRETS.pages.ENTER.options.BEAT_UP", "WELLSPRING.pages.INITIAL.options.BATHE",
        "SHRINE_OF_THE_WARLORD.pages.INITIAL.options.TAKE_WINGS", "WUPPY_IN_TROUBLE.pages.INITIAL.options.HELP_IMMEDIATELY",
        "PUNCH_OFF.pages.INITIAL.options.NAB", "TRIAL.pages.NOBLE.options.INNOCENT", "CRYSTAL_SPHERE.pages.INITIAL.options.PAYMENT_PLAN",
        "LUMINOUS_CHOIR.pages.INITIAL.options.REACH_INTO_THE_FLESH", "MUSEUM_OF_TORTURE.pages.DISPLAY.options.TAKE",
        "LOST_WISP.pages.INITIAL.options.CLAIM", "REFLECTIONS.pages.INITIAL.options.SHATTER", "UNREST_SITE.pages.INITIAL.options.REST",
        "FIELD_OF_MAN_SIZED_HOLES.pages.INITIAL.options.RESIST", "GRAVE_OF_THE_FORGOTTEN.pages.INITIAL.options.CONFRONT",
        "THERMAE_NONUPEIPE.pages.INITIAL.options.DRINK_WATERS", "TRIAL.pages.MERCHANT.options.GUILTY", "TRIAL.pages.MERCHANT.options.INNOCENT",
        "TRIAL.pages.NONDESCRIPT.options.GUILTY", "TRIAL.pages.NONDESCRIPT.options.INNOCENT", "SPIRALING_WHIRLPOOL.pages.INITIAL.options.REACH_IN",
    };

    private static readonly string[] CurseRelics = { "CURSED_PEARL", "NEOWS_BONES", "CALLING_BELL" };

    /// <summary>Enchantments every further card gains from.</summary>
    private static readonly string[] FreeEnchantments = { "SHARP", "ADROIT" };

    /// <summary>Relics that do something with every card that comes into the deck, and with gold: on a list of rewards they are taken first.</summary>
    private static readonly string[] BeforeCards = { "BOOK_OF_FIVE_RINGS", "LUCKY_FYSH", "MOLTEN_EGG", "TOXIC_EGG", "FROZEN_EGG", "FRESNEL_LENS" }, BeforeGold = { "BOWLER_HAT", "DRAGON_FRUIT" };

    private const int MostClosed = 6; // so many actions could be closed at once while the network was taught

    private const int Unknown = 1; // the number of every name the list of names does not have

    private readonly HashSet<int> _curseOptions, _curseRelics, _freeEnchantments, _beforeCards, _beforeGold, _cardRewards, _goldRewards, _relicRewards, _noGold;

    /// <param name="id">number of a name: id("relic", "CALLING_BELL")</param>
    internal Rules(Func<string, string, int> id)
    {
        HashSet<int> Numbers(string kind, string[] names)
        {
            var numbers = new HashSet<int>();
            foreach (string name in names)
            {
                // a name that a later version of the game dropped must not stand for everything unknown
                if (id(kind, name) is > Unknown and var number)
                {
                    numbers.Add(number);
                }
            }
            return numbers;
        }
        _curseOptions = Numbers("event_option_key", CurseOptions);
        _curseRelics = Numbers("relic", CurseRelics);
        _freeEnchantments = Numbers("enchantment", FreeEnchantments);
        (_beforeCards, _beforeGold, _noGold) = (Numbers("relic", BeforeCards), Numbers("relic", BeforeGold), Numbers("relic", new[] { "ECTOPLASM" }));
        const string rewards = "enum:RewardType";
        (_cardRewards, _goldRewards, _relicRewards) = (Numbers(rewards, new[] { "Card", "SpecialCard" }), Numbers(rewards, new[] { "Gold" }), Numbers(rewards, new[] { "Relic" }));
    }

    /// <summary>
    /// Sets the score of forbidden actions to minus infinity. Two are forbidden where a card of the deck is upgraded or enchanted: "back" (while it
    /// learned, the network could open and leave such a screen for ever) and stopping before all cards of a free enchantment are chosen. On a list of rewards: see <see cref="RelicFirst"/>.
    /// </summary>
    internal void Forbid(Question q, Span<float> scores)
    {
        if (q.Global(Gl.Kind) == Prompt.Reward)
        {
            RelicFirst(q, scores);
            return;
        }
        int what = q.Global(Gl.KindSub);
        if (q.Global(Gl.Kind) != Prompt.CardSelect || q.Global(Gl.InCombat) != 0 || what != Prompt.DeckUpgrade && what != Prompt.DeckEnchant)
        {
            return;
        }
        // one action has to stay, whatever the rules say; "back" goes first
        int left = scores.Length - Forbid(q, scores, Move.Cancel, scores.Length);
        if (what == Prompt.DeckEnchant && q.Global(Gl.SelMax) > 1 && q.Global(Gl.SelCount) < q.Global(Gl.SelMax) && IsFreeEnchantment(q))
        {
            Forbid(q, scores, Move.Confirm, left);
        }
    }

    /// <summary>A list of rewards with a relic that changes every card (or all gold) one gets: the cards (the gold) wait until it is taken. Not when nothing else would be left.</summary>
    private void RelicFirst(Question q, Span<float> scores)
    {
        bool noGold = false, cardRelic = false, goldRelic = false;
        for (int i = 0; i < q.Rows(T.Relics); i++)
        {
            ReadOnlySpan<int> r = q.Row(T.Relics, i);
            noGold |= r[RelicC.Zone] == ItemZone.Owned && r[RelicC.Seat] == q.Seat && _noGold.Contains(r[RelicC.RelicId]);
        }
        var cards = new List<int>();
        var gold = new List<int>();
        for (int i = 0; i < scores.Length; i++)
        {
            if (!q.Is(i, Move.ChooseOption) || q.Action(i)[ActionC.SrcTable] != T.Options)
            {
                continue;
            }
            ReadOnlySpan<int> o = q.Row(T.Options, q.Action(i)[ActionC.SrcRow]);
            if (o[OptionC.Kind] != OptionKind.RewardItem || (o[OptionC.Flags] & (OptionFlag.Locked | OptionFlag.WasChosen)) != 0)
            {
                continue;
            }
            int key = o[OptionC.KeyId];
            if (_cardRewards.Contains(key))
            {
                cards.Add(i);
            }
            else if (_goldRewards.Contains(key))
            {
                gold.Add(i);
            }
            else if (_relicRewards.Contains(key) && o[OptionC.RefTable] == T.Relics && q.Row(T.Relics, o[OptionC.RefRow]) is var relic && relic[RelicC.Zone] == ItemZone.Offer)
            {
                cardRelic |= _beforeCards.Contains(relic[RelicC.RelicId]);
                goldRelic |= _beforeGold.Contains(relic[RelicC.RelicId]);
            }
        }
        var closed = new List<int>();
        closed.AddRange(cardRelic ? cards : new List<int>());
        closed.AddRange(goldRelic && !noGold ? gold : new List<int>());
        if (closed.Count >= scores.Length)
        {
            return;
        }
        for (int i = 0; i < closed.Count && i < MostClosed; i++)
        {
            scores[closed[i]] = float.NegativeInfinity;
        }
    }

    /// <summary>Forbids all actions of one sort, unless nothing else is left. Returns how many.</summary>
    private static int Forbid(Question q, Span<float> scores, int move, int left)
    {
        int count = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            count += q.Action(i)[ActionC.Verb] == move ? 1 : 0;
        }
        if (count >= left)
        {
            return 0;
        }
        for (int i = 0; i < scores.Length; i++)
        {
            scores[i] = q.Action(i)[ActionC.Verb] == move ? float.NegativeInfinity : scores[i];
        }
        return count;
    }

    private bool IsFreeEnchantment(Question q)
    {
        if (_freeEnchantments.Contains(q.Global(Gl.SelEnchantId)))
        {
            return true;
        }
        for (int i = 0; i < q.Rows(T.Cards); i++) // the screen shows what the cards will look like
        {
            ReadOnlySpan<int> c = q.Row(T.Cards, i);
            if (c[CardC.Zone] == Zone.Preview && _freeEnchantments.Contains(c[CardC.EnchantId]))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Event, and the network's best option brings a curse for certain: the best one that does not. Otherwise, or when all of them do, -1.</summary>
    internal int WithoutCurse(Question q, ReadOnlySpan<float> scores, int best)
    {
        if (q.Global(Gl.Kind) != Prompt.Event || best < 0 || !BringsCurse(q, best))
        {
            return -1;
        }
        int row = -1;
        for (int i = 0; i < scores.Length; i++)
        {
            if (float.IsFinite(scores[i]) && q.Is(i, Move.ChooseOption) && !BringsCurse(q, i) && (row < 0 || scores[i] > scores[row]))
            {
                row = i;
            }
        }
        return row;
    }

    private bool BringsCurse(Question q, int action)
    {
        if (!q.Is(action, Move.ChooseOption))
        {
            return false;
        }
        ReadOnlySpan<int> o = q.Row(T.Options, q.Action(action)[ActionC.SrcRow]);
        int relic = -1;
        if (o[OptionC.RefTable] == T.Relics) // the option shows a relic with a row of its own,
        {
            relic = q.Row(T.Relics, o[OptionC.RefRow])[RelicC.RelicId];
        }
        else if (o[OptionC.RefCnt] >= 1) // or only mentions one
        {
            ReadOnlySpan<int> r = q.Row(T.Refs, o[OptionC.RefOff]);
            relic = r[RefC.Category] == RefCategory.Relic ? r[RefC.VocabId] : -1;
        }
        return _curseOptions.Contains(o[OptionC.KeyId]) || _curseRelics.Contains(relic);
    }
}
