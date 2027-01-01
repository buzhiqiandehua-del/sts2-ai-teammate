// The question of the mod becomes rows of whole numbers.
#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SpireNet.Brain;

/// <summary>
/// One question of the mod (a frame, whole numbers) becomes the rows the network reads: 32 numbers of 16 bits and 3 links per row, in the order
/// tokens, children, card numbers (VARS), actions. It gives the same rows as the native encoder used in training, without
/// what only batches or other settings need. All column numbers come from the parameter block that stands in the file of the network.
/// </summary>
internal sealed class RowEncoder
{
    internal const int Width = 32;
    private const int NTables = 16, NTab = 33, NSeg = 32, KidEnd = 30, NCalc = 3, NPub = 6, NPairs = 10, NTypes = 6;

    /// <summary>Places in the parameter block: names and order of the C file.</summary>
    private enum N
    {
        COUNT, VERSION, WIDTH, N_ENT, LV,
        ST_CARD, ST_MONSTER, ST_RELIC, ST_POTION, ST_POWER,
        D_KIND_SUB, D_PROMPT, D_ACTS, D_C_STATIC, D_C_PILE, D_C_GROUP, D_CR_MODEL,
        D_CR_STATIC, D_CR_LETHAL, D_RELIC, D_POTION, D_DROW, D_KEY, D_PW_STATIC, D_PW_AK,
        D_REF,
        ZONE_CHOICE, ZONE_OFFER, PLAYER,
        G_KIND, G_SUB, G_PCAT, G_PSID, G_CUR_ROW, G_ASC, G_NSEATS,
        S_CROW, S_CHAR,
        K_ZONE, K_ID, K_UP, K_LINK, K_AUX,
        CR_KIND, CR_MODEL, CR_HP, CR_POISON,
        RL_ID, PT_ID, MN_ROW,
        O_KIND, O_KEY, O_REF_T, O_REF_R,
        P_ID, P_OWNER, P_APPLIER,
        I_OWNER,
        RF_CAT, RF_VOC, RF_OT, RF_OR, RF_ET, RF_ER,
        V_OT, V_OR, V_TGT,
        A_SEAT, A_SRC_T, A_SRC_R, A_TGT,
        E_FROM, E_TO,
        T_SEATS, T_CARDS, T_VARS, T_CREATURES, T_POWERS, T_INTENTS, T_RELICS, T_POTIONS,
        T_ORBS, T_ARROWS, T_NODES, T_EDGES, T_OPTIONS, T_REFS, T_CELLS, T_ACTIONS,
        DIR_W0, GLOB_W0, DIR_STRIDE,
        ENT_GLOBAL, ENT_DECISION,
        N_CRE_POLY, N_OPT_POLY, N_REF_POLY,
        NCOLS,
        SEG_TAB = NCOLS + NTab,
        SEG_ENT = SEG_TAB + NSeg,
        MEND_TARGET = SEG_ENT + NSeg, COOP_FEATURES,
        D_VOTE_COUNT,
        G_SEAT_SCREEN, G_SEAT_STATUS, S_SEAT, O_FLAGS,
        REST_OPTION, MEND_KEY, A_AUX,
        FORECAST, T_FORECAST, FC_NCOLS, ENT_FORECAST, FC_OWNER, H_N_TABLES, DATA_W0,
        CALC, T_CALC, CC_OWNER = T_CALC + NCalc, CC_OWNER_T = CC_OWNER + NCalc,
        DROP = CC_OWNER_T + NCalc, ROUTE_SUMMARY, G_IN_COMBAT, KIND_MAP, H_STEP, MN_PT, MN_FLAGS,
        FL_BOSS, FL_QUEST, T_AHEAD, ENT_AHEAD, RC_TO_BOSS, RC_PAIRS,
        PT_IDS = RC_PAIRS + NPairs,
        HIDDEN = PT_IDS + NTypes, T_HDRAW, HD_NCOLS,
        STRUCTURED_OBS, T_SREF, WIRE_SREF, SR_NCOLS, SR_MAX_ROWS, SR_OT, SR_OR,
        PUBLIC_INPUTS_V2, T_PUB_V2,
        WIRE_PUB_V2 = T_PUB_V2 + NPub,
        PUB_NCOLS = WIRE_PUB_V2 + NPub,
        PUB_MAX_ROWS = PUB_NCOLS + NPub,
        PCM_OT = PUB_MAX_ROWS + NPub, PCM_OR, PFOE_OR, PCREX_OR, PMNO_OR,
        CALC5, T_C5, WIRE_C5 = T_C5 + 3, NC_C5 = WIRE_C5 + 3, MR_C5 = NC_C5 + 3,
        PC_OPR = MR_C5 + 3, PC_BTR, PC_FLAGS, D_PC_LO, D_PC_HI, CX_OCR, CX_BFR, FC5_OR,
        G_DOM, G_DOM_FL, D_DOM, D_DOM_FL,
        CALC6, T_C6, WIRE_C6 = T_C6 + 2, NC_C6 = WIRE_C6 + 2, MR_C6 = NC_C6 + 2,
        FC6_OR = MR_C6 + 2, FC6_FLAGS, D_FC6_LO, D_FC6_HI, TC6_OR,
        END,
    }

    /// <summary>Columns in which a fight must not name a place on the map, because the map is left out there.</summary>
    private static readonly (N Table, N Column)[] NamesPlaces = { (N.T_ACTIONS, N.A_SRC_T), (N.T_OPTIONS, N.O_REF_T), (N.T_REFS, N.RF_ET) };

    private readonly int[] _p, _columns, _columnCount, _creOff, _creRows, _optOff, _optRows, _refOff, _refRows;
    private readonly int[] _n = new int[NTab], _o = new int[NTab], _base = new int[NTab], _seg = new int[NSeg], _ahead = new int[Width];

    internal int Tokens, Kids, Vars, Actions, EdgeCount;
    internal byte[] Types = new byte[1024];
    internal short[] Raw = new short[1024 * Width];
    internal int[] Rel = new int[3 * 1024], Edges = new int[3 * 512];
    /// <summary>ascension, players, character of seats 0 to 3</summary>
    internal readonly int[] Cond = new int[6];

    internal int Rows => Tokens + Kids + Vars + Actions;

    internal RowEncoder(NetFile f)
    {
        _p = f.I("rows.params");
        _columns = f.I("rows.columns");
        _columnCount = f.I("rows.column_count");
        int[] poly = f.I("rows.regions");
        if (_p.Length != (int)N.END || P(N.COUNT) != (int)N.END || P(N.VERSION) != 11 || P(N.WIDTH) != Width)
        {
            throw new InvalidDataException("the parameter block of the encoder has another version");
        }
        foreach (N on in new[] { N.MEND_TARGET, N.COOP_FEATURES, N.FORECAST, N.CALC, N.DROP, N.ROUTE_SUMMARY, N.STRUCTURED_OBS, N.PUBLIC_INPUTS_V2, N.CALC5, N.CALC6 })
        {
            if (P(on) == 0)
            {
                throw new InvalidDataException($"the network was taught without {on}: this encoder does not know that");
            }
        }
        int a = P(N.N_CRE_POLY), b = P(N.N_OPT_POLY), c = P(N.N_REF_POLY);
        (_creOff, _creRows) = (poly[..a], poly[a..(2 * a)]);
        poly = poly[(2 * a)..];
        (_optOff, _optRows, _refOff, _refRows) = (poly[..b], poly[b..(2 * b)], poly[(2 * b)..(2 * b + c)], poly[(2 * b + c)..]);
    }

    private int P(N k, int i = 0) => _p[(int)k + i];

    private int Cols(int table) => _p[(int)N.NCOLS + table];

    private static InvalidDataException Bad(string what) => new InvalidDataException("the question is damaged: " + what);

    private static short Sat(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    private static int Resolve(int[] off, int[] rows, int which, int id) => (uint)which < (uint)off.Length && rows[which] > 0 && id > 0 && id < rows[which] ? off[which] + id : 0;

    /// <summary>The row a (table, row) pair means; -1: none.</summary>
    private int Ref(int table, int row) => table >= 0 && _base[Math.Min(table, NTables - 1)] is >= 0 and var b ? b + row : -1;

    /// <summary>The same, only for rows that are there.</summary>
    private int Within(int table, int row) => (uint)table < NTables && _base[table] >= 0 && (uint)row < (uint)_n[table] ? _base[table] + row : -1;

    internal void Encode(ReadOnlySpan<byte> frame)
    {
        ReadOnlySpan<int> w = MemoryMarshal.Cast<byte, int>(frame);
        Directory(w);
        ReadOnlySpan<int> g = w[P(N.GLOB_W0)..];
        Ahead(w, g);
        Segments();
        Copy(w, g);
        Seats(w, g);
        Tables(w, g);
        CalculatedRows(w);
        Links(w);
        Teams(w, g);
    }

    /// <summary>Made-up rows of a certain length, only to run the network once before the first real question.</summary>
    internal void MakeUp(int tokens)
    {
        Array.Clear(_n);
        (_n[P(N.T_CARDS)], _n[P(N.T_POWERS)], _n[P(N.T_VARS)], _n[P(N.T_ACTIONS)]) = (tokens - 2, tokens / 2, tokens, 12);
        Segments();
        (Types[0], Types[1]) = ((byte)P(N.ENT_GLOBAL), (byte)P(N.ENT_DECISION));
        for (int k = 0; k < NSeg; k++)
        {
            Types.AsSpan(_seg[k], _n[P(N.SEG_TAB, k)]).Fill((byte)P(N.SEG_ENT, k));
        }
        for (int i = 0; i < Rows; i++)
        {
            (Raw[i * Width], Raw[i * Width + 4], Raw[i * Width + 9]) = ((short)(i % 7), (short)(i % 5), 3);
            Rel[3 * i] = i >= Tokens ? i % Tokens : -1;
            Rel[3 * i + 1] = i % 3 == 0 ? i % Tokens : -1;
        }
        Array.Fill(Cond, 1);
    }

    /// <summary>Where every table begins and how many rows it has; tables 16 and up lie one behind the other after the first sixteen.</summary>
    private void Directory(ReadOnlySpan<int> w)
    {
        int stride = P(N.DIR_STRIDE), dir = P(N.DIR_W0), x = P(N.DATA_W0);
        if (w.Length < dir + NTables * stride)
        {
            throw Bad("too short");
        }
        Array.Clear(_n);
        Array.Clear(_o);
        for (int t = 0; t < NTables; t++)
        {
            (int rows, int off) = (w[dir + t * stride + 1], w[dir + t * stride + 3] >> 2);
            if (rows < 0 || off < 0 || off + (long)rows * Cols(t) > w.Length)
            {
                throw Bad($"table {t} is left out or out of bounds");
            }
            (_n[t], _o[t]) = (rows, off);
            x += rows * Cols(t);
        }
        int left = w[P(N.H_N_TABLES)] - NTables - 1 - NCalc;
        Next(w, ref x, P(N.T_FORECAST), P(N.T_FORECAST), P(N.FC_NCOLS), int.MaxValue);
        for (int k = 0; k < NCalc; k++)
        {
            Next(w, ref x, P(N.T_CALC, k), P(N.T_CALC, k), Cols(P(N.T_CALC, k)), int.MaxValue);
        }
        Group(w, ref x, ref left, N.T_SREF, N.WIRE_SREF, N.SR_NCOLS, N.SR_MAX_ROWS, 0, 1);
        if (Group(w, ref x, ref left, N.T_PUB_V2, N.WIRE_PUB_V2, N.PUB_NCOLS, N.PUB_MAX_ROWS, 0, 4))
        {
            Group(w, ref x, ref left, N.T_PUB_V2, N.WIRE_PUB_V2, N.PUB_NCOLS, N.PUB_MAX_ROWS, 4, 2);
        }
        Group(w, ref x, ref left, N.T_C5, N.WIRE_C5, N.NC_C5, N.MR_C5, 0, 3);
        Group(w, ref x, ref left, N.T_C6, N.WIRE_C6, N.NC_C6, N.MR_C6, 0, 2);
        if (left != 0 || x != w.Length)
        {
            throw Bad($"{left} tables too many, end at {x} of {w.Length}");
        }
    }

    /// <summary>Tables that come together or not at all.</summary>
    private bool Group(ReadOnlySpan<int> w, ref int x, ref int left, N slot, N wire, N cols, N cap, int from, int count)
    {
        if (left < count || x + P(N.DIR_STRIDE) > w.Length || w[x] != P(wire, from))
        {
            return false;
        }
        for (int k = from; k < from + count; k++)
        {
            Next(w, ref x, P(slot, k), P(wire, k), P(cols, k), P(cap, k));
        }
        left -= count;
        return true;
    }

    private void Next(ReadOnlySpan<int> w, ref int x, int slot, int wire, int cols, int cap)
    {
        int stride = P(N.DIR_STRIDE);
        if (x + stride > w.Length || w[x] != wire || w[x + 2] != cols || w[x + 1] < 0 || w[x + 1] > cap || w[x + 3] >> 2 != x + stride || x + stride + (long)w[x + 1] * cols > w.Length)
        {
            throw Bad($"table {wire} behind the first sixteen");
        }
        (_n[slot], _o[slot]) = (w[x + 1], x + stride);
        x += stride + w[x + 1] * cols;
    }

    /// <summary>One row that sums up the way to the boss; then, in a fight, the map itself is left out.</summary>
    private void Ahead(ReadOnlySpan<int> w, ReadOnlySpan<int> g)
    {
        int nodes = P(N.T_NODES), route = P(N.T_CALC, 2), rows = _n[route];
        bool fight = g[P(N.G_IN_COMBAT)] == 1;
        if (fight && _n[nodes] == 0)
        {
            throw Bad("a fight without the map");
        }
        for (int k = 0; k < Width; k++)
        {
            _ahead[k] = k is >= 8 and <= 28 ? -1 : 0;
        }
        _ahead[0] = rows;
        for (int r = 0; r < rows; r++)
        {
            int owner = w[_o[route] + r * Cols(route) + P(N.CC_OWNER, 2)];
            if ((uint)owner >= (uint)_n[nodes])
            {
                throw Bad("a way to no place on the map");
            }
            ReadOnlySpan<int> node = w.Slice(_o[nodes] + owner * Cols(nodes), Cols(nodes));
            for (int k = 0; k < NTypes; k++)
            {
                _ahead[1 + k] += node[P(N.MN_PT)] == P(N.PT_IDS, k) ? 1 : 0;
            }
            _ahead[7] += (node[P(N.MN_FLAGS)] & P(N.FL_BOSS)) != 0 ? 1 : 0;
            _ahead[29] += (node[P(N.MN_FLAGS)] & P(N.FL_QUEST)) != 0 ? 1 : 0;
        }
        for (int j = 0; j <= NPairs; j++)
        {
            int c = j == 0 ? P(N.RC_TO_BOSS) : P(N.RC_PAIRS, j - 1), min = int.MaxValue, max = int.MinValue;
            bool unknown = false;
            for (int r = 0; r < rows; r++)
            {
                int v = w[_o[route] + r * Cols(route) + c];
                min = v >= 0 && v < min ? v : min;
                max = Math.Max(max, v);
                unknown |= v == -1;
            }
            _ahead[j == 0 ? 8 : 7 + 2 * j] = min == int.MaxValue ? -1 : min;
            if (j > 0)
            {
                _ahead[8 + 2 * j] = rows == 0 || unknown ? -1 : max;
            }
        }
        _n[P(N.T_AHEAD)] = 1;
        if (!fight || g[P(N.G_KIND)] == P(N.KIND_MAP))
        {
            return;
        }
        foreach ((N table, N column) in NamesPlaces)
        {
            for (int r = 0; r < _n[P(table)]; r++)
            {
                if (w[_o[P(table)] + r * Cols(P(table)) + P(column)] == nodes)
                {
                    throw Bad("a fight that names a place on the map");
                }
            }
        }
        _n[nodes] = _n[P(N.T_EDGES)] = _n[route] = _n[P(N.T_PUB_V2, 4)] = 0;
    }

    private void Segments()
    {
        Array.Fill(_base, -1);
        int s = 2;
        (Tokens, Kids) = (0, 0);
        for (int k = 0; k < NSeg; k++)
        {
            int t = P(N.SEG_TAB, k);
            _seg[k] = s;
            if (k < KidEnd)
            {
                _base[t] = s; // VARS and ACTIONS cannot be referred to
            }
            s += _n[t];
            if (k == 9)
            {
                Tokens = s;
            }
            else if (k == KidEnd - 1)
            {
                Kids = s - Tokens;
            }
        }
        (Vars, Actions, EdgeCount) = (_n[P(N.T_VARS)], _n[P(N.T_ACTIONS)], 2 * _n[P(N.T_EDGES)]);
        if (Types.Length < s)
        {
            int size = s + s / 2;
            (Types, Raw, Rel) = (new byte[size], new short[size * Width], new int[3 * size]);
        }
        if (Edges.Length < 3 * EdgeCount)
        {
            Edges = new int[6 * EdgeCount];
        }
        Array.Clear(Raw, 0, s * Width);
        Array.Fill(Rel, -1, 0, 3 * s);
    }

    /// <summary>The kind of every row and the columns that are taken over as they are.</summary>
    private void Copy(ReadOnlySpan<int> w, ReadOnlySpan<int> g)
    {
        (int global, int decision) = (P(N.ENT_GLOBAL), P(N.ENT_DECISION));
        (Types[0], Types[1]) = ((byte)global, (byte)decision);
        for (int j = 0; j < _columnCount[global]; j++)
        {
            Raw[j] = Sat(g[_columns[global * Width + j]]);
        }
        Raw[P(N.D_KIND_SUB)] = Sat(g[P(N.G_KIND)] * 16 + Math.Clamp(g[P(N.G_SUB)], 0, 15));
        Raw[P(N.D_DOM)] = Sat(g[P(N.G_DOM)]);
        Raw[P(N.D_DOM_FL)] = Sat(g[P(N.G_DOM_FL)]);
        for (int j = 0; j < _columnCount[decision]; j++)
        {
            Raw[Width + j] = Sat(g[_columns[decision * Width + j]]);
        }
        (int cat, int source) = (g[P(N.G_PCAT)], g[P(N.G_PSID)]);
        if (cat > 0 && Resolve(_refOff, _refRows, cat, source) is > 0 and var row)
        {
            Raw[Width + P(N.D_PROMPT)] = Sat(row);
        }
        for (int k = 0; k < NSeg; k++)
        {
            int t = P(N.SEG_TAB, k), kind = P(N.SEG_ENT, k), cols = Cols(t), count = _columnCount[kind];
            ReadOnlySpan<int> from = t == P(N.T_AHEAD) ? _ahead : w.Slice(_o[t], _n[t] * cols);
            Types.AsSpan(_seg[k], _n[t]).Fill((byte)kind);
            for (int r = 0; r < _n[t]; r++)
            {
                int to = (_seg[k] + r) * Width;
                for (int j = 0; j < count; j++)
                {
                    Raw[to + j] = Sat(from[r * cols + _columns[kind * Width + j]]);
                }
            }
        }
    }

    private void Seats(ReadOnlySpan<int> w, ReadOnlySpan<int> g)
    {
        int t = P(N.T_SEATS), a = P(N.T_ACTIONS);
        (Cond[0], Cond[1], Cond[2], Cond[3], Cond[4], Cond[5]) = ((short)g[P(N.G_ASC)], (short)g[P(N.G_NSEATS)], 0, 0, 0, 0);
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> seat = w.Slice(_o[t] + r * Cols(t), Cols(t));
            bool acts = false;
            for (int i = 0; i < _n[a] && !acts; i++)
            {
                acts = w[_o[a] + i * Cols(a) + P(N.A_SEAT)] == r;
            }
            Raw[(_base[t] + r) * Width + P(N.D_ACTS)] = (short)(acts ? 1 : 0);
            Rel[(_base[t] + r) * 3 + 1] = seat[P(N.S_CROW)] >= 0 ? _base[P(N.T_CREATURES)] + seat[P(N.S_CROW)] : -1;
            if (r < 4)
            {
                Cond[2 + r] = (short)seat[P(N.S_CHAR)];
            }
        }
    }

    /// <summary>The columns worked out here and the links of cards, creatures, relics, potions, map places, options and powers.</summary>
    private void Tables(ReadOnlySpan<int> w, ReadOnlySpan<int> g)
    {
        int levels = P(N.LV), creatures = P(N.T_CREATURES), t = P(N.T_CARDS);
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> c = w.Slice(_o[t] + r * Cols(t), Cols(t));
            int at = (_base[t] + r) * Width, zone = c[P(N.K_ZONE)];
            Raw[at + P(N.D_C_STATIC)] = Sat(P(N.ST_CARD) + c[P(N.K_ID)] * levels + Math.Min(c[P(N.K_UP)], levels - 1));
            Raw[at + P(N.D_C_PILE)] = Sat(zone == P(N.ZONE_CHOICE) ? c[P(N.K_AUX)] : 0);
            Raw[at + P(N.D_C_GROUP)] = Sat(zone == P(N.ZONE_OFFER) ? c[P(N.K_AUX)] : -1);
            Rel[(_base[t] + r) * 3 + 1] = c[P(N.K_LINK)] >= 0 ? _base[t] + c[P(N.K_LINK)] : -1;
        }
        t = creatures;
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> c = w.Slice(_o[t] + r * Cols(t), Cols(t));
            int at = (_base[t] + r) * Width, kind = c[P(N.CR_KIND)], hp = c[P(N.CR_HP)], poison = c[P(N.CR_POISON)];
            Raw[at + P(N.D_CR_MODEL)] = Sat(Resolve(_creOff, _creRows, kind, c[P(N.CR_MODEL)]));
            Raw[at + P(N.D_CR_STATIC)] = Sat(kind == P(N.PLAYER) ? 0 : P(N.ST_MONSTER) + c[P(N.CR_MODEL)]);
            Raw[at + P(N.D_CR_LETHAL)] = (short)(poison > 0 && poison >= hp && hp > 0 ? 1 : 0);
        }
        Derive(w, P(N.T_RELICS), P(N.D_RELIC), P(N.RL_ID), P(N.ST_RELIC));
        Derive(w, P(N.T_POTIONS), P(N.D_POTION), P(N.PT_ID), P(N.ST_POTION));
        Derive(w, P(N.T_NODES), P(N.D_DROW), P(N.MN_ROW), -g[P(N.G_CUR_ROW)]);
        t = P(N.T_OPTIONS);
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> c = w.Slice(_o[t] + r * Cols(t), Cols(t));
            Raw[(_base[t] + r) * Width + P(N.D_KEY)] = Sat(Resolve(_optOff, _optRows, c[P(N.O_KIND)], c[P(N.O_KEY)]));
            Rel[(_base[t] + r) * 3 + 1] = Ref(c[P(N.O_REF_T)], c[P(N.O_REF_R)]);
        }
        t = P(N.T_POWERS);
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> c = w.Slice(_o[t] + r * Cols(t), Cols(t));
            int at = _base[t] + r, by = c[P(N.P_APPLIER)], n = _n[creatures];
            Raw[at * Width + P(N.D_PW_STATIC)] = Sat(P(N.ST_POWER) + c[P(N.P_ID)]);
            Raw[at * Width + P(N.D_PW_AK)] = Sat(by >= 0 && n > 0 ? w[_o[creatures] + Math.Min(by, n - 1) * Cols(creatures) + P(N.CR_KIND)] : 0);
            Rel[at * 3] = _base[creatures] + c[P(N.P_OWNER)];
            Rel[at * 3 + 1] = by >= 0 ? _base[creatures] + by : -1;
        }
        t = P(N.T_REFS);
        for (int r = 0; r < _n[t]; r++)
        {
            ReadOnlySpan<int> c = w.Slice(_o[t] + r * Cols(t), Cols(t));
            Raw[(_base[t] + r) * Width + P(N.D_REF)] = Sat(Resolve(_refOff, _refRows, c[P(N.RF_CAT)], c[P(N.RF_VOC)]));
            Rel[(_base[t] + r) * 3] = Ref(c[P(N.RF_OT)], c[P(N.RF_OR)]);
            Rel[(_base[t] + r) * 3 + 1] = Ref(c[P(N.RF_ET)], c[P(N.RF_ER)]);
        }
    }

    private void Derive(ReadOnlySpan<int> w, int t, int slot, int column, int plus)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            Raw[(_base[t] + r) * Width + slot] = Sat(w[_o[t] + r * Cols(t) + column] + plus);
        }
    }

    /// <summary>Children: every row belongs to the row named in its owner column. "sure": owners outside their table count as none.</summary>
    private void Own(ReadOnlySpan<int> w, int t, int column, int ownerTable, bool sure)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            int owner = w[_o[t] + r * Cols(t) + column];
            Rel[(_base[t] + r) * 3] = !sure ? _base[ownerTable] + owner : (uint)owner < (uint)_n[ownerTable] ? _base[ownerTable] + owner : -1;
        }
    }

    /// <summary>Children whose owner may lie in any table: one column names the table, one the row.</summary>
    private void OwnAnywhere(ReadOnlySpan<int> w, int t, int table, int row)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            Rel[(_base[t] + r) * 3] = Within(w[_o[t] + r * Cols(t) + table], w[_o[t] + r * Cols(t) + row]);
        }
    }

    /// <summary>Children of the first token, GLOBAL: they say something about the whole question.</summary>
    private void OwnGlobal(int t)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            Rel[(_base[t] + r) * 3] = 0;
        }
    }

    private void CalculatedRows(ReadOnlySpan<int> w)
    {
        int creatures = P(N.T_CREATURES), cards = P(N.T_CARDS);
        Own(w, P(N.T_INTENTS), P(N.I_OWNER), creatures, false);
        Own(w, P(N.T_FORECAST), P(N.FC_OWNER), creatures, false);
        for (int k = 0; k < NCalc; k++)
        {
            Own(w, P(N.T_CALC, k), P(N.CC_OWNER, k), P(N.CC_OWNER_T, k), false);
        }
        Rel[_base[P(N.T_AHEAD)] * 3] = 0; // child of GLOBAL
        OwnAnywhere(w, P(N.T_SREF), P(N.SR_OT), P(N.SR_OR));
        OwnAnywhere(w, P(N.T_PUB_V2, 1), P(N.PCM_OT), P(N.PCM_OR));
        OwnGlobal(P(N.T_PUB_V2));
        OwnGlobal(P(N.T_PUB_V2, 5));
        Own(w, P(N.T_PUB_V2, 2), P(N.PFOE_OR), creatures, true);
        Own(w, P(N.T_PUB_V2, 3), P(N.PCREX_OR), cards, true);
        Own(w, P(N.T_PUB_V2, 4), P(N.PMNO_OR), P(N.T_NODES), true);
        Own(w, P(N.T_C5), P(N.PC_OPR), P(N.T_POTIONS), true);
        Own(w, P(N.T_C5, 1), P(N.CX_OCR), cards, true);
        Best(w, P(N.T_C5), P(N.PC_BTR), creatures);
        Best(w, P(N.T_C5, 1), P(N.CX_BFR), creatures);
        Flags(w, P(N.T_C5), P(N.PC_FLAGS), P(N.D_PC_LO), P(N.D_PC_HI));
        Own(w, P(N.T_C5, 2), P(N.FC5_OR), creatures, true);
        Own(w, P(N.T_C6), P(N.FC6_OR), creatures, true);
        Own(w, P(N.T_C6, 1), P(N.TC6_OR), creatures, true);
        Flags(w, P(N.T_C6), P(N.FC6_FLAGS), P(N.D_FC6_LO), P(N.D_FC6_HI));
    }

    private void Best(ReadOnlySpan<int> w, int t, int column, int table)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            Rel[(_base[t] + r) * 3 + 1] = Within(table, w[_o[t] + r * Cols(t) + column]);
        }
    }

    /// <summary>Sixteen flags do not fit into a signed number of 16 bits: two columns of 15.</summary>
    private void Flags(ReadOnlySpan<int> w, int t, int column, int low, int high)
    {
        for (int r = 0; r < _n[t]; r++)
        {
            int f = w[_o[t] + r * Cols(t) + column], at = (_base[t] + r) * Width;
            (Raw[at + low], Raw[at + high]) = ((short)(f & 0x7FFF), (short)(f >> 15 & 0x7FFF));
        }
    }

    /// <summary>Numbers of cards that hold for one target go to the action with this source and target; the links of the actions; the ways on the map.</summary>
    private void Links(ReadOnlySpan<int> w)
    {
        int vars = P(N.T_VARS), actions = P(N.T_ACTIONS), creatures = P(N.T_CREATURES), seats = P(N.T_SEATS), firstVar = Tokens + Kids, firstAction = firstVar + Vars;
        for (int r = 0; r < Vars; r++)
        {
            ReadOnlySpan<int> v = w.Slice(_o[vars] + r * Cols(vars), Cols(vars));
            int table = v[P(N.V_OT)], row = v[P(N.V_OR)], target = v[P(N.V_TGT)], to = Ref(table, row);
            bool found = false;
            for (int a = 0; target >= 0 && a < Actions && !found; a++)
            {
                ReadOnlySpan<int> x = w.Slice(_o[actions] + a * Cols(actions), Cols(actions));
                found = x[P(N.A_SRC_T)] >= 0 && x[P(N.A_SRC_T)] == table && x[P(N.A_SRC_R)] == row && x[P(N.A_TGT)] == target; // C compares one packed number of the three
                to = found ? firstAction + a : to;
            }
            Rel[(firstVar + r) * 3] = to;
            if (!found && table == P(N.T_CARDS) && (uint)target < (uint)_n[creatures])
            {
                Rel[(firstVar + r) * 3 + 1] = _base[creatures] + target;
            }
        }
        for (int a = 0; a < Actions; a++)
        {
            ReadOnlySpan<int> x = w.Slice(_o[actions] + a * Cols(actions), Cols(actions));
            int at = (firstAction + a) * 3;
            Rel[at] = Ref(x[P(N.A_SRC_T)], x[P(N.A_SRC_R)]);
            Rel[at + 1] = x[P(N.A_TGT)] >= 0 ? _base[creatures] + x[P(N.A_TGT)] : -1;
            Rel[at + 2] = x[P(N.A_SEAT)] < _n[seats] ? _base[seats] + x[P(N.A_SEAT)] : -1;
        }
        int edges = P(N.T_EDGES), half = _n[edges];
        for (int r = 0; r < half; r++)
        {
            int from = w[_o[edges] + r * Cols(edges) + P(N.E_FROM)] + _base[P(N.T_NODES)], into = w[_o[edges] + r * Cols(edges) + P(N.E_TO)] + _base[P(N.T_NODES)];
            (Edges[3 * r], Edges[3 * r + 1], Edges[3 * r + 2]) = (from, into, 0);
            (Edges[3 * (half + r)], Edges[3 * (half + r) + 1], Edges[3 * (half + r) + 2]) = (into, from, 1);
        }
    }

    /// <summary>What the teammates look at, how many voted for an option, whom MEND heals.</summary>
    private void Teams(ReadOnlySpan<int> w, ReadOnlySpan<int> g)
    {
        int seats = P(N.T_SEATS), options = P(N.T_OPTIONS), actions = P(N.T_ACTIONS);
        for (int r = 0; r < _n[seats]; r++)
        {
            int seat = w[_o[seats] + r * Cols(seats) + P(N.S_SEAT)], extra = g[P(N.G_SEAT_SCREEN) + seat] << 1 | g[P(N.G_SEAT_STATUS) + seat] << 5;
            ref short acts = ref Raw[(_base[seats] + r) * Width + P(N.D_ACTS)];
            acts = Sat((ushort)acts | extra);
        }
        for (int r = 0; r < _n[options]; r++)
        {
            int votes = w[_o[options] + r * Cols(options) + P(N.O_FLAGS)] >> 7 & 15;
            if (votes != 0)
            {
                Raw[(_base[options] + r) * Width + P(N.D_VOTE_COUNT)] = (short)System.Numerics.BitOperations.PopCount((uint)votes);
            }
        }
        for (int a = 0; a < Actions; a++)
        {
            ReadOnlySpan<int> x = w.Slice(_o[actions] + a * Cols(actions), Cols(actions));
            if (x[P(N.A_SRC_T)] != options)
            {
                continue;
            }
            ReadOnlySpan<int> o = w.Slice(_o[options] + x[P(N.A_SRC_R)] * Cols(options), Cols(options));
            if (o[P(N.O_KIND)] == P(N.REST_OPTION) && o[P(N.O_KEY)] == P(N.MEND_KEY))
            {
                Rel[(Tokens + Kids + Vars + a) * 3 + 1] = Within(seats, x[P(N.A_AUX)]);
            }
        }
    }
}
