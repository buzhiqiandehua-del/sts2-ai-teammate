// What a choice for the deck costs, in points of win chance.
#nullable disable
using System;
using System.Collections.Generic;
using System.Text.Json;
using SpireHost.Obs.Schema;

namespace SpireNet.Brain;

/// <summary>
/// Card rewards, one card to upgrade, one card to remove: how much win chance every option costs against the best one (0.01 = one point).
/// The network only says how likely it finds an option. What that is worth was measured on 104,914 simulated runs in which these choices were made at random; the
/// result is points.txt: a curve of straight pieces over the logarithm of that chance, by act, alone or with others, and small corrections for "no card" and for
/// single cards.
/// </summary>
internal sealed class CardPoints
{
    private const int Alone = 0, WithOthers = 1;
    private static readonly string[] Company = { "solo", "multi" }; // how the file calls them

    /// <summary>What was measured for one size of party. Arrays with three numbers go by act.</summary>
    private sealed class Measured
    {
        internal double[][] Slope; // [piece][act]
        internal double[] Upgrade, Removal; // by piece
        internal double[] NoCard; // for characters without numbers of their own
        internal double DeckSize; // "no card" is worth more or less in a deck that is larger than 25 cards
        internal readonly Dictionary<int, double[]> NoCardOf = new Dictionary<int, double[]>(); // by character
        internal readonly Dictionary<(int Character, int Card), double[]> Cards = new Dictionary<(int Character, int Card), double[]>();
    }

    private readonly double[][] _pieces; // from, to: logarithms of the chance
    private readonly Measured[] _measured = { new Measured(), new Measured() };
    private readonly int _skipKey;

    // work space, used again for every question
    private readonly List<int> _rows = new List<int>(), _same = new List<int>(), _deck = new List<int>();
    private readonly List<(int Row, double Worth)> _worth = new List<(int Row, double Worth)>();

    /// <param name="json">the text of points.txt</param>
    /// <param name="id">number of a name: id("card", "BASH")</param>
    internal CardPoints(string json, Func<string, string, int> id)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement file = doc.RootElement;
        _pieces = Table(file.GetProperty("pieces"));
        _skipKey = id("card_reward_alt", "SKIP");
        for (int k = Alone; k <= WithOthers; k++)
        {
            string company = Company[k];
            Measured m = _measured[k];
            m.Slope = Table(file.GetProperty("q").GetProperty(company));
            m.Upgrade = Numbers(file.GetProperty("upgrade").GetProperty(company));
            m.Removal = Numbers(file.GetProperty("removal").GetProperty(company));
            m.DeckSize = file.GetProperty("skip_size").GetProperty(company).GetDouble();
            foreach (JsonProperty character in file.GetProperty("skip").GetProperty(company).EnumerateObject())
            {
                if (character.Name == "OTHER")
                {
                    m.NoCard = Numbers(character.Value);
                }
                else
                {
                    m.NoCardOf[id("character", character.Name)] = Numbers(character.Value);
                }
            }
            if (file.TryGetProperty("cards", out JsonElement cards) && cards.TryGetProperty(company, out JsonElement characters))
            {
                foreach (JsonProperty character in characters.EnumerateObject())
                {
                    foreach (JsonProperty card in character.Value.EnumerateObject())
                    {
                        m.Cards[(id("character", character.Name), id("card", card.Name))] = Numbers(card.Value);
                    }
                }
            }
        }
    }

    private static double[] Numbers(JsonElement list)
    {
        var numbers = new double[list.GetArrayLength()];
        for (int i = 0; i < numbers.Length; i++)
        {
            numbers[i] = list[i].GetDouble();
        }
        return numbers;
    }

    private static double[][] Table(JsonElement list)
    {
        var rows = new double[list.GetArrayLength()][];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = Numbers(list[i]);
        }
        return rows;
    }

    /// <summary>(action, points below the best one) for every option that may be chosen; null when this is another kind of question.</summary>
    internal List<(int Row, float Below)> Rate(Question q, ReadOnlySpan<float> scores)
    {
        int what = q.Global(Gl.KindSub);
        return q.Global(Gl.Kind) switch
        {
            Prompt.CardReward => Reward(q, scores),
            Prompt.CardSelect when what is Prompt.DeckUpgrade or Prompt.DeckRemoval => OneOfTheDeck(q, scores, what == Prompt.DeckUpgrade),
            _ => null,
        };
    }

    private List<(int Row, float Below)> Reward(Question q, ReadOnlySpan<float> scores)
    {
        q.Offered(scores.Length, _rows);
        if (_rows.Count == 0)
        {
            return null;
        }
        int nothing = q.TakeNothing(scores.Length, _skipKey);
        if (nothing >= 0)
        {
            _rows.Add(nothing);
        }
        Measured m = _measured[q.Players < 2 ? Alone : WithOthers];
        int character = q.Character, act = q.Act;
        double all = Odds.LogSum(_rows, scores);
        _worth.Clear();
        foreach (int row in _rows)
        {
            if (!float.IsFinite(scores[row]))
            {
                continue;
            }
            double chance = scores[row] - all, worth = 0;
            for (int i = 0; i < _pieces.Length; i++)
            {
                worth += m.Slope[i][act] * Within(i, chance);
            }
            if (row == nothing)
            {
                q.Deck(_deck);
                worth += (m.NoCardOf.TryGetValue(character, out double[] own) ? own : m.NoCard)[act] + m.DeckSize * (_deck.Count / 25.0 - 1);
            }
            else if (m.Cards.TryGetValue((character, q.CardOf(row)[CardC.CardId]), out double[] correction))
            {
                worth += correction[act];
            }
            _worth.Add((row, worth));
        }
        return Below();
    }

    /// <summary>One card to upgrade or to remove. Equal cards are one option: their chances are added first.</summary>
    private List<(int Row, float Below)> OneOfTheDeck(Question q, ReadOnlySpan<float> scores, bool upgrade)
    {
        if (q.Global(Gl.SelMax) != 1 || q.Global(Gl.SelCount) > 0)
        {
            return null;
        }
        _rows.Clear();
        for (int i = 0; i < scores.Length; i++)
        {
            if (float.IsFinite(scores[i]) && q.Is(i, Move.SelectCard))
            {
                _rows.Add(i);
            }
        }
        if (_rows.Count < 2)
        {
            return null;
        }
        Measured m = _measured[q.Players < 2 ? Alone : WithOthers];
        double[] slope = upgrade ? m.Upgrade : m.Removal;
        double all = Odds.LogSum(_rows, scores);
        _worth.Clear();
        foreach (int row in _rows)
        {
            _same.Clear();
            ReadOnlySpan<int> card = q.CardOf(row);
            foreach (int other in _rows)
            {
                ReadOnlySpan<int> c = q.CardOf(other);
                if (c[CardC.CardId] == card[CardC.CardId] && c[CardC.UpgradeLevel] > 0 == card[CardC.UpgradeLevel] > 0)
                {
                    _same.Add(other);
                }
            }
            double chance = Odds.LogSum(_same, scores) - all, worth = 0;
            for (int i = 0; i < _pieces.Length; i++)
            {
                worth += slope[i] * Within(i, chance);
            }
            _worth.Add((row, worth));
        }
        return Below();
    }

    /// <summary>How far below its upper end a chance goes into a piece of the curve: 0 or less.</summary>
    private double Within(int piece, double chance) => Math.Clamp(chance, _pieces[piece][0], _pieces[piece][1]) - _pieces[piece][1];

    private List<(int Row, float Below)> Below()
    {
        if (_worth.Count == 0)
        {
            return null;
        }
        double best = double.NegativeInfinity;
        foreach ((_, double worth) in _worth)
        {
            best = Math.Max(best, worth);
        }
        var points = new List<(int Row, float Below)>(_worth.Count);
        foreach ((int row, double worth) in _worth)
        {
            points.Add((row, (float)(best - worth)));
        }
        return points;
    }
}
