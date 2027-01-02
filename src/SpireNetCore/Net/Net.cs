// From the rows of a question to one score per option.
#nullable disable
using System;
using System.IO;

namespace SpireNet.Brain;

/// <summary>
/// The network for one question. In: the rows of RowEncoder. Out: a score for every option and the chance to win. The steps stand in the
/// order in which the network was taught: rows become vectors of d numbers; card numbers and children (powers, intents, forecasts ...) are added into the thing they belong to; what is left,
/// the tokens, goes through the layers (Trunk), where everything reads everything; at the end every option is judged by its own row and the tokens it names.
/// Which steps a network has is written in its file, not here. Keeps nothing from one question to the next except its work space, which grows and stays.
/// One thread at a time.
/// </summary>
internal sealed class Net
{
    private const int Strip = Kernels.Strip; // a matrix writes its results in strips of this many numbers
    private const int FirstSeat = 2; // tokens: GLOBAL, DECISION, then the players

    private readonly Team _team;
    private readonly IExtra _extra;
    private readonly Decoder _decoder;
    private readonly Trunk _trunk;
    private readonly Act _act;
    private readonly int _d, _e, _seat, _screenSlot, _edgeKind, _firstExtraKind;
    private readonly bool _edges, _areaDamage, _storedCards, _extraKinds;

    // tables that are looked up
    private readonly float[] _names, _columns, _kinds, _screens, _gate, _ascension, _players, _characters;
    private readonly float[] _inScale, _inShift, _outScale, _outShift, _ones, _zeros;
    private readonly float[] _planCondition, _planBefore, _planAfter; // constant rows, a rest of an older plan of the turn; null: the network has none
    private readonly float _mendGate;

    // matrices, by what they do
    private readonly Linear _nameMatrix, _related, _var1, _var2, _toTarget, _kid1, _kid2, _condition1, _condition2;
    private readonly Linear _optionRefs, _optionContext, _score1, _score2, _win1, _win2;

    // work space: _x all rows, _u tokens and children, _h tokens in the layers, _option options, _a and _b whatever a step needs
    private float[] _x = Array.Empty<float>(), _u = Array.Empty<float>(), _h = Array.Empty<float>(), _a = Array.Empty<float>(), _b = Array.Empty<float>();
    private float[] _option = Array.Empty<float>(), _tokensAfter = Array.Empty<float>(), _results = Array.Empty<float>();
    private readonly float[] _c, _before, _after, _context, _one = new float[Strip];

    /// <summary>Called with a name and the numbers of a stage; only for comparisons.</summary>
    internal Action<string, float[], int> Watch;

    /// <summary>After Score: d numbers for every option, just before they become a score. The plan of the turn reads them.</summary>
    internal float[] ActionRows => _option;

    /// <summary>Numbers per row.</summary>
    internal int Width => _d;

    /// <param name="f">the file with the network; not needed any more afterwards</param>
    /// <param name="extra">the input modules; null only for a network without them</param>
    internal Net(NetFile f, Team team, IExtra extra)
    {
        _team = team;
        _extra = extra;
        if (extra == null && f.Int("mechs") != 0)
        {
            throw new ArgumentException("this network was taught with input modules: without them its advice is wrong");
        }
        _decoder = new Decoder(f);
        _trunk = new Trunk(f, team);
        int d = _d = f.Int("d"), e = _e = f.Int("names"), kinds = f.Int("kinds"), columns = f.Int("columns"), c = f.Int("condition");
        if (c % Strip != 0)
        {
            throw new InvalidDataException($"a condition of {c} numbers: the loops need a multiple of {Strip}");
        }
        _act = (Act)f.Int("act");
        _seat = f.Int("seat");
        _screenSlot = f.Int("acts_slot");
        _edgeKind = f.Int("edge_kind");
        _firstExtraKind = f.Int("struct_ref");
        _edges = f.Int("edges") != 0;
        _areaDamage = f.Int("area_damage") != 0;
        _storedCards = f.Int("stored_cards") != 0;
        _extraKinds = f.Int("extra_kinds") != 0;

        Linear Load(string name, int outputs, int inputs, bool bias = true) =>
            new Linear(f.F(name + ".weight", outputs, inputs), bias ? f.F(name + ".bias", outputs) : default, outputs, inputs);

        // the first matrix is cut in two: names (all numbers of the sum count) and columns (only those that are not 0)
        _names = f.F("table", f.Int("name_rows"), e).ToArray();
        ReadOnlySpan<float> first = f.F("in_proj.weight", d, e + columns);
        _nameMatrix = new Linear(first, f.F("in_proj.bias", d), d, e, 0, e + columns);
        _columns = new float[_decoder.Columns * d];
        for (int o = 0; o < d; o++)
        {
            for (int i = 0; i < columns; i++)
            {
                _columns[i * d + o] = first[o * (e + columns) + e + i];
            }
        }
        int more = _decoder.Columns - columns;
        if (more > 0)
        {
            ReadOnlySpan<float> team4 = f.F("ms_missing", d, more);
            for (int o = 0; o < d; o++)
            {
                for (int i = 0; i < more; i++)
                {
                    _columns[(columns + i) * d + o] = team4[o * more + i];
                }
            }
        }
        _kinds = f.F("type_emb.weight", kinds, d).ToArray();
        _screens = f.F("coop_screen.weight", 16, d).ToArray();
        _gate = f.F("kid_gate", kinds).ToArray(); // 0 for children the network does not read
        _related = Load("link_rel", d, d, false);
        _toTarget = _areaDamage ? Load("to_target", d, d, false) : null;
        _var1 = Load("phi_var.1.0", d, d);
        _var2 = Load("phi_var.1.2", d, d);
        _kid1 = Load("phi_kid.1.0", d, d);
        _kid2 = Load("phi_kid.1.2", d, d);
        _ascension = f.F("cond_asc.weight", 16, c).ToArray();
        _players = f.F("cond_seats.weight", 5, c).ToArray();
        _characters = f.F("cond_char.weight", f.Int("characters"), c).ToArray();
        _condition1 = Load("cond_mlp.0", c, c);
        _condition2 = Load("cond_mlp.2", c, c);
        _inScale = f.F("in_norm.weight", d).ToArray();
        _inShift = f.F("in_norm.bias", d).ToArray();
        _outScale = f.F("out_norm.weight", d).ToArray();
        _outShift = f.F("out_norm.bias", d).ToArray();
        bool plan = f.Has("plan_c");
        _planCondition = plan ? f.F("plan_c", c).ToArray() : null;
        _planBefore = plan ? f.F("plan_g", d).ToArray() : null;
        _planAfter = plan ? f.F("plan_p", d).ToArray() : null;
        _mendGate = f.Has("mend_gate") ? f.F("mend_gate")[0] : 1f;
        _optionRefs = Load("act_refs", d, 3 * d, false);
        _optionContext = Load("act_ctx", d, d, false);
        _score1 = Load("act_score.1", d, d);
        _score2 = Load("act_score.3", 1, d, false);
        _win1 = Load("aux_head.1.0", d, d);
        _win2 = Load("aux_head.1.2", 1, d); // in training there were three outputs, the file holds only the first: the win of the run
        _ones = new float[d];
        _zeros = new float[d];
        Array.Fill(_ones, 1f);
        _c = new float[2 * c];
        _before = new float[d];
        _after = new float[d];
        _context = new float[d];
    }

    /// <summary>For the loading: finds the best number of threads (Trunk.Tune). Returns what was measured, for the log.</summary>
    internal string Tune() => _trunk.Tune();

    /// <summary>One score per option into "scores"; returns the network's number for "the team wins the run", before it becomes a chance: 1 / (1 + exp(-number)).</summary>
    internal float Score(RowEncoder q, float[] scores)
    {
        int d = _d, tokens = q.Tokens;
        if (scores.Length < q.Actions)
        {
            throw new ArgumentException($"{q.Actions} options, room for {scores.Length} scores");
        }
        Room(q);
        Project(q);
        Array.Clear(_before);
        Array.Clear(_after);
        _extra?.Rows(q, _x, _before, _after);
        Watch?.Invoke("rows", _x, q.Rows * d);
        _team.Open(true); // only now: during the modules, one thread's work, the helpers would wait for nothing
        try
        {
            Pool(q);
        }
        finally
        {
            _team.Close();
        }
        Array.Clear(_tokensAfter, 0, tokens * d);
        if (_extra != null)
        {
            Array.Copy(_x, (tokens + q.Kids) * d, _a, 0, q.Vars * d);
            _extra.Tokens(q, _a, _u, _tokensAfter);
        }
        Condition(q);

        for (int t = 0; t < tokens; t++)
        {
            Kernels.Norm(ref _u[t * d], ref _h[t * d], d, ref _inScale[0], ref _inShift[0]);
        }
        AddToGlobal(_planBefore);
        AddToGlobal(_before);
        Watch?.Invoke("before the layers", _h, tokens * d);
        _trunk.Run(_h, tokens, _c);
        for (int t = 0; t < tokens; t++)
        {
            Kernels.Norm(ref _h[t * d], ref _h[t * d], d, ref _outScale[0], ref _outShift[0]);
        }
        AddToGlobal(_planAfter);
        AddToGlobal(_after);
        if (_extra != null)
        {
            Kernels.AddScaled(ref _tokensAfter[0], 1f, ref _h[0], tokens * d);
        }

        Options(q, scores);
        Watch?.Invoke("options", _option, q.Actions * d);
        Kernels.Norm(ref _h[0], ref _a[0], d, ref _ones[0], ref _zeros[0]);
        _win1.Apply(_team, _a, 0, d, 1, _b, 0, d, _act);
        _win2.Apply(_team, _b, 0, d, 1, _one, 0, Strip);
        return _one[0];
    }

    private void Room(RowEncoder q)
    {
        int rows = q.Rows, options = q.Actions, step = Math.Max(rows, Math.Max(3 * options, q.EdgeCount));
        Grow(ref _x, rows * _d);
        Grow(ref _u, (q.Tokens + q.Kids) * _d);
        Grow(ref _h, q.Tokens * _d);
        Grow(ref _tokensAfter, q.Tokens * _d);
        Grow(ref _option, options * _d);
        Grow(ref _results, options * Strip);
        Grow(ref _a, step * _d);
        Grow(ref _b, step * _d);
    }

    /// <summary>A longer question will come: grow with room to spare, not every time.</summary>
    private static void Grow(ref float[] a, int n)
    {
        if (a.Length < n)
        {
            a = new float[n + n / 2];
        }
    }

    private void AddToGlobal(float[] row)
    {
        if (row != null)
        {
            Kernels.AddScaled(ref row[0], 1f, ref _h[0], _d);
        }
    }

    private void Add(float[] from, int row, float[] to, int toRow) => Kernels.AddScaled(ref from[row * _d], 1f, ref to[toRow * _d], _d);

    /// <summary>Every row becomes d numbers: names times matrix, plus its kind, plus its numbers times their columns; for a player also what he is looking at.</summary>
    private void Project(RowEncoder q)
    {
        int rows = q.Rows, d = _d;
        bool team = q.Cond[1] > 1;
        Array.Clear(_a, 0, rows * _e);
        for (int i = 0; i < rows; i++)
        {
            _decoder.Names(Known(q.Types[i]), q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width), _names, _e, ref _a[i * _e]);
        }
        _nameMatrix.Apply(_team, _a, 0, _e, rows, _x, 0, d);
        for (int i = 0; i < rows; i++)
        {
            int kind = Known(q.Types[i]);
            ReadOnlySpan<short> raw = q.Raw.AsSpan(i * RowEncoder.Width, RowEncoder.Width);
            Kernels.AddScaled(ref _kinds[kind * d], 1f, ref _x[i * d], d);
            _decoder.Numbers(kind, raw, team, _columns, d, ref _x[i * d]);
            int screen = kind == _seat ? raw[_screenSlot] >> 1 & 15 : 0;
            if (screen != 0) // 0: nothing special
            {
                Kernels.AddScaled(ref _screens[screen * d], 1f, ref _x[i * d], d);
            }
        }
    }

    /// <summary>The later kinds of rows (calculated tables and the like): a network without the setting "extra_kinds" leaves them to its modules.</summary>
    private int Known(int kind) => _extraKinds || kind < _firstExtraKind ? kind : 0;

    /// <summary>Links, card numbers and children go into the tokens and children (_u) and the options (_option).</summary>
    private void Pool(RowEncoder q)
    {
        int d = _d, tokens = q.Tokens, firstVar = tokens + q.Kids, firstOption = firstVar + q.Vars, all = firstOption + q.Actions;
        int[] rel = q.Rel;
        Array.Copy(_x, _u, firstVar * d);
        Array.Copy(_x, firstOption * d, _option, 0, q.Actions * d);

        // the row a token or a child is linked to: the card a card belongs to, the creature a player is, who gave a power
        int m = 0;
        for (int i = 0; i < firstVar; i++)
        {
            if (i < tokens && rel[3 * i] >= 0)
            {
                throw new InvalidDataException("a token with an owner: the network was never taught with one"); // in training there was a matrix for it, the file has none
            }
            int to = rel[3 * i + 1];
            if ((uint)to < (uint)all)
            {
                Array.Copy(_x, to * d, _a, m++ * d, d);
            }
        }
        _related.Apply(_team, _a, 0, d, m, _b, 0, d);
        m = 0;
        for (int i = 0; i < firstVar; i++)
        {
            if ((uint)rel[3 * i + 1] < (uint)all)
            {
                Add(_b, m++, _u, i);
            }
        }

        CardNumbers(q, firstVar, firstOption, all);
        _extra?.Owners(q, _u);
        Children(q, firstVar);
        if (_edges)
        {
            Ways(q);
        }
    }

    /// <summary>Card numbers (damage, block, ...) into the card or option they belong to; those of area damage also into every creature they hit.</summary>
    private void CardNumbers(RowEncoder q, int firstVar, int firstOption, int all)
    {
        int d = _d, m = 0;
        TwoLayers(_var1, _var2, _x, firstVar, q.Vars);
        for (int v = 0; v < q.Vars; v++)
        {
            int owner = q.Rel[3 * (firstVar + v)], target = q.Rel[3 * (firstVar + v) + 1];
            if ((uint)owner < (uint)firstVar)
            {
                Add(_b, v, _u, owner);
            }
            else if (owner >= firstOption && owner < all)
            {
                Add(_b, v, _option, owner - firstOption);
            }
            if (_areaDamage && (uint)target < (uint)q.Tokens)
            {
                Array.Copy(_b, v * d, _a, m * d, d);
                if ((uint)owner < (uint)all)
                {
                    Add(_x, owner, _a, m);
                }
                m++;
            }
        }
        if (m == 0)
        {
            return;
        }
        _toTarget.Apply(_team, _a, 0, d, m, _b, 0, d);
        m = 0;
        for (int v = 0; v < q.Vars; v++)
        {
            int target = q.Rel[3 * (firstVar + v) + 1];
            if ((uint)target < (uint)q.Tokens)
            {
                Add(_b, m++, _u, target);
            }
        }
    }

    /// <summary>Children into their tokens. First children of children, for example a card that a power has stored: all at once, from the numbers before.</summary>
    private void Children(RowEncoder q, int firstVar)
    {
        int tokens = q.Tokens;
        bool stored = false;
        for (int k = tokens; k < firstVar && !stored; k++)
        {
            stored = _storedCards && q.Rel[3 * k] >= tokens && q.Rel[3 * k] < firstVar;
        }
        if (stored) // seldom
        {
            Array.Copy(_u, tokens * _d, _x, tokens * _d, q.Kids * _d); // the numbers before
            for (int k = tokens; k < firstVar; k++)
            {
                int owner = q.Rel[3 * k];
                if (owner >= tokens && owner < firstVar)
                {
                    Add(_x, k, _u, owner);
                }
            }
        }
        TwoLayers(_kid1, _kid2, _u, tokens, q.Kids);
        for (int k = 0; k < q.Kids; k++)
        {
            int owner = q.Rel[3 * (tokens + k)], kind = q.Types[tokens + k];
            float gate = Known(kind) == kind ? _gate[kind] : 0f;
            if ((uint)owner < (uint)tokens && gate != 0f)
            {
                Kernels.AddScaled(ref _b[k * _d], gate, ref _u[owner * _d], _d);
            }
        }
    }

    /// <summary>The ways of the map: every place learns from the places it leads to and from those that lead to it.</summary>
    private void Ways(RowEncoder q)
    {
        int n = q.EdgeCount, d = _d;
        if (n == 0)
        {
            return;
        }
        for (int i = 0; i < n; i++)
        {
            Array.Copy(_x, q.Edges[3 * i + 1] * d, _a, i * d, d); // rows of tokens in _x are still as they came out of Rows
        }
        _related.Apply(_team, _a, 0, d, n, _b, 0, d);
        for (int i = 0; i < n; i++)
        {
            Kernels.AddScaled(ref _kinds[(_edgeKind + q.Edges[3 * i + 2]) * d], 1f, ref _b[i * d], d);
        }
        Array.Copy(_b, _a, n * d);
        NormInPlace(n);
        TwoMatrices(_kid1, _kid2, n);
        for (int i = 0; i < n; i++)
        {
            Add(_b, i, _u, q.Edges[3 * i]);
        }
    }

    /// <summary>_b = second * act(first * LN(rows of x))</summary>
    private void TwoLayers(Linear first, Linear second, float[] x, int from, int rows)
    {
        Array.Copy(x, from * _d, _a, 0, rows * _d);
        NormInPlace(rows);
        TwoMatrices(first, second, rows);
    }

    private void NormInPlace(int rows)
    {
        for (int i = 0; i < rows; i++)
        {
            Kernels.Norm(ref _a[i * _d], ref _a[i * _d], _d, ref _ones[0], ref _zeros[0]);
        }
    }

    private void TwoMatrices(Linear first, Linear second, int rows)
    {
        first.Apply(_team, _a, 0, _d, rows, _b, 0, _d, _act);
        Array.Copy(_b, _a, rows * _d);
        second.Apply(_team, _a, 0, _d, rows, _b, 0, _d);
    }

    /// <summary>Ascension, number of players and their characters become a few numbers (_c) that shift and stretch every layer.</summary>
    private void Condition(RowEncoder q)
    {
        int n = _condition1.In, present = 0;
        Array.Clear(_c);
        for (int s = 2; s < 6; s++)
        {
            int who = Math.Clamp(q.Cond[s], 0, _characters.Length / n - 1);
            if (who > 0)
            {
                present++;
                Kernels.AddScaled(ref _characters[who * n], 1f, ref _c[0], n);
            }
        }
        int ascension = Math.Min(q.Cond[0] & 255, 15), players = Math.Clamp(q.Cond[1], 0, 4);
        for (int i = 0; i < n; i++)
        {
            _c[i] = _ascension[ascension * n + i] + _players[players * n + i] + _c[i] / Math.Max(present, 1);
        }
        _condition1.Apply(_team, _c, 0, n, 1, _c, n, n, Act.Gelu); // GELU here also in the networks that have relu everywhere else
        _condition2.Apply(_team, _c, n, n, 1, _c, 0, n);
        if (_planCondition != null)
        {
            Kernels.AddScaled(ref _planCondition[0], 1f, ref _c[0], n);
        }
    }

    /// <summary>The score of an option: from its own row, the tokens it names (what is played, at whom, by which player) and GLOBAL.</summary>
    private void Options(RowEncoder q, float[] scores)
    {
        int d = _d, tokens = q.Tokens, options = q.Actions, first = 3 * (tokens + q.Kids + q.Vars);
        Array.Clear(_a, 0, 3 * options * d);
        for (int i = 0; i < 3 * options; i++)
        {
            int to = q.Rel[first + i];
            if ((uint)to >= (uint)tokens)
            {
                continue;
            }
            Array.Copy(_h, to * d, _a, i * d, d);
            if (i % 3 == 1 && _mendGate != 1f && to >= FirstSeat && to < FirstSeat + q.Cond[1])
            {
                for (int j = 0; j < d; j++) // healing a team-mate at a rest site: the only option whose target is a player and not a creature
                {
                    _a[i * d + j] *= _mendGate;
                }
            }
        }
        _optionRefs.Apply(_team, _a, 0, 3 * d, options, _b, 0, d);
        _optionContext.Apply(_team, _h, 0, d, 1, _context, 0, d);
        for (int i = 0; i < options; i++)
        {
            Add(_b, i, _option, i);
            Add(_context, 0, _option, i);
            Kernels.Norm(ref _option[i * d], ref _a[i * d], d, ref _ones[0], ref _zeros[0]);
        }
        _score1.Apply(_team, _a, 0, d, options, _b, 0, d, _act);
        _score2.Apply(_team, _b, 0, d, options, _results, 0, Strip);
        for (int i = 0; i < options; i++)
        {
            scores[i] = _results[i * Strip];
        }
    }
}
