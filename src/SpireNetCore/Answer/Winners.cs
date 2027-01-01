// Card rewards and upgrades the way people who win choose (the setting 高手风格).
#nullable disable
using System;
using System.Collections.Generic;
using SpireHost.Obs.Schema;

namespace SpireNet.Brain;

/// <summary>
/// Rates card rewards and upgrades in the style of people who won. Asked alone, the network of people copies what most players do, and most players lose. So at
/// a reward the difference between winning and losing players is taken several times over, and the opinion of the big network is added.
/// </summary>
internal sealed class Winners
{
    /// <summary>The numbers of a style; they come with the networks, because they were tried out together in whole games.</summary>
    private readonly struct Style
    {
        internal readonly double Push, Temperature, Own, Floor; // how far towards the winners; below 1 = sharper; weight of the big network; the least it can say

        internal Style(ReadOnlySpan<float> f) => (Push, Temperature, Own, Floor) = (f[0], f[1], f[2], f[3]);
    }

    private readonly PeopleNet _picks, _upgrades;
    private readonly Style _pickStyle, _upgradeStyle;
    private readonly int _skipKey;

    // work space, used again for every question
    private readonly List<int> _deck = new List<int>(), _relics = new List<int>(), _rows = new List<int>(), _same = new List<int>(), _cards = new List<int>();
    private readonly double[][] _answers = { new double[PeopleNet.Offer + 1], new double[PeopleNet.Offer + 1] };
    private double[] _lost = new double[8], _won = new double[8], _score = new double[8];

    internal Winners(NetFile side, Func<string, string, int> id)
    {
        _picks = new PeopleNet(side, "pick");
        _upgrades = new PeopleNet(side, "up");
        _pickStyle = new Style(side.F("pick.style", 4));
        _upgradeStyle = new Style(side.F("up.style", 4));
        _skipKey = id("card_reward_alt", "SKIP");
    }

    /// <summary>(action, chance, share of the losing players who take it, share of the winning ones); null when this is another kind of question.</summary>
    internal List<(int Row, float P, float Lost, float Won)> Rate(Question q, ReadOnlySpan<float> scores)
    {
        return q.Global(Gl.Kind) switch
        {
            Prompt.CardReward => Reward(q, scores),
            Prompt.CardSelect when q.Global(Gl.KindSub) == Prompt.DeckUpgrade && q.Global(Gl.SelCount) <= 0 => Upgrade(q, scores),
            _ => null,
        };
    }

    /// <summary>Deck and relics of the deciding seat, as far as the network knows them.</summary>
    private void Own(Question q, PeopleNet net)
    {
        q.Deck(_deck);
        q.Relics(_relics);
        Known(_deck, net.Cards);
        Known(_relics, net.Relics);
    }

    /// <summary>Drops what a later version of the game added.</summary>
    private static void Known(List<int> ids, int count) => ids.RemoveAll(id => id >= count);

    private static int CardId(Question q, int action, PeopleNet net)
    {
        int id = q.CardOf(action)[CardC.CardId];
        return id < net.Cards ? id : 1; // 1: the card without a name
    }

    private void Room(int options)
    {
        if (_score.Length < options)
        {
            (_lost, _won, _score) = (new double[2 * options], new double[2 * options], new double[2 * options]);
        }
    }

    private List<(int Row, float P, float Lost, float Won)> Reward(Question q, ReadOnlySpan<float> scores)
    {
        q.Offered(scores.Length, _rows);
        int cards = _rows.Count;
        if (cards == 0 || q.Character >= _picks.Characters)
        {
            return null;
        }
        Own(q, _picks);
        Room(cards + 1);
        // The network knows offers of three cards. Any other number goes in groups of three, the last one filled up from the front; "no card" is the mean of all groups.
        int groups = (cards + PeopleNet.Offer - 1) / PeopleNet.Offer;
        (_lost[cards], _won[cards]) = (0, 0);
        Span<int> offer = stackalloc int[PeopleNet.Offer];
        for (int g = 0; g < groups; g++)
        {
            for (int i = 0; i < offer.Length; i++)
            {
                offer[i] = CardId(q, _rows[(g * offer.Length + i) % cards], _picks);
            }
            for (int result = PeopleNet.Lost; result <= PeopleNet.Won; result++)
            {
                double[] a = _answers[result];
                _picks.Look(_deck, _relics, q.Character, q.Players, q.Act, q.Global(Gl.TotalFloor), result, offer);
                for (int i = 0; i < offer.Length; i++)
                {
                    a[i] = _picks.Card(offer[i], q.CardOf(_rows[(g * offer.Length + i) % cards])[CardC.UpgradeLevel] > 0);
                }
                a[offer.Length] = _picks.Nothing();
                Odds.LogSoftmax(a);
            }
            for (int i = 0; i < offer.Length; i++)
            {
                int card = (g * offer.Length + i) % cards;
                (_lost[card], _won[card]) = (_answers[PeopleNet.Lost][i], _answers[PeopleNet.Won][i]);
            }
            _lost[cards] += _answers[PeopleNet.Lost][offer.Length] / groups;
            _won[cards] += _answers[PeopleNet.Won][offer.Length] / groups;
        }
        int nothing = q.TakeNothing(scores.Length, _skipKey);
        if (nothing >= 0)
        {
            _rows.Add(nothing);
        }
        double all = Odds.LogSum(_rows, scores);
        for (int i = 0; i < _rows.Count; i++)
        {
            float own = scores[_rows[i]];
            _score[i] = (_lost[i] + _pickStyle.Push * (_won[i] - _lost[i])) / _pickStyle.Temperature
                + (double.IsNegativeInfinity(all) ? 0 // the big network says nothing about these options
                    : !float.IsFinite(own) ? double.NegativeInfinity // forbidden
                    : _pickStyle.Own * Math.Max(own - all, _pickStyle.Floor));
        }
        Odds.LogSoftmax(_score.AsSpan(0, _rows.Count));
        var rated = new List<(int Row, float P, float Lost, float Won)>(_rows.Count);
        for (int i = 0; i < _rows.Count; i++)
        {
            if (double.IsFinite(_score[i]))
            {
                rated.Add((_rows[i], (float)Math.Exp(_score[i]), (float)Math.Exp(_lost[i]), (float)Math.Exp(_won[i])));
            }
        }
        return rated;
    }

    /// <summary>One entry per different card, for its first row. Null also when the network would rather upgrade nothing.</summary>
    private List<(int Row, float P, float Lost, float Won)> Upgrade(Question q, ReadOnlySpan<float> scores)
    {
        _rows.Clear();
        int best = -1;
        for (int i = 0; i < scores.Length; i++)
        {
            if (!float.IsFinite(scores[i]))
            {
                continue;
            }
            best = best < 0 || scores[i] > scores[best] ? i : best;
            if (q.Is(i, Move.SelectCard))
            {
                _rows.Add(i);
            }
        }
        if (_rows.Count < 2 || q.Action(best)[ActionC.Verb] != Move.SelectCard || q.Character >= _upgrades.Characters)
        {
            return null;
        }
        Own(q, _upgrades);
        if (_deck.Count == 0) // no deck in the question: the cards on the screen are the best guess
        {
            foreach (int row in _rows)
            {
                _deck.Add(q.CardOf(row)[CardC.CardId]);
            }
            Known(_deck, _upgrades.Cards);
        }
        _cards.Clear();
        foreach (int row in _rows)
        {
            int card = CardId(q, row, _upgrades), at = _cards.BinarySearch(card);
            if (at < 0)
            {
                _cards.Insert(~at, card);
            }
        }
        Room(_cards.Count);
        _upgrades.Look(_deck, _relics, q.Character, q.Players, q.Act, q.Global(Gl.TotalFloor), PeopleNet.Won, default);
        double all = Odds.LogSum(_rows, scores);
        var rated = new List<(int Row, float P, float Lost, float Won)>(_cards.Count);
        for (int i = 0; i < _cards.Count; i++)
        {
            _same.Clear();
            foreach (int row in _rows)
            {
                if (CardId(q, row, _upgrades) == _cards[i])
                {
                    _same.Add(row);
                }
            }
            _score[i] = _upgrades.Card(_cards[i], false) / _upgradeStyle.Temperature
                + _upgradeStyle.Own * Math.Max(Odds.LogSum(_same, scores) - all, _upgradeStyle.Floor);
            rated.Add((_same[0], 0f, 0f, 0f)); // nobody counted how many people upgrade a card
        }
        Odds.LogSoftmax(_score.AsSpan(0, _cards.Count));
        for (int i = 0; i < rated.Count; i++)
        {
            rated[i] = (rated[i].Row, (float)Math.Exp(_score[i]), 0f, 0f);
        }
        return rated;
    }
}
