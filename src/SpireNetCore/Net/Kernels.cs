// The loops that take nearly all of the network's time.
#nullable disable
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace SpireNet.Brain;

/// <summary>
/// Managed code only: no pointers, no unsafe, nothing made at run time. These loops read and write WITHOUT bounds checks; whoever calls them checks the
/// sizes once, in front of the loop (Linear.Apply, and Attention.Apply in Trunk.cs).
///
/// A matrix is kept in strips of 16 outputs: strip s holds, input after input, the 16 weights [16 s .. 16 s + 15][input]. The innermost loop multiplies one
/// strip with a group of rows. There are two ways, and the processor decides: 6 rows with 12 sums of 8 numbers where it has AVX2 and FMA, otherwise 4 rows
/// with 16 sums of 4 numbers (NEON on Arm64, SSE on old processors). .NET knows the answer when it translates the loops, so asking costs nothing.
///
/// The small loops (Norm, Gelu ...) work on whole vectors of 4 or 8 numbers: their length n must be a multiple of 16.
/// </summary>
internal static class Kernels
{
    internal const int Strip = 16;

    // .NET would translate these loops quickly and badly at first and well only after many calls; this asks for the good translation at the first call
    private const MethodImplOptions Fast = MethodImplOptions.AggressiveOptimization;
    private const MethodImplOptions Inside = MethodImplOptions.AggressiveInlining;

    /// <summary>True: 256 bit with AVX2 and FMA. False: 128 bit, on Arm64 with NEON.</summary>
    internal static bool Wide => Vector256.IsHardwareAccelerated && Fma.IsSupported;

    /// <summary>Rows that are worked out together.</summary>
    internal static int Group => Wide ? 6 : 4;

    // ------------------------------------------------------------------------------------------------ matrix times rows

    /// <summary>
    /// One strip: y[t][0..15] = b[0..15] + sum over i of x[t][i] * w[i][0..15], for "rows" rows t and n inputs i.
    /// sx, sw, sy: how many numbers lie between the beginnings of two rows. x and y must not overlap.
    /// </summary>
    [MethodImpl(Fast)]
    internal static void Rows(ref float x, int sx, ref float w, int sw, int n, int rows, ref float y, int sy, ref float b)
    {
        int group = Group;
        if (rows < group)
        {
            for (int t = 0; t < rows; t++)
            {
                One(ref Unsafe.Add(ref x, t * sx), ref w, sw, n, ref Unsafe.Add(ref y, t * sy), ref b);
            }
            return;
        }
        for (int t = 0; t < rows; t += group)
        {
            // the last group overlaps the one before it and works out the same numbers once more: cheaper than a second loop for what is left over
            int at = Math.Min(t, rows - group);
            if (Wide)
            {
                Six(ref Unsafe.Add(ref x, at * sx), sx, ref w, sw, n, ref Unsafe.Add(ref y, at * sy), sy, ref b);
            }
            else
            {
                Four(ref Unsafe.Add(ref x, at * sx), sx, ref w, sw, n, ref Unsafe.Add(ref y, at * sy), sy, ref b);
            }
        }
    }

    /// <summary>Six rows with AVX2 and FMA: 12 sums, 2 vectors of weights and 1 of the input fill 15 of the 16 registers.</summary>
    [MethodImpl(Fast)]
    private static void Six(ref float x0, nint sx, ref float w, nint sw, nint n, ref float y, nint sy, ref float b)
    {
        ref float x1 = ref Unsafe.Add(ref x0, sx);
        ref float x2 = ref Unsafe.Add(ref x1, sx);
        ref float x3 = ref Unsafe.Add(ref x2, sx);
        ref float x4 = ref Unsafe.Add(ref x3, sx);
        ref float x5 = ref Unsafe.Add(ref x4, sx);
        ref float s = ref w;
        Vector256<float> a0 = Vector256.LoadUnsafe(ref b), b0 = Vector256.LoadUnsafe(ref b, 8);
        Vector256<float> a1 = a0, a2 = a0, a3 = a0, a4 = a0, a5 = a0;
        Vector256<float> b1 = b0, b2 = b0, b3 = b0, b4 = b0, b5 = b0;
        for (nint i = 0; i < n; i++)
        {
            Vector256<float> p = Vector256.LoadUnsafe(ref s), q = Vector256.LoadUnsafe(ref s, 8);
            Vector256<float> v = Vector256.Create(Unsafe.Add(ref x0, i));
            a0 = Fma.MultiplyAdd(v, p, a0);
            b0 = Fma.MultiplyAdd(v, q, b0);
            v = Vector256.Create(Unsafe.Add(ref x1, i));
            a1 = Fma.MultiplyAdd(v, p, a1);
            b1 = Fma.MultiplyAdd(v, q, b1);
            v = Vector256.Create(Unsafe.Add(ref x2, i));
            a2 = Fma.MultiplyAdd(v, p, a2);
            b2 = Fma.MultiplyAdd(v, q, b2);
            v = Vector256.Create(Unsafe.Add(ref x3, i));
            a3 = Fma.MultiplyAdd(v, p, a3);
            b3 = Fma.MultiplyAdd(v, q, b3);
            v = Vector256.Create(Unsafe.Add(ref x4, i));
            a4 = Fma.MultiplyAdd(v, p, a4);
            b4 = Fma.MultiplyAdd(v, q, b4);
            v = Vector256.Create(Unsafe.Add(ref x5, i));
            a5 = Fma.MultiplyAdd(v, p, a5);
            b5 = Fma.MultiplyAdd(v, q, b5);
            s = ref Unsafe.Add(ref s, sw);
        }
        Put(a0, b0, ref y);
        Put(a1, b1, ref Unsafe.Add(ref y, sy));
        Put(a2, b2, ref Unsafe.Add(ref y, 2 * sy));
        Put(a3, b3, ref Unsafe.Add(ref y, 3 * sy));
        Put(a4, b4, ref Unsafe.Add(ref y, 4 * sy));
        Put(a5, b5, ref Unsafe.Add(ref y, 5 * sy));
    }

    /// <summary>Four rows with 128 bit: 16 sums, 4 vectors of weights and 1 of the input, 21 of the 32 registers of Arm64.</summary>
    [MethodImpl(Fast)]
    private static void Four(ref float x0, nint sx, ref float w, nint sw, nint n, ref float y, nint sy, ref float bias)
    {
        ref float x1 = ref Unsafe.Add(ref x0, sx);
        ref float x2 = ref Unsafe.Add(ref x1, sx);
        ref float x3 = ref Unsafe.Add(ref x2, sx);
        ref float u = ref w;
        Vector128<float> a0 = Vector128.LoadUnsafe(ref bias), b0 = Vector128.LoadUnsafe(ref bias, 4);
        Vector128<float> c0 = Vector128.LoadUnsafe(ref bias, 8), d0 = Vector128.LoadUnsafe(ref bias, 12);
        Vector128<float> a1 = a0, a2 = a0, a3 = a0, b1 = b0, b2 = b0, b3 = b0;
        Vector128<float> c1 = c0, c2 = c0, c3 = c0, d1 = d0, d2 = d0, d3 = d0;
        for (nint i = 0; i < n; i++)
        {
            Vector128<float> p = Vector128.LoadUnsafe(ref u), q = Vector128.LoadUnsafe(ref u, 4);
            Vector128<float> r = Vector128.LoadUnsafe(ref u, 8), s = Vector128.LoadUnsafe(ref u, 12);
            Vector128<float> v = Vector128.Create(Unsafe.Add(ref x0, i));
            a0 = MulAdd(v, p, a0);
            b0 = MulAdd(v, q, b0);
            c0 = MulAdd(v, r, c0);
            d0 = MulAdd(v, s, d0);
            v = Vector128.Create(Unsafe.Add(ref x1, i));
            a1 = MulAdd(v, p, a1);
            b1 = MulAdd(v, q, b1);
            c1 = MulAdd(v, r, c1);
            d1 = MulAdd(v, s, d1);
            v = Vector128.Create(Unsafe.Add(ref x2, i));
            a2 = MulAdd(v, p, a2);
            b2 = MulAdd(v, q, b2);
            c2 = MulAdd(v, r, c2);
            d2 = MulAdd(v, s, d2);
            v = Vector128.Create(Unsafe.Add(ref x3, i));
            a3 = MulAdd(v, p, a3);
            b3 = MulAdd(v, q, b3);
            c3 = MulAdd(v, r, c3);
            d3 = MulAdd(v, s, d3);
            u = ref Unsafe.Add(ref u, sw);
        }
        Put(a0, b0, c0, d0, ref y);
        Put(a1, b1, c1, d1, ref Unsafe.Add(ref y, sy));
        Put(a2, b2, c2, d2, ref Unsafe.Add(ref y, 2 * sy));
        Put(a3, b3, c3, d3, ref Unsafe.Add(ref y, 3 * sy));
    }

    /// <summary>One row alone, when there are fewer rows than a group (the condition, the options of a small prompt). Here the processor waits for its own
    /// last sum, not for arithmetic, so 128 bit are as fast as 256 and one version does for both ways.</summary>
    [MethodImpl(Fast)]
    private static void One(ref float x, ref float w, nint sw, nint n, ref float y, ref float bias)
    {
        ref float u = ref w;
        Vector128<float> a = Vector128.LoadUnsafe(ref bias), b = Vector128.LoadUnsafe(ref bias, 4);
        Vector128<float> c = Vector128.LoadUnsafe(ref bias, 8), d = Vector128.LoadUnsafe(ref bias, 12);
        for (nint i = 0; i < n; i++)
        {
            Vector128<float> v = Vector128.Create(Unsafe.Add(ref x, i));
            a = MulAdd(v, Vector128.LoadUnsafe(ref u), a);
            b = MulAdd(v, Vector128.LoadUnsafe(ref u, 4), b);
            c = MulAdd(v, Vector128.LoadUnsafe(ref u, 8), c);
            d = MulAdd(v, Vector128.LoadUnsafe(ref u, 12), d);
            u = ref Unsafe.Add(ref u, sw);
        }
        Put(a, b, c, d, ref y);
    }

    /// <summary>a * b + c, in one step where the processor can do that.</summary>
    [MethodImpl(Inside)]
    private static Vector128<float> MulAdd(Vector128<float> a, Vector128<float> b, Vector128<float> c) =>
        AdvSimd.IsSupported ? AdvSimd.FusedMultiplyAdd(c, a, b) : Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : a * b + c;

    [MethodImpl(Inside)]
    private static void Put(Vector256<float> a, Vector256<float> b, ref float y)
    {
        a.StoreUnsafe(ref y);
        b.StoreUnsafe(ref y, 8);
    }

    [MethodImpl(Inside)]
    private static void Put(Vector128<float> a, Vector128<float> b, Vector128<float> c, Vector128<float> d, ref float y)
    {
        a.StoreUnsafe(ref y);
        b.StoreUnsafe(ref y, 4);
        c.StoreUnsafe(ref y, 8);
        d.StoreUnsafe(ref y, 12);
    }

    // ------------------------------------------------------------------------------------------------ small loops

    /// <summary>y += v * x</summary>
    [MethodImpl(Fast)]
    internal static void AddScaled(ref float x, float v, ref float y, int n)
    {
        nuint step = (nuint)Vector<float>.Count, end = (nuint)n;
        Vector<float> f = new Vector<float>(v);
        for (nuint i = 0; i < end; i += step)
        {
            Vector.StoreUnsafe(Vector.LoadUnsafe(ref x, i) * f + Vector.LoadUnsafe(ref y, i), ref y, i);
        }
    }

    /// <summary>y = (x - mean) / sqrt(variance + 0.00001) * scale + shift: PyTorch's LayerNorm. y may be x itself.</summary>
    [MethodImpl(Fast)]
    internal static void Norm(ref float x, ref float y, int n, ref float scale, ref float shift)
    {
        nuint step = (nuint)Vector<float>.Count, end = (nuint)n;
        Vector<float> s = Vector<float>.Zero;
        for (nuint i = 0; i < end; i += step)
        {
            s += Vector.LoadUnsafe(ref x, i);
        }
        Vector<float> mean = new Vector<float>(Vector.Sum(s) / n);
        s = Vector<float>.Zero;
        for (nuint i = 0; i < end; i += step)
        {
            Vector<float> e = Vector.LoadUnsafe(ref x, i) - mean;
            s += e * e;
        }
        Vector<float> r = new Vector<float>(1f / MathF.Sqrt(Vector.Sum(s) / n + 1e-5f));
        for (nuint i = 0; i < end; i += step)
        {
            Vector<float> e = (Vector.LoadUnsafe(ref x, i) - mean) * r;
            Vector.StoreUnsafe(e * Vector.LoadUnsafe(ref scale, i) + Vector.LoadUnsafe(ref shift, i), ref y, i);
        }
    }

    /// <summary>x = max(x, 0)</summary>
    [MethodImpl(Fast)]
    internal static void Relu(ref float x, int n)
    {
        nuint step = (nuint)Vector<float>.Count, end = (nuint)n;
        for (nuint i = 0; i < end; i += step)
        {
            Vector.StoreUnsafe(Vector.Max(Vector.LoadUnsafe(ref x, i), Vector<float>.Zero), ref x, i);
        }
    }

    /// <summary>
    /// x = x / (1 + exp(-2u)) with u = 0.7978845608 * (x + 0.044715 x^3). PyTorch's GELU in the tanh form is 0.5 x (1 + tanh(u)), and
    /// 0.5 (1 + tanh(u)) = 1 / (1 + exp(-2u)): the same numbers with one Exp instead of a tanh.
    /// </summary>
    [MethodImpl(Fast)]
    internal static void Gelu(ref float x, int n)
    {
        nuint step = (nuint)Vector<float>.Count, end = (nuint)n;
        Vector<float> one = Vector<float>.One, cube = new Vector<float>(0.044715f), factor = new Vector<float>(-2f * 0.7978845608f);
        for (nuint i = 0; i < end; i += step)
        {
            Vector<float> v = Vector.LoadUnsafe(ref x, i);
            Vector<float> e = Exp((v * v * cube * v + v) * factor);
            Vector.StoreUnsafe(v / (one + e), ref x, i);
        }
    }

    /// <summary>x = softmax(x) over n numbers; places behind the tokens hold minus infinity.</summary>
    [MethodImpl(Fast)]
    internal static void Softmax(ref float x, int n)
    {
        nuint step = (nuint)Vector<float>.Count, end = (nuint)n;
        Vector<float> m = new Vector<float>(float.NegativeInfinity), s = Vector<float>.Zero;
        for (nuint i = 0; i < end; i += step)
        {
            m = Vector.Max(m, Vector.LoadUnsafe(ref x, i));
        }
        float top = m[0];
        for (int j = 1; j < Vector<float>.Count; j++)
        {
            top = MathF.Max(top, m[j]);
        }
        m = new Vector<float>(top);
        for (nuint i = 0; i < end; i += step)
        {
            Vector<float> e = Exp(Vector.LoadUnsafe(ref x, i) - m);
            s += e;
            Vector.StoreUnsafe(e, ref x, i);
        }
        Vector<float> r = new Vector<float>(1f / Vector.Sum(s));
        for (nuint i = 0; i < end; i += step)
        {
            Vector.StoreUnsafe(Vector.LoadUnsafe(ref x, i) * r, ref x, i);
        }
    }

    /// <summary>
    /// e to the power of x, right to about two units in the last place, with x held within -50 .. 50. Both users add the result to 1 or to a sum of at least 1,
    /// where 2e-22 or 5e21 is as good as the exact number, and without the limits very small numbers would appear with which some processors are a hundred
    /// times slower. Written out here and not taken from .NET: Vector.Exp is a call to a method that .NET translates badly at first (VectorMath.ExpSingle of
    /// 9.0.23 is not marked for inlining), this one becomes a part of the loop.
    /// </summary>
    [MethodImpl(Inside)]
    private static Vector<float> Exp(Vector<float> x)
    {
        x = Vector.Min(Vector.Max(x, new Vector<float>(-50f)), new Vector<float>(50f));
        // x = n ln 2 + r with a whole number n. Adding 1.5 * 2^23 leaves no room for a fraction: the sum is rounded, and n stands in its lowest bits
        Vector<float> big = new Vector<float>(12582912f);
        Vector<float> sum = x * new Vector<float>(1.44269504f) + big;
        Vector<float> whole = sum - big;
        // ln 2 in two pieces, the first one short, so that whole * piece is exact
        Vector<float> r = x - whole * new Vector<float>(0.693359375f);
        r += whole * new Vector<float>(2.12194440e-4f);
        // e^r for r within -0.35 .. 0.35: the polynomial of the Cephes library
        Vector<float> p = new Vector<float>(1.9875691500e-4f);
        p = p * r + new Vector<float>(1.3981999507e-3f);
        p = p * r + new Vector<float>(8.3334519073e-3f);
        p = p * r + new Vector<float>(4.1665795894e-2f);
        p = p * r + new Vector<float>(1.6666665459e-1f);
        p = p * r + new Vector<float>(5.0000001201e-1f);
        p = p * r * r + r + Vector<float>.One;
        // times 2^n: n + 127 goes to the place of the exponent, everything above falls out at the top
        Vector<int> power = Vector.ShiftLeft(Vector.AsVectorInt32(sum) + new Vector<int>(127), 23);
        return p * Vector.AsVectorSingle(power);
    }

    // ------------------------------------------------------------------------------------------------ attention

    /// <summary>Numbers of work space one head needs.</summary>
    internal static int HeadRoom(int n, int tokens) => (2 * n + 6) * ((tokens + Strip - 1) / Strip * Strip);

    /// <summary>
    /// One head of the attention: y[t] = softmax over the tokens j of (q[t] . k[j] / sqrt(n)), times v[j]. q, k, v: the head's first number in the row of token 0,
    /// "row" numbers from token to token; n numbers per head, a multiple of 16. work: HeadRoom(n, tokens) numbers. zeros: 16 zeros.
    /// Every token is read by every other one; padding does not exist here, so there is no mask.
    /// </summary>
    [MethodImpl(Fast)]
    internal static void Head(ref float q, ref float k, ref float v, int row, int n, int tokens, ref float y, int sy, float[] work, float[] zeros)
    {
        if (tokens < 1 || n < 1 || n % Strip != 0 || work.Length < HeadRoom(n, tokens) || zeros.Length < Strip)
        {
            throw new ArgumentException($"attention: {tokens} tokens, {n} numbers per head, work space {work.Length} of {HeadRoom(n, tokens)}, zeros {zeros.Length}");
        }
        int strips = (tokens + Strip - 1) / Strip, wide = strips * Strip, group = Group;
        float scale = 1f / MathF.Sqrt(n);
        ref float kp = ref work[0]; // k as a matrix of [tokens][n] in strips of 16 tokens
        ref float vp = ref work[n * wide]; // v as a matrix of [n][tokens] in strips of 16 numbers
        ref float s = ref work[2 * n * wide]; // the scores of a few rows
        Array.Clear(work, (strips - 1) * Strip * n, Strip * n); // the last strip has places behind the last token
        for (int j = 0; j < tokens; j++)
        {
            ref float source = ref Unsafe.Add(ref k, j * row);
            ref float to = ref Unsafe.Add(ref kp, j / Strip * Strip * n + j % Strip);
            for (int i = 0; i < n; i++)
            {
                Unsafe.Add(ref to, i * Strip) = Unsafe.Add(ref source, i) * scale;
            }
            source = ref Unsafe.Add(ref v, j * row);
            for (int o = 0; o < n; o += Strip)
            {
                Copy16(ref Unsafe.Add(ref source, o), ref Unsafe.Add(ref vp, o * tokens + j * Strip));
            }
        }
        for (int t = 0; t < tokens; t += group)
        {
            int at = Math.Max(0, Math.Min(t, tokens - group)), rows = Math.Min(group, tokens - at);
            for (int p = 0; p < strips; p++)
            {
                Rows(ref Unsafe.Add(ref q, at * row), row, ref Unsafe.Add(ref kp, p * Strip * n), Strip, n, rows, ref Unsafe.Add(ref s, p * Strip), wide, ref zeros[0]);
            }
            for (int r = 0; r < rows; r++)
            {
                for (int j = tokens; j < wide; j++)
                {
                    Unsafe.Add(ref s, r * wide + j) = float.NegativeInfinity;
                }
                Softmax(ref Unsafe.Add(ref s, r * wide), wide);
            }
            for (int o = 0; o < n; o += Strip)
            {
                Rows(ref s, wide, ref Unsafe.Add(ref vp, o * tokens), Strip, tokens, rows, ref Unsafe.Add(ref y, at * sy + o), sy, ref zeros[0]);
            }
        }
    }

    [MethodImpl(Inside)]
    private static void Copy16(ref float source, ref float to) =>
        Put(Vector128.LoadUnsafe(ref source), Vector128.LoadUnsafe(ref source, 4), Vector128.LoadUnsafe(ref source, 8), Vector128.LoadUnsafe(ref source, 12), ref to);
}
