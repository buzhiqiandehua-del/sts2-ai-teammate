using System;

namespace SpireNet.Brain;

/// <summary>Places in <see cref="MapWalk.Node"/>: what the ways from a place on the map to the boss can bring. The place itself counts too.</summary>
internal static class Way
{
    internal const int MostElites = 0, MostCampfires = 1, MostShops = 2, MostUnknown = 3, MostQuests = 4, MostFights = 5, // on the way that has the most of them
        CampfireFirst = 6,  // 1 if a way reaches a campfire before it meets an elite
        FewestElites = 7,   // on the way that avoids them best
        ToElite = 8, ToCampfire = 9, ToShop = 10, ToQuest = 11, // steps to the nearest one, 0 = here; MapWalk.Far = none ahead
        Length = 12;
}

/// <summary>
/// Looks ahead on the map. Every place starts with what it holds itself; then, 16 times, every place looks at the places directly behind it and takes over
/// the best they know, so after round n it knows all ways of n steps. An act has at most 16 steps to the boss.
/// All places of a round look at the state after the round before (that is why there are two copies).
/// </summary>
internal sealed class MapWalk
{
    /// <summary>"There is none": more than any number of steps on a map.</summary>
    internal const float Far = 32f;

    private const int Rounds = 16, Counted = 6; // the first six numbers are counted in the same way
    private const int Forward = 0;              // every link is listed twice, forward and backward; only forward counts here
    private const int HereNow = 3, CanGoNext = 1; // state of a place
    private const int QuestFlag = 1;

    private readonly int _elite, _campfire, _shop, _unknown, _monster; // numbers of the kinds of places
    private float[] _now = Array.Empty<float>(), _before = Array.Empty<float>(), _holds = Array.Empty<float>(); // Way.Length numbers per token
    private bool[] _goesOn = Array.Empty<bool>(), _nextToMe = Array.Empty<bool>(), _reachable = Array.Empty<bool>();
    private int[] _places = Array.Empty<int>(); // the tokens that are places on the map
    private int _count;
    private bool _standSomewhere;

    internal MapWalk(Func<string, string, int> id)
    {
        int Place(string name) => Facts.Named(id, "enum:MapPointType", name);
        (_elite, _campfire, _shop, _unknown, _monster) = (Place("Elite"), Place("RestSite"), Place("Shop"), Place("Unknown"), Place("Monster"));
    }

    /// <summary>Is there a map in this question? In fights there is none.</summary>
    internal bool Any => _count > 0;

    /// <summary>The twelve numbers of a place, see <see cref="Way"/>.</summary>
    internal ReadOnlySpan<float> Node(int token) => _now.AsSpan(token * Way.Length, Way.Length);

    /// <summary>Can the players choose this place now?</summary>
    internal bool Reachable(int token) => _reachable[token];

    /// <summary>It can be chosen although no path leads there from where the players stand: that costs a use of the winged boots.</summary>
    internal bool NeedsFlight(int token) => _reachable[token] && _standSomewhere && !_nextToMe[token];

    internal void Run(RowEncoder q)
    {
        Collect(q);
        if (_count == 0)
        {
            return;
        }
        Follow(q);
        // Nothing has changed: then the rounds that are left would change nothing either
        for (int round = 0; round < Rounds && LookAhead(q); round++)
        {
        }
    }

    /// <summary>The places and what each of them holds.</summary>
    private void Collect(RowEncoder q)
    {
        if (_places.Length < q.Tokens)
        {
            int room = 2 * q.Tokens;
            (_places, _goesOn, _nextToMe, _reachable) = (new int[room], new bool[room], new bool[room], new bool[room]);
            (_now, _before, _holds) = (new float[room * Way.Length], new float[room * Way.Length], new float[room * Way.Length]);
        }
        Array.Clear(_goesOn, 0, q.Tokens);
        Array.Clear(_nextToMe, 0, q.Tokens);
        Array.Clear(_reachable, 0, q.Tokens);
        _count = 0;
        _standSomewhere = false;
        for (int i = 0; i < q.Tokens; i++)
        {
            if (q.Types[i] != Kind.MapNode)
            {
                continue;
            }
            ReadOnlySpan<short> r = q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width);
            int type = r[Slot.MapType];
            _places[_count++] = i;
            _reachable[i] = r[Slot.MapState] == CanGoNext;
            _standSomewhere |= r[Slot.MapState] == HereNow;

            bool elite = type == _elite, campfire = type == _campfire, shop = type == _shop, quest = (r[Slot.MapFlags] & QuestFlag) != 0;
            Span<float> holds = _holds.AsSpan(i * Way.Length, Way.Length);
            holds[Way.MostElites] = Is(elite);
            holds[Way.MostCampfires] = Is(campfire);
            holds[Way.MostShops] = Is(shop);
            holds[Way.MostUnknown] = Is(type == _unknown);
            holds[Way.MostQuests] = Is(quest);
            holds[Way.MostFights] = Is(elite || type == _monster);
            holds[Way.CampfireFirst] = Is(campfire);
            holds[Way.FewestElites] = Is(elite);
            holds[Way.ToElite] = elite ? 0f : Far;
            holds[Way.ToCampfire] = campfire ? 0f : Far;
            holds[Way.ToShop] = shop ? 0f : Far;
            holds[Way.ToQuest] = quest ? 0f : Far;
            holds.CopyTo(_now.AsSpan(i * Way.Length));
        }
    }

    /// <summary>Which places have a way on, and which lie directly behind the place the players stand on.</summary>
    private void Follow(RowEncoder q)
    {
        for (int e = 0; e < q.EdgeCount; e++)
        {
            int from = q.Edges[3 * e], to = q.Edges[3 * e + 1];
            if (q.Edges[3 * e + 2] == Forward)
            {
                _goesOn[from] = true;
                _nextToMe[to] |= q.Raw[from * RowEncoder.Width + Slot.MapState] == HereNow;
            }
        }
    }

    /// <summary>One round; false if no place learned anything new.</summary>
    private bool LookAhead(RowEncoder q)
    {
        (_now, _before) = (_before, _now);
        for (int n = 0; n < _count; n++) // first: nothing known about the places behind
        {
            Span<float> best = _now.AsSpan(_places[n] * Way.Length, Way.Length);
            best[..Way.FewestElites].Clear();
            best[Way.FewestElites..].Fill(Far);
        }
        for (int e = 0; e < q.EdgeCount; e++)
        {
            if (q.Edges[3 * e + 2] != Forward)
            {
                continue;
            }
            Span<float> best = _now.AsSpan(q.Edges[3 * e] * Way.Length, Way.Length);
            ReadOnlySpan<float> behind = _before.AsSpan(q.Edges[3 * e + 1] * Way.Length, Way.Length);
            for (int k = 0; k < Way.FewestElites; k++)
            {
                best[k] = Math.Max(best[k], behind[k]);
            }
            for (int k = Way.FewestElites; k < Way.Length; k++)
            {
                best[k] = Math.Min(best[k], behind[k]);
            }
        }
        bool news = false;
        for (int n = 0; n < _count; n++)
        {
            int at = _places[n] * Way.Length;
            Span<float> way = _now.AsSpan(at, Way.Length);
            ReadOnlySpan<float> holds = _holds.AsSpan(at, Way.Length);
            for (int k = 0; k < Counted; k++)
            {
                way[k] += holds[k];
            }
            bool elite = holds[Way.MostElites] > 0f, campfire = holds[Way.MostCampfires] > 0f;
            way[Way.CampfireFirst] = campfire ? 1f : elite ? 0f : way[Way.CampfireFirst];
            way[Way.FewestElites] = holds[Way.FewestElites] + (_goesOn[_places[n]] ? way[Way.FewestElites] : 0f);
            for (int k = Way.ToElite; k < Way.Length; k++)
            {
                way[k] = holds[k] == 0f ? 0f : Math.Min(way[k] + 1f, Far);
            }
            news |= !way.SequenceEqual(_before.AsSpan(at, Way.Length));
        }
        return news;
    }

    private static float Is(bool yes) => yes ? 1f : 0f;
}
