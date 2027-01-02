// The layers of the network.
#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SpireNet.Brain;

/// <summary>
/// The layers, nearly all of the computing time. One layer, for every token:
///   h += proj( attention( qkv( LN(h) * (1 + s1) + b1 ) ) )
///   h += ff2( act( ff1( LN(h) * (1 + s2) + b2 ) ) )          with s1, b1, s2, b2 = film(condition)
/// All sizes come from the file.
/// Keeps nothing from one question to the next except its work space, which grows and stays. One thread at a time; the helpers of the team are awake only in Run.
/// </summary>
internal sealed class Trunk
{
    private sealed class Layer
    {
        internal Linear Qkv, Proj, Widen, Narrow, Film; // qkv, proj, ff1, ff2, film
    }

    private readonly Team _team;
    private readonly int _d, _inside, _condition;
    private readonly Act _act;
    private readonly Layer[] _layers;
    private readonly Attention _attention;
    private readonly float[] _film;
    private float[] _a = Array.Empty<float>(), _b = Array.Empty<float>(), _qkv = Array.Empty<float>(), _wide = Array.Empty<float>();

    /// <summary>Called after every layer with its number and h; only for comparisons.</summary>
    internal Action<int, float[]> Watch;

    /// <summary>Reads the settings d, layers, heads, ff, condition, act and the tables blocks.0.qkv.weight .... Afterwards the file is no longer needed.</summary>
    internal Trunk(NetFile f, Team team)
    {
        _team = team;
        _d = f.Int("d");
        _inside = f.Int("ff");
        _condition = f.Int("condition");
        _act = (Act)f.Int("act");
        int layers = f.Int("layers"), heads = f.Int("heads"), d = _d;
        bool known = _act == Act.Relu || _act == Act.Gelu;
        if (!known || layers < 1 || heads < 1 || d < 16 || d % heads != 0 || d / heads % Kernels.Strip != 0 || _inside < 16 || _inside % Kernels.Strip != 0 || _condition < 1)
        {
            throw new InvalidDataException($"layers with sizes the loops do not know: d {d}, layers {layers}, heads {heads}, ff {_inside}, condition {_condition}, act {(int)_act} (1 = relu, 2 = gelu)");
        }
        Linear Load(string name, int outputs, int inputs) => new Linear(f.F(name + ".weight", outputs, inputs), f.F(name + ".bias", outputs), outputs, inputs);
        _layers = new Layer[layers];
        for (int i = 0; i < layers; i++)
        {
            string p = "blocks." + i + ".";
            _layers[i] = new Layer
            {
                Qkv = Load(p + "qkv", 3 * d, d),
                Proj = Load(p + "proj", d, d),
                Widen = Load(p + "ff1", _inside, d),
                Narrow = Load(p + "ff2", d, _inside),
                Film = Load(p + "film", 4 * d, _condition),
            };
        }
        _film = new float[4 * d];
        _attention = new Attention(d, heads, team.Workers);
    }

    /// <summary>All layers. h: one row of d numbers per token, changed in place; cond: the numbers of the condition (at least as many as film reads).</summary>
    internal void Run(float[] h, int tokens, float[] cond)
    {
        if (tokens < 1 || h.Length < (long)tokens * _d || cond.Length < _condition)
        {
            throw new ArgumentException($"layers: {tokens} tokens of {_d} numbers in {h.Length}, condition {cond.Length} of {_condition}");
        }
        Room(tokens);
        _team.Open(true);
        try
        {
            for (int i = 0; i < _layers.Length; i++)
            {
                Step(_layers[i], h, tokens, cond);
                Watch?.Invoke(i, h);
            }
        }
        finally
        {
            _team.Close();
        }
    }

    private void Room(int tokens)
    {
        if (_a.Length < tokens * _d)
        {
            int n = tokens + tokens / 2; // a longer position will come: grow with room to spare, not every time
            _a = new float[n * _d];
            _b = new float[n * _d];
            _qkv = new float[3 * n * _d];
            _wide = new float[n * _inside];
        }
    }

    private void Step(Layer l, float[] h, int tokens, float[] cond)
    {
        int d = _d;
        l.Film.Apply(_team, cond, 0, _condition, 1, _film, 0, 4 * d); // four rows of d numbers: s1, b1, s2, b2
        for (int i = 0; i < d; i++)
        {
            _film[i] += 1f;
            _film[2 * d + i] += 1f;
        }

        for (int t = 0; t < tokens; t++)
        {
            Kernels.Norm(ref h[t * d], ref _a[t * d], d, ref _film[0], ref _film[d]);
        }
        l.Qkv.Apply(_team, _a, 0, d, tokens, _qkv, 0, 3 * d);
        _attention.Apply(_team, _qkv, tokens, _a);
        l.Proj.Apply(_team, _a, 0, d, tokens, _b, 0, d);
        Kernels.AddScaled(ref _b[0], 1f, ref h[0], tokens * d);

        for (int t = 0; t < tokens; t++)
        {
            Kernels.Norm(ref h[t * d], ref _a[t * d], d, ref _film[2 * d], ref _film[3 * d]);
        }
        l.Widen.Apply(_team, _a, 0, d, tokens, _wide, 0, _inside, _act);
        l.Narrow.Apply(_team, _wide, 0, _inside, tokens, _b, 0, d);
        Kernels.AddScaled(ref _b[0], 1f, ref h[0], tokens * d);
    }

    /// <summary>
    /// For the loading ("Warm"): works out a made-up position with 2, 3 ... threads and keeps the number that was fastest (.NET knows only logical
    /// processors, not real cores, so it has to be tried). The first passes also make .NET translate the loops. Returns what was measured, for the log.
    /// </summary>
    internal string Tune(int tokens = 105, int passes = 3)
    {
        var h = new float[tokens * _d];
        var cond = new float[_condition];
        var text = new StringBuilder();
        double best = double.MaxValue;
        int keep = _team.Workers;
        for (int threads = Math.Min(2, _team.Workers); threads <= _team.Workers; threads++)
        {
            _team.Threads = threads;
            double ms = double.MaxValue;
            for (int p = threads <= 2 ? -1 : 0; p < passes; p++) // one pass more at the beginning: the first one is always slow
            {
                for (int i = 0; i < h.Length; i++)
                {
                    h[i] = (i * 31 % 97 - 48) / 28f; // made up: spread like the real numbers in front of the layers
                }
                long begin = Stopwatch.GetTimestamp();
                Run(h, tokens, cond);
                ms = Math.Min(ms, Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
            }
            text.Append(threads).Append(threads == 1 ? " thread " : " threads ").Append(ms.ToString("0.0")).Append(" ms, ");
            if (ms < best)
            {
                best = ms;
                keep = threads;
            }
        }
        _team.Threads = keep;
        return text.Append("kept ").Append(keep).ToString();
    }

    /// <summary>The attention of one layer, one part per head: every token reads all tokens.</summary>
    private sealed class Attention : Job
    {
        private readonly int _d, _heads, _n; // _n numbers per head
        private readonly float[][] _work; // one work space per thread
        private readonly float[] _zeros = new float[Kernels.Strip];
        private float[] _qkv, _to;
        private int _tokens;

        internal Attention(int d, int heads, int workers)
        {
            _d = d;
            _heads = heads;
            _n = d / heads;
            _work = new float[workers][];
            for (int i = 0; i < workers; i++)
            {
                _work[i] = Array.Empty<float>();
            }
        }

        /// <summary>qkv: per token d numbers of q (all heads side by side), then d of k, then d of v. to: d numbers per token, the heads side by side.</summary>
        internal void Apply(Team team, float[] qkv, int tokens, float[] to)
        {
            // the only bounds check: behind it the loops read and write without one
            if (tokens < 1 || qkv.Length < 3L * tokens * _d || to.Length < (long)tokens * _d || team.Workers > _work.Length)
            {
                throw new ArgumentException($"attention: {tokens} tokens of {_d} numbers, from {qkv.Length}, to {to.Length}, {team.Workers} threads with {_work.Length} work spaces");
            }
            int room = Kernels.HeadRoom(_n, tokens);
            for (int i = 0; i < _work.Length; i++)
            {
                if (_work[i].Length < room)
                {
                    _work[i] = new float[room + room / 2];
                }
            }
            _qkv = qkv;
            _tokens = tokens;
            _to = to;
            team.Run(this, _heads, 2L * tokens * tokens * _d);
        }

        internal override void Part(int part, int worker)
        {
            int at = part * _n;
            Kernels.Head(ref _qkv[at], ref _qkv[_d + at], ref _qkv[2 * _d + at], 3 * _d, _n, _tokens, ref _to[at], _d, _work[worker], _zeros);
        }
    }
}
