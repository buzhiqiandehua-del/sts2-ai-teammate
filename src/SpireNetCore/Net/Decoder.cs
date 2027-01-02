// What the whole numbers of a row mean.
#nullable disable
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace SpireNet.Brain;

/// <summary>
/// A row of the question is 32 whole numbers. Some are names (of a card, a power, a character ...): each stands for a row of the table of names. The others
/// are amounts, flags and the like, and become numbers with a point in one of eight ways; every kind of row has columns of its own for them.
/// Which number means what comes as tables with the network; this class only looks up and works out.
/// </summary>
internal sealed class Decoder
{
    /// <summary>How a whole number a (sometimes with a second one, b) becomes a number with a point. The values are those of the file.</summary>
    private enum Way
    {
        Plain = 0, // a * scale
        Log = 1, // logarithm of a * scale, for amounts that can be 3 or 3000
        Bit = 2, // one flag out of many
        Equal = 3, // 1 if a is a certain number
        Missing = 4, // 1 if a is -1, which means: not known
        Share = 5, // a / b, within -2 .. 2
        LogOfDifference = 6,
        LogOfProduct = 7,
    }

    // names: entries _firstName[kind] .. _firstName[kind + 1] - 1 belong to a kind of row
    private readonly int[] _firstName, _nameSlot, _nameAdd, _nameMax, _nameOffset;
    // rows whose name can be of several sorts: a first number says which sort
    private readonly int _reference, _menu;
    private readonly int[] _roleOffset, _roleMax, _menuOffset, _menuMax;
    // numbers: the same way
    private readonly int[] _firstNumber, _way, _slot, _secondSlot, _argument, _emptyIsZero, _column, _teamColumn;
    private readonly float[] _scale;

    /// <summary>Columns of the matrix this class asks for: those of the file, behind them the ones for games with several players.</summary>
    internal int Columns { get; }

    internal Decoder(NetFile f)
    {
        _firstName = f.I("names.first");
        _nameSlot = f.I("names.slot");
        _nameAdd = f.I("names.add");
        _nameMax = f.I("names.max");
        _nameOffset = f.I("names.offset");
        _reference = f.Int("struct_ref");
        _roleOffset = f.I("names.role_offset");
        _roleMax = f.I("names.role_max");
        _menu = f.Has("names.menu_offset") ? f.Int("parent_menu") : -1; // older networks do not read these rows
        _menuOffset = _menu < 0 ? new int[16] : f.I("names.menu_offset");
        _menuMax = _menu < 0 ? new int[16] : f.I("names.menu_max");
        _firstNumber = f.I("numbers.first");
        _way = f.I("numbers.mode");
        _slot = f.I("numbers.slot");
        _secondSlot = f.I("numbers.slot2");
        _argument = f.I("numbers.arg");
        _emptyIsZero = f.I("numbers.empty");
        _column = f.I("numbers.column");
        _scale = f.F("numbers.scale", _way.Length).ToArray();
        Columns = f.Int("columns");
        _teamColumn = (int[])_column.Clone();
        if (f.Has("ms_missing.columns"))
        {
            // With several players, intents and forecasts miss other things than alone: for them four columns have other weights
            int[] other = f.I("ms_missing.columns");
            foreach (int kind in new[] { f.Int("intent"), f.Int("forecast") })
            {
                for (int i = _firstNumber[kind]; i < _firstNumber[kind + 1]; i++)
                {
                    int k = Array.IndexOf(other, _column[i]);
                    _teamColumn[i] = k < 0 ? _column[i] : Columns + k;
                }
            }
            Columns += other.Length;
        }
    }

    /// <summary>sum += the rows of the names of this row; "size" numbers per name</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Names(int kind, ReadOnlySpan<short> raw, float[] table, int size, ref float sum)
    {
        for (int i = _firstName[kind]; i < _firstName[kind + 1]; i++)
        {
            Name(Math.Clamp(raw[_nameSlot[i]] + _nameAdd[i], 0, _nameMax[i]) + _nameOffset[i], table, size, ref sum);
        }
        if (kind == _reference)
        {
            int role = Math.Clamp((int)raw[0], 0, 15);
            Name(Math.Clamp((int)raw[1], 0, _roleMax[role]) + _roleOffset[role], table, size, ref sum);
        }
        else if (kind == _menu)
        {
            int sort = Math.Clamp((int)raw[2], 0, 15);
            Name(Math.Clamp((int)raw[3], 0, _menuMax[sort]) + _menuOffset[sort], table, size, ref sum);
        }
    }

    private static void Name(int row, float[] table, int size, ref float sum)
    {
        if (row != 0) // row 0: no name
        {
            Kernels.AddScaled(ref table[row * size], 1f, ref sum, size);
        }
    }

    /// <summary>x += number * its column of the first matrix, for every number that is not 0. Most are 0, so this is much less work than the whole matrix.</summary>
    /// <param name="columns">d numbers per column</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Numbers(int kind, ReadOnlySpan<short> raw, bool team, float[] columns, int d, ref float x)
    {
        int[] column = team ? _teamColumn : _column;
        for (int i = _firstNumber[kind]; i < _firstNumber[kind + 1]; i++)
        {
            int a = raw[_slot[i]];
            float v = _emptyIsZero[i] != 0 && a == -1 ? 0f : Value((Way)_way[i], a, raw[_secondSlot[i]], _argument[i], _scale[i]);
            if (v != 0f)
            {
                Kernels.AddScaled(ref columns[column[i] * d], v, ref x, d);
            }
        }
    }

    private static float Value(Way way, int a, int b, int argument, float scale) => way switch
    {
        Way.Plain => a * scale,
        Way.Log => Log(a * scale),
        Way.Bit => a >> argument & 1,
        Way.Equal => a == argument ? 1f : 0f,
        Way.Missing => a == -1 ? 1f : 0f,
        Way.Share => Math.Clamp(a / Math.Max((float)b, 1f), -2f, 2f),
        Way.LogOfDifference => Log(((float)a - b) * scale),
        Way.LogOfProduct => Log(a * scale * b),
        _ => throw new InvalidDataException($"unknown kind of number {(int)way}"),
    };

    /// <summary>sign(v) * log(1 + |v|), held within 8. Worked out in double, so that it is the nearest float.</summary>
    private static float Log(float v) => Math.Clamp((float)Math.CopySign(Math.Log(1.0 + Math.Abs((double)v)), v), -8f, 8f);
}
