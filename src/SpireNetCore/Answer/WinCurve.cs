// The win chance that is shown.
#nullable disable
using System;
using System.Collections.Generic;

namespace SpireNet.Brain;

/// <summary>
/// The network's own win chance is too sure of itself. For every size of party a curve was fitted on finished games: chance = sigmoid(slope * x + offset), x the
/// logarithm of the network's odds, kept inside the range that occurred in those games. A curve belongs to one network. A size without a curve shows nothing.
/// </summary>
internal sealed class WinCurve
{
    private readonly Dictionary<int, (double Slope, double Offset, double Low, double High)> _curves = new Dictionary<int, (double Slope, double Offset, double Low, double High)>();

    /// <summary>Why there is no curve; null: there is one.</summary>
    internal readonly string Off;

    internal WinCurve(NetFile net, NetFile side)
    {
        Off = TurnPlan.Fits(net, side, "win.network", "win chance");
        for (int players = 1; Off == null && players <= 4; players++)
        {
            string name = "win." + players;
            if (side.Has(name))
            {
                ReadOnlySpan<float> f = side.F(name, 4);
                _curves[players] = (Exact(f[0]), Exact(f[1]), Exact(f[2]), Exact(f[3]));
            }
        }
    }

    /// <summary>The fitted numbers have at most five digits: decimal rounds to seven, so 0.7825f becomes 0.7825 again.</summary>
    private static double Exact(float f) => (double)(decimal)f;

    /// <param name="own">the logarithm of the network's own odds: log(p / (1 - p))</param>
    /// <returns>NaN when nothing is known for this number of players</returns>
    internal double Shown(double own, int players) =>
        _curves.TryGetValue(players, out var c) ? 1.0 / (1.0 + Math.Exp(-(c.Slope * Math.Clamp(own, c.Low, c.High) + c.Offset))) : double.NaN;
}
