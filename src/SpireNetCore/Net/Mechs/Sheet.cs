// The input modules: The paper they write on.
#nullable disable
using System;

namespace SpireNet.Brain;

/// <summary>
/// What the three input modules write down: 262 numbers for every row of the question (each kind of row has columns of its own, the rest stays 0)
/// and 147 numbers for the question as a whole.
/// </summary>
internal sealed class Sheet
{
    internal const int Columns = 262, Sums = 147;

    private float[] _cells = Array.Empty<float>();
    private int _rows;

    internal float[] Sum { get; } = new float[Sums];

    /// <summary>An empty sheet for a question with this many rows.</summary>
    internal void Begin(int rows)
    {
        if (_cells.Length < rows * Columns)
        {
            _cells = new float[(rows + rows / 2) * Columns]; // half as much again, so that a growing fight does not ask for memory every turn
        }
        _rows = rows;
        Array.Clear(_cells, 0, rows * Columns);
        Array.Clear(Sum);
    }

    internal void Set(int row, int column, float v) => _cells[row * Columns + column] = v;

    /// <summary>Same as <see cref="Set(int, int, float)"/> with 1 for yes and 0 for no.</summary>
    internal void Set(int row, int column, bool yes) => _cells[row * Columns + column] = yes ? 1f : 0f;

    /// <summary>Several columns side by side, for instance the fixed tags of a relic.</summary>
    internal void Set(int row, int column, ReadOnlySpan<float> values) => values.CopyTo(_cells.AsSpan(row * Columns + column, values.Length));

    internal ReadOnlySpan<float> Row(int row) => (uint)row < (uint)_rows ? _cells.AsSpan(row * Columns, Columns) : throw new ArgumentOutOfRangeException(nameof(row));
}
