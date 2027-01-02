// One of the two small networks that learned from public runs of people.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;

namespace SpireNet.Brain;

/// <summary>
/// How much people like a card for this deck, these relics, this character, act and floor. The network was told of every run whether it was won, so it can be
/// asked twice: what do players take who lose, and what do those who win?
/// "pick" (card rewards) also sees the three offered cards and has a score for "no card"; "up" (upgrades) does not.
/// </summary>
internal sealed class PeopleNet
{
    internal const int Lost = 0, Won = 1;
    internal const int Offer = 3; // a card reward shows three cards
    private const int Seats = 5, Acts = 3, Results = 3; // rows of the small tables

    /// <summary>Cards, relics and characters it knows; names of later versions of the game have higher numbers.</summary>
    internal readonly int Cards, Relics, Characters;

    private readonly bool _seesOffer;
    private readonly int _d, _h;
    private readonly float[] _deckTable, _relicTable, _cardTable, _bias, _characterTable, _result, _seats, _acts;
    private readonly float _upgraded;
    private readonly Linear _context0, _context1, _key, _out0, _out1, _nothing;
    private readonly Team _alone = new Team(0); // too little work to share

    // the situation, worked out by Look
    private readonly float[] _in, _h0, _situation, _wanted, _deck;
    private readonly float[] _about, _o0, _one = new float[Kernels.Strip];
    private int _character;

    internal PeopleNet(NetFile f, string name)
    {
        int Size(string what) => f.Int(name + "." + what);
        float[] Rows(string table, int rows, int width) => f.F($"{name}.{table}.weight", rows, width).ToArray();
        Linear Matrix(string matrix, int outputs, int inputs) =>
            new Linear(f.F($"{name}.{matrix}.weight", outputs, inputs), f.F($"{name}.{matrix}.bias", outputs), outputs, inputs);

        (Cards, Relics, Characters, _d, _h) = (Size("cards"), Size("relics"), Size("characters"), Size("d"), Size("h"));
        if (_d % Kernels.Strip != 0 || _h % Kernels.Strip != 0)
        {
            throw new InvalidDataException($"{name}: width {_d} or {_h} is not a multiple of {Kernels.Strip}");
        }
        _seesOffer = f.Has(name + ".skip.weight");
        (_deckTable, _relicTable, _cardTable) = (Rows("deck", Cards, _d), Rows("relic", Relics, _d), Rows("card", Cards, _d));
        (_bias, _characterTable, _result) = (Rows("bias", Cards * Characters, 1), Rows("ch", Characters, _d), Rows("won", Results, _d));
        (_seats, _acts) = (Rows("np", Seats, _d), Rows("act", Acts, _d));
        int seen = (_seesOffer ? 6 : 5) * _d + 2;
        (_context0, _context1, _key) = (Matrix("ctx.0", _h, seen), Matrix("ctx.3", _h, _h), Matrix("key", _d, _h));
        (_out0, _out1) = (Matrix("out.0", _h, _h + 3 * _d), Matrix("out.3", 1, _h));
        if (_seesOffer)
        {
            _nothing = Matrix("skip", 1, _h);
            _upgraded = f.F(name + ".up", 1)[0];
        }
        (_in, _h0, _situation, _wanted, _deck) = (new float[seen], new float[_h], new float[_h], new float[_d], new float[_d]);
        (_about, _o0) = (new float[_h + 3 * _d], new float[_h]);
    }

    /// <summary>Takes in the situation; Card and Nothing then answer for it.</summary>
    /// <param name="offer">the cards on offer, for the network that sees them</param>
    internal void Look(List<int> deck, List<int> relics, int character, int players, int act, int floor, int result, ReadOnlySpan<int> offer)
    {
        Array.Clear(_in);
        int at = 0;
        foreach (int card in deck)
        {
            Add(_deckTable, card, 1f / 4, at);
        }
        _in.AsSpan(0, _d).CopyTo(_deck);
        at += _d;
        foreach (int relic in relics)
        {
            Add(_relicTable, relic, 1f / 3, at);
        }
        at += _d;
        Add(_characterTable, character, 1f, at);
        Add(_result, result, 1f, at);
        at += _d;
        Add(_seats, Math.Min(players, Seats - 1), 1f, at);
        at += _d;
        Add(_acts, act, 1f, at);
        at += _d;
        if (_seesOffer)
        {
            foreach (int card in offer)
            {
                Add(_cardTable, card, 1f / offer.Length, at);
            }
            at += _d;
        }
        (_in[at], _in[at + 1]) = (floor / 50f, deck.Count / 30f);
        Apply(_context0, _in, _h0);
        Gelu(_h0);
        Apply(_context1, _h0, _situation);
        Gelu(_situation);
        Apply(_key, _situation, _wanted);
        _character = character;
    }

    private void Add(float[] table, int row, float times, int at) => Kernels.AddScaled(ref table[row * _d], times, ref _in[at], _d);

    private void Apply(Linear matrix, float[] x, float[] y) => matrix.Apply(_alone, x, 0, matrix.In, 1, y, 0, y.Length);

    /// <summary>The score of one card: the logarithm of its chance, up to a number that is the same for all options.</summary>
    internal float Card(int card, bool upgraded)
    {
        ReadOnlySpan<float> c = _cardTable.AsSpan(card * _d, _d);
        _situation.CopyTo(_about, 0);
        c.CopyTo(_about.AsSpan(_h));
        for (int i = 0; i < _d; i++)
        {
            _about[_h + _d + i] = _wanted[i] * c[i]; // does the card have what the situation asks for,
            _about[_h + 2 * _d + i] = _deck[i] * c[i]; // and how does it go with the deck?
        }
        Apply(_out0, _about, _o0);
        Gelu(_o0);
        Apply(_out1, _o0, _one);
        return _one[0] + _bias[_character * Cards + card] + (upgraded ? _upgraded : 0f);
    }

    /// <summary>The score of "no card".</summary>
    internal float Nothing()
    {
        Apply(_nothing, _situation, _one);
        return _one[0];
    }

    /// <summary>x * (chance that a normally distributed number is below x). These two networks learned with the exact form, the big one with an approximation.</summary>
    private static void Gelu(float[] x)
    {
        for (int i = 0; i < x.Length; i++)
        {
            x[i] = (float)(x[i] * 0.5 * (1 + Erf(x[i] / Math.Sqrt(2))));
        }
    }

    /// <summary>The error function as a series without subtractions: 2 x / sqrt(pi) * exp(-x²) * (1 + 2x²/3 + (2x²)²/(3 * 5) + ...).</summary>
    private static double Erf(double x)
    {
        if (Math.Abs(x) > 5)
        {
            return Math.Sign(x); // nearer to 1 than a float can tell
        }
        double term = 1, sum = 1;
        for (int n = 3; term > 1e-12 * sum; n += 2)
        {
            term *= 2 * x * x / n;
            sum += term;
        }
        return 2 / Math.Sqrt(Math.PI) * x * Math.Exp(-x * x) * sum;
    }
}
