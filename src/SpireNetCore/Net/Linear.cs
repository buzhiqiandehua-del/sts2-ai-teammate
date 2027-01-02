// One matrix.
#nullable disable
using System;

namespace SpireNet.Brain;

/// <summary>What happens to the results of a matrix before anybody reads them. The numbers are those of the setting "act" in the file with the network.</summary>
internal enum Act
{
    None = 0,
    Relu = 1,
    Gelu = 2,
}

/// <summary>Work that can be cut into parts; every part may run on another thread, so no part may write where another one reads or writes.</summary>
internal abstract class Job
{
    /// <param name="part">0 .. parts - 1, each exactly once</param>
    /// <param name="worker">0 = the thread that asked, 1 .. = the helpers: the number of the work space this part may use</param>
    internal abstract void Part(int part, int worker);
}

/// <summary>
/// y = W x + b for many rows. W comes as [outputs][inputs], row by row, and is laid out once in strips of 16 outputs (Kernels).
/// The threads share the strips, not the rows: so every weight is fetched from the slow memory by one thread only and then used for all rows.
/// </summary>
internal sealed class Linear : Job
{
    private const int Parts = 24; // 2, 3, 4 and 6 threads share 24 parts evenly, 5 threads nearly
    internal readonly int In, Out;
    private readonly int _strips, _perPart;
    private readonly float[] _w, _b;

    // the order the threads are working on
    private float[] _x, _y;
    private int _x0, _sx, _rows, _y0, _sy;
    private Act _act;

    /// <param name="w">rowLength numbers for every output</param>
    /// <param name="b">one number for every output, or empty: no bias</param>
    /// <param name="first">first input that is taken over (the first matrix of the network is split into names and numbers)</param>
    /// <param name="rowLength">numbers per output in w; 0: as many as there are inputs</param>
    internal Linear(ReadOnlySpan<float> w, ReadOnlySpan<float> b, int outputs, int inputs, int first = 0, int rowLength = 0)
    {
        rowLength = rowLength == 0 ? inputs : rowLength;
        if (outputs < 1 || inputs < 1 || first < 0 || first + inputs > rowLength || w.Length != outputs * rowLength || !b.IsEmpty && b.Length != outputs)
        {
            throw new ArgumentException($"matrix {outputs} x {inputs} from {first} of {rowLength}: the table has {w.Length} weights and {b.Length} biases");
        }
        In = inputs;
        Out = outputs;
        _strips = (outputs + Kernels.Strip - 1) / Kernels.Strip;
        _perPart = Math.Max(1, _strips / Parts);
        _w = new float[_strips * Kernels.Strip * inputs]; // outputs that fill up the last strip stay 0
        _b = new float[_strips * Kernels.Strip];
        for (int o = 0; o < outputs; o++)
        {
            int to = o / Kernels.Strip * Kernels.Strip * inputs + o % Kernels.Strip;
            ReadOnlySpan<float> row = w.Slice(o * rowLength + first, inputs);
            for (int i = 0; i < row.Length; i++)
            {
                _w[to + i * Kernels.Strip] = row[i];
            }
            _b[o] = b.IsEmpty ? 0f : b[o];
        }
    }

    /// <summary>
    /// Rows y0, y0 + sy ... of y = act(this matrix times the rows x0, x0 + sx ... of x). In y every row needs room for Out rounded up to 16: that much is written.
    /// x and y must not overlap.
    /// </summary>
    internal void Apply(Team team, float[] x, int x0, int sx, int rows, float[] y, int y0, int sy, Act act = Act.None)
    {
        if (rows == 0)
        {
            return;
        }
        int wide = _strips * Kernels.Strip;
        // the only bounds check: behind it the loops read and write without one
        if (rows < 0 || x0 < 0 || y0 < 0 || rows > 1 && (sx < 0 || sy < wide) || x0 + (long)(rows - 1) * sx + In > x.Length || y0 + (long)(rows - 1) * sy + wide > y.Length)
        {
            throw new ArgumentException($"matrix {Out} x {In}: {rows} rows do not fit: from {x0} every {sx} of {x.Length}, to {y0} every {sy} of {y.Length}");
        }
        _x = x;
        _x0 = x0;
        _sx = sx;
        _rows = rows;
        _y = y;
        _y0 = y0;
        _sy = sy;
        _act = act;
        team.Run(this, (_strips + _perPart - 1) / _perPart, (long)rows * In * Out);
    }

    internal override void Part(int part, int worker)
    {
        int first = part * _perPart, end = Math.Min(_strips, first + _perPart);
        for (int s = first; s < end; s++)
        {
            Kernels.Rows(ref _x[_x0], _sx, ref _w[s * Kernels.Strip * In], Kernels.Strip, In, _rows, ref _y[_y0 + s * Kernels.Strip], _sy, ref _b[s * Kernels.Strip]);
        }
        if (_act == Act.None)
        {
            return;
        }
        // here and not behind the matrix: it is shared among the threads this way, and the numbers are still at hand
        int n = (end - first) * Kernels.Strip;
        for (int t = 0; t < _rows; t++)
        {
            ref float at = ref _y[_y0 + t * _sy + first * Kernels.Strip];
            if (_act == Act.Gelu)
            {
                Kernels.Gelu(ref at, n);
            }
            else
            {
                Kernels.Relu(ref at, n);
            }
        }
    }
}
