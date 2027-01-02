// The files with the numbers of the network.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace SpireNet.Brain;

/// <summary>
/// The network as plain numbers. It comes in several parts, because a single file would be too large; each part is complete in itself: first line
/// "SPIRENET NUMBERS 1", then one line per setting ("set name value") and per table ("f32 name offset d0 d1 ..."), then "end"; the numbers follow at the next
/// multiple of 64, little-endian. Three kinds of tables: f32, i32 (whole numbers and yes / no) and f16 (half precision, unpacked when it is asked for).
/// Only needed while the network is built; afterwards nobody keeps it, and its memory is free again.
/// </summary>
internal sealed class NetFile
{
    private enum Kind
    {
        Float,
        Half,
        Whole,
    }

    private sealed record Table(Kind Kind, byte[] Part, int Start, int[] Shape, int Count);

    private readonly Dictionary<string, Table> _tables = new Dictionary<string, Table>();
    private readonly Dictionary<string, string> _settings = new Dictionary<string, string>();

    internal NetFile(params byte[][] parts)
    {
        foreach (byte[] part in parts)
        {
            Read(part);
        }
        // a part from another version, or one that was not copied, must not go unnoticed: "parts" says how many there are, and "id" has to be the same in all
        if (Has("parts") && Int("parts") != parts.Length)
        {
            throw new InvalidDataException($"the network has {Int("parts")} parts, not {parts.Length}");
        }
    }

    private void Read(byte[] bytes)
    {
        int at = 0;
        string Line()
        {
            int end = at < bytes.Length ? Array.IndexOf(bytes, (byte)'\n', at, Math.Min(400, bytes.Length - at)) : -1;
            if (end < 0)
            {
                throw new InvalidDataException("the file with the network has no proper beginning");
            }
            string s = Encoding.ASCII.GetString(bytes, at, end - at);
            at = end + 1;
            return s;
        }

        if (Line() != "SPIRENET NUMBERS 1")
        {
            throw new InvalidDataException("this is not a file with a network");
        }
        var found = new List<string[]>();
        for (string s = Line(); s != "end"; s = Line())
        {
            string[] w = s.Split(' ');
            if (w[0] != "set")
            {
                found.Add(w); // where the numbers begin is only known behind the last line
            }
            else if (!_settings.TryAdd(w[1], w[2]) && _settings[w[1]] != w[2])
            {
                throw new InvalidDataException($"the parts of the network do not belong together: {w[1]} is {_settings[w[1]]} and {w[2]}");
            }
        }
        int start = (at + 63) / 64 * 64;
        foreach (string[] w in found)
        {
            Kind kind = w[0] switch
            {
                "f32" => Kind.Float,
                "f16" => Kind.Half,
                "i32" => Kind.Whole,
                _ => throw new InvalidDataException($"unknown kind of table {w[0]}"),
            };
            int offset = Whole(w[2]);
            int[] shape = w.Skip(3).Select(Whole).ToArray();
            long count = shape.Aggregate(1L, static (a, b) => a * b);
            if (offset < 0 || count < 0 || start + (long)offset + Size(kind) * count > bytes.Length)
            {
                throw new InvalidDataException($"table {w[1]} is cut off");
            }
            if (!_tables.TryAdd(w[1], new Table(kind, bytes, start + offset, shape, (int)count)))
            {
                throw new InvalidDataException($"table {w[1]} is there twice");
            }
        }
    }

    private static int Whole(string s) => int.Parse(s, CultureInfo.InvariantCulture);

    private static int Size(Kind kind) => kind == Kind.Half ? 2 : 4;

    /// <summary>Is there a setting or a table with this name?</summary>
    internal bool Has(string name) => _settings.ContainsKey(name) || _tables.ContainsKey(name);

    internal int Int(string name) =>
        _settings.TryGetValue(name, out string s) ? Whole(s) : throw new InvalidDataException($"setting {name} is missing in the file with the network");

    /// <summary>A table of numbers with a point. The shape is checked; no shape given: any. Tables in half precision are unpacked here, into new memory.</summary>
    internal ReadOnlySpan<float> F(string name, params int[] shape)
    {
        Table t = Find(name, shape);
        ReadOnlySpan<byte> raw = t.Part.AsSpan(t.Start, Size(t.Kind) * t.Count);
        if (t.Kind == Kind.Float)
        {
            return MemoryMarshal.Cast<byte, float>(raw);
        }
        if (t.Kind == Kind.Whole)
        {
            throw new InvalidDataException($"table {name} holds whole numbers");
        }
        ReadOnlySpan<Half> half = MemoryMarshal.Cast<byte, Half>(raw);
        var all = new float[t.Count];
        for (int i = 0; i < all.Length; i++)
        {
            all[i] = (float)half[i]; // exact: every half number is also a float
        }
        return all;
    }

    /// <summary>A table of whole numbers, as a copy.</summary>
    internal int[] I(string name)
    {
        Table t = Find(name, null);
        if (t.Kind != Kind.Whole)
        {
            throw new InvalidDataException($"table {name} does not hold whole numbers");
        }
        return MemoryMarshal.Cast<byte, int>(t.Part.AsSpan(t.Start, 4 * t.Count)).ToArray();
    }

    private Table Find(string name, int[] shape)
    {
        if (!_tables.TryGetValue(name, out Table t))
        {
            throw new InvalidDataException($"table {name} is missing in the file with the network");
        }
        if (shape is { Length: > 0 } && !t.Shape.AsSpan().SequenceEqual(shape))
        {
            throw new InvalidDataException($"table {name} is {string.Join(" x ", t.Shape)}, not {string.Join(" x ", shape)}");
        }
        return t;
    }
}
