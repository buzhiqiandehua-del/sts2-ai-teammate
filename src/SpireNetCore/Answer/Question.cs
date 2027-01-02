// Reading access to the tables of a question.
#nullable disable
using System;
using System.Collections.Generic;
using SpireHost.Obs.Schema;
using T = SpireHost.Obs.Schema.T;

namespace SpireNet.Brain;

/// <summary>Kinds of questions the rules look at (word KIND of the question), and for a choice of cards what is done with the card (KIND_SUB).</summary>
internal static class Prompt
{
    internal const int CardSelect = 3, Reward = 4, CardReward = 5, Event = 6;
    internal const int DeckUpgrade = 7, DeckEnchant = 9, DeckRemoval = 10;
}

/// <summary>What an action does (column VERB of the table of actions).</summary>
internal static class Move
{
    internal const int SelectCard = 7, Confirm = 8, Cancel = 9, ChooseOption = 11, PickOffer = 12;
}

/// <summary>The tables of one question as the encoder of the mod wrote them, for the few rules that look at them after the network. Nothing is copied.</summary>
internal readonly ref struct Question
{
    private readonly ReadOnlySpan<int> _w;

    internal Question(ReadOnlySpan<int> words) => _w = words;

    internal int Global(int column) => _w[SchemaV1.GlobalOffsetWords + column];

    /// <summary>One of the first 16 tables; its line in the directory is: number, rows, columns, place in bytes, checksum.</summary>
    internal int Rows(int table) => _w[SchemaV1.DirOffsetWords + SchemaV1.DirStride * table + 1];

    internal ReadOnlySpan<int> Row(int table, int row)
    {
        int line = SchemaV1.DirOffsetWords + SchemaV1.DirStride * table, columns = _w[line + 2];
        if ((uint)row >= (uint)_w[line + 1])
        {
            throw new ArgumentOutOfRangeException(nameof(row), $"table {table} has {_w[line + 1]} rows, asked for {row}");
        }
        return _w.Slice(_w[line + 3] / sizeof(int) + row * columns, columns);
    }

    internal ReadOnlySpan<int> Action(int action) => Row(T.Actions, action);

    /// <summary>The seat that has to decide, and its character.</summary>
    internal int Seat => Global(Gl.ActingSeat);

    internal int Character => Row(T.Seats, Seat)[SeatC.CharacterId];

    internal int Players => Rows(T.Seats);

    /// <summary>Act 0, 1, 2: everything that was measured by act knows three.</summary>
    internal int Act => Math.Clamp(Global(Gl.ActIndex), 0, 2);

    /// <summary>The card an action is about.</summary>
    internal ReadOnlySpan<int> CardOf(int action) => Row(T.Cards, Action(action)[ActionC.SrcRow]);

    /// <summary>Does this action do "move" with something that has a row of its own?</summary>
    internal bool Is(int action, int move)
    {
        ReadOnlySpan<int> a = Action(action);
        return a[ActionC.Verb] == move && a[ActionC.SrcRow] >= 0;
    }

    /// <summary>The offered cards of a card reward, also those that must not be taken.</summary>
    internal void Offered(int actions, List<int> to)
    {
        to.Clear();
        for (int i = 0; i < actions; i++)
        {
            if (Is(i, Move.PickOffer))
            {
                to.Add(i);
            }
        }
    }

    /// <summary>The action "take no card" of a card reward; -1: there is none.</summary>
    internal int TakeNothing(int actions, int skipKey)
    {
        for (int i = 0; i < actions; i++)
        {
            if (Is(i, Move.ChooseOption))
            {
                ReadOnlySpan<int> o = Row(T.Options, Action(i)[ActionC.SrcRow]);
                if (o[OptionC.Kind] == OptionKind.CardRewardAlt && o[OptionC.KeyId] == skipKey)
                {
                    return i;
                }
            }
        }
        return -1;
    }

    /// <summary>The deck of the deciding seat, every copy once.</summary>
    internal void Deck(List<int> cards)
    {
        cards.Clear();
        int seat = Seat;
        for (int i = 0; i < Rows(T.Cards); i++)
        {
            ReadOnlySpan<int> c = Row(T.Cards, i);
            if (c[CardC.Zone] == Zone.Deck && c[CardC.Seat] == seat)
            {
                for (int copies = Math.Max(c[CardC.Count], 1); copies > 0; copies--)
                {
                    cards.Add(c[CardC.CardId]);
                }
            }
        }
    }

    internal void Relics(List<int> relics)
    {
        relics.Clear();
        int seat = Seat;
        for (int i = 0; i < Rows(T.Relics); i++)
        {
            ReadOnlySpan<int> r = Row(T.Relics, i);
            if (r[RelicC.Seat] == seat)
            {
                relics.Add(r[RelicC.RelicId]);
            }
        }
    }
}

/// <summary>Chances kept as logarithms, the form in which the network gives them.</summary>
internal static class Odds
{
    /// <summary>log(sum of exp(score)) over some rows; forbidden rows count nothing; minus infinity when none is left.</summary>
    internal static double LogSum(List<int> rows, ReadOnlySpan<float> scores)
    {
        double top = double.NegativeInfinity, sum = 0;
        foreach (int r in rows)
        {
            top = float.IsFinite(scores[r]) ? Math.Max(top, scores[r]) : top;
        }
        foreach (int r in rows)
        {
            sum += float.IsFinite(scores[r]) ? Math.Exp(scores[r] - top) : 0;
        }
        return sum > 0 ? top + Math.Log(sum) : double.NegativeInfinity;
    }

    /// <summary>x = log(softmax(x))</summary>
    internal static void LogSoftmax(Span<double> x)
    {
        double top = double.NegativeInfinity, sum = 0;
        foreach (double v in x)
        {
            top = Math.Max(top, v);
        }
        foreach (double v in x)
        {
            sum += Math.Exp(v - top);
        }
        double all = top + Math.Log(sum);
        foreach (ref double v in x)
        {
            v -= all;
        }
    }
}
