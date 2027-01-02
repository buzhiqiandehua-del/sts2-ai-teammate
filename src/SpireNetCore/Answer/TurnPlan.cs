// The order of the turn.
#nullable disable
using System;
using System.IO;

namespace SpireNet.Brain;

/// <summary>
/// The chance, for every action, that its card or potion is still used before the turn ends: a very small network on top of the numbers the big one has for
/// that action. It fits only the network it was taught with. Another one gives numbers that look right and are wrong, so without a match there is no plan.
/// </summary>
internal sealed class TurnPlan
{
    /// <summary>From here on a card counts as "played this turn". Comes with the numbers, because it was found on the same games.</summary>
    internal readonly float Least;

    internal readonly int Width; // numbers per action
    private readonly int _inside, _stride;
    private readonly float[] _scale, _shift;
    private readonly Linear _in, _out;
    private readonly Team _alone = new Team(0); // too little work to share
    private float[] _x = Array.Empty<float>(), _y = Array.Empty<float>(), _z = Array.Empty<float>();

    /// <summary>The plan for this network; null, and the reason, when there is none.</summary>
    internal static TurnPlan For(NetFile net, NetFile side, out string why)
    {
        why = Fits(net, side, "plan.network", "order of the turn");
        return why == null ? new TurnPlan(side) : null;
    }

    /// <summary>Was a part of the second file made for this network? Null: yes; otherwise the reason why the part stays off.</summary>
    internal static string Fits(NetFile net, NetFile side, string mark, string part)
    {
        return !side.Has(mark) ? $"{part}: off, the file has no numbers for it"
            : !net.Has("network") ? $"{part}: off, the file with the network does not say which network it is"
            : net.Int("network") != side.Int(mark) ? $"{part}: off, its numbers belong to another network"
            : null;
    }

    private TurnPlan(NetFile f)
    {
        (Width, _inside) = (f.Int("plan.width"), f.Int("plan.inside"));
        _scale = f.F("plan.norm.weight", Width).ToArray();
        _shift = f.F("plan.norm.bias", Width).ToArray();
        _in = new Linear(f.F("plan.a.weight", _inside, Width), f.F("plan.a.bias", _inside), _inside, Width);
        _out = new Linear(f.F("plan.b.weight", 1, _inside), f.F("plan.b.bias", 1), 1, _inside);
        _stride = (_inside + Kernels.Strip - 1) / Kernels.Strip * Kernels.Strip; // Linear writes whole strips
        Least = f.F("plan.least", 1)[0];
    }

    /// <param name="rows">what goes into the network's last step, Width numbers for every action</param>
    internal void Chances(float[] rows, int actions, float[] to)
    {
        if (rows.Length < actions * Width || to.Length < actions)
        {
            throw new InvalidDataException($"order of the turn: {rows.Length} numbers for {actions} actions of {Width}");
        }
        if (_z.Length < actions * Kernels.Strip)
        {
            (_x, _y, _z) = (new float[2 * actions * Width], new float[2 * actions * _stride], new float[2 * actions * Kernels.Strip]);
        }
        for (int i = 0; i < actions; i++)
        {
            Kernels.Norm(ref rows[i * Width], ref _x[i * Width], Width, ref _scale[0], ref _shift[0]);
        }
        _in.Apply(_alone, _x, 0, Width, actions, _y, 0, _stride);
        for (int i = 0; i < actions * _stride; i++)
        {
            _y[i] /= 1f + MathF.Exp(-_y[i]); // SiLU
        }
        _out.Apply(_alone, _y, 0, _stride, actions, _z, 0, Kernels.Strip);
        for (int i = 0; i < actions; i++)
        {
            to[i] = 1f / (1f + MathF.Exp(-_z[i * Kernels.Strip]));
        }
    }
}
