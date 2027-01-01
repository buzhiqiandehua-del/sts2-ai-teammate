// The input modules: Joining them.
#nullable disable
using System;

namespace SpireNet.Brain;

/// <summary>
/// Joins the three input modules: each fills its columns of the sheet, then every number that is not 0 adds its share to the 384 numbers of its row,
/// and the sums of the question add theirs to the row of the whole question, once before the first layer and once behind the last.
/// </summary>
internal sealed class Mechs : IExtra
{
    private readonly Facts _facts;
    private readonly RelicMech _relics;
    private readonly ClassMech _class;
    private readonly TacticalMech _tactics;
    private readonly float[] _rows, _before, _after; // one line of d numbers per column of the sheet
    private readonly int _d;

    /// <summary>The numbers of the last question, for checks.</summary>
    internal Sheet Last { get; } = new Sheet();

    /// <param name="f">the network file</param>
    /// <param name="id">looks a name of the game up: id("power", "DOOM_POWER"); -1 when the game does not have it</param>
    internal Mechs(NetFile f, Func<string, string, int> id)
    {
        Slot.Check(f);
        _d = f.Int("d");
        (_facts, _relics, _class, _tactics) = (new Facts(id), new RelicMech(f, id), new ClassMech(f, id), new TacticalMech(f, id));
        _rows = ByColumn(f.F("mech.rows", _d, Sheet.Columns), Sheet.Columns);
        _before = ByColumn(f.F("mech.before", _d, Sheet.Sums), Sheet.Sums);
        _after = ByColumn(f.F("mech.after", _d, Sheet.Sums), Sheet.Sums);
    }

    public void Rows(RowEncoder q, float[] x, float[] before, float[] after)
    {
        Write(q);
        for (int i = 0; i < q.Rows; i++)
        {
            Add(Last.Row(i), _rows, x, i * _d);
        }
        Add(Last.Sum, _before, before, 0);
        Add(Last.Sum, _after, after, 0);
    }

    /// <summary>Only the sheet, without the network behind it.</summary>
    internal void Write(RowEncoder q)
    {
        Last.Begin(q.Rows);
        _facts.Read(q);
        _relics.Fill(q, _facts, Last);
        _class.Fill(q, _facts, Last);
        _tactics.Fill(q, _facts, Last);
    }

    // The other two places where the big network's modules step in; these three modules have nothing to say there
    public void Owners(RowEncoder q, float[] own)
    {
    }

    public void Tokens(RowEncoder q, float[] vars, float[] tokens, float[] after)
    {
    }

    /// <summary>Nearly all numbers are 0, so adding up the lines of the others is far quicker than the full product.</summary>
    private void Add(ReadOnlySpan<float> numbers, float[] lines, float[] to, int at)
    {
        for (int k = 0; k < numbers.Length; k++)
        {
            if (numbers[k] != 0f)
            {
                Kernels.AddScaled(ref lines[k * _d], numbers[k], ref to[at], _d);
            }
        }
    }

    /// <summary>The file holds d rows of columns; here the d numbers of one column have to lie side by side.</summary>
    private float[] ByColumn(ReadOnlySpan<float> w, int columns)
    {
        float[] turned = new float[w.Length];
        for (int row = 0; row < _d; row++)
        {
            for (int k = 0; k < columns; k++)
            {
                turned[k * _d + row] = w[row * columns + k];
            }
        }
        return turned;
    }
}
