// What the mod gets to know.
#nullable disable
using System.Collections.Generic;

namespace SpireNet.Brain;

/// <summary>What the network says to one question. Made on the background thread, read on the game's main thread, never changed afterwards.</summary>
internal sealed class Answer
{
    /// <summary>The step number of the question, so that the mod can tell whether the answer belongs to what is on the screen.</summary>
    internal int Step = -1;

    /// <summary>The network's first choice, a row of the table of actions; -1: nothing could be said.</summary>
    internal int Row = -1;

    /// <summary>Event whose best option brings a curse for certain: the best option without one. -1: nothing to change.</summary>
    internal int NoCurseRow = -1;

    /// <summary>The likely rows, the best first; behind them rows that are unlikely now but will probably still be used this turn.</summary>
    internal readonly List<(int Row, float P)> Top = new List<(int Row, float P)>();

    /// <summary>The network's own chance that the run is won. WinCurve turns it into the number that is shown.</summary>
    internal float Win = float.NaN;

    /// <summary>For every entry of Top: the chance that this card or potion is still used before the turn ends. Null: there is no turn plan for this network.</summary>
    internal float[] Plan;

    /// <summary>Card reward and upgrades as people who won choose: chance, and at rewards the share of losing and of winning players. Null: another kind of question.</summary>
    internal List<(int Row, float P, float Lost, float Won)> Winners;

    /// <summary>Card reward, one card to upgrade or to remove: win chance lost against the best option (0.01 = one point). Null: another kind of question.</summary>
    internal List<(int Row, float Below)> Points;
}
