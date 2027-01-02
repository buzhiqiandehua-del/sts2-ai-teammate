#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MegaCrit.Sts2.Core.Models;

namespace SpireHost.Obs.Vocab;

/// <summary>
/// Runtime view of vocab.json: per category, id 0 = &lt;PAD&gt;, 1 = &lt;UNK&gt;, append-only.
/// Lookups on the encoder's hot path go through per-category dictionaries (strings) and, for models, a
/// reference-equality cache keyed by the model's <see cref="ModelId"/> instance (mutable copies share their
/// canonical model's ModelId object), so steady-state lookups cost one pointer-hash probe.
/// Names that are not in the vocabulary map to UNK (1) and are reported once on stderr.
/// </summary>
public sealed class VocabSet
{
    public const string Pad = "<PAD>";
    public const string Unk = "<UNK>";
    public const int PadId = 0;
    public const int UnkId = 1;

    public sealed class Category
    {
        public readonly string Name;
        public readonly List<string> Entries = new List<string>();
        public readonly Dictionary<string, int> Index = new Dictionary<string, int>(StringComparer.Ordinal);

        internal readonly Dictionary<ModelId, int> ByModelId = new Dictionary<ModelId, int>(ReferenceEqualityComparer.Instance);

        public Category(string name)
        {
            Name = name;
        }

        public int Count => Entries.Count;

        public void Add(string entry)
        {
            if (Index.ContainsKey(entry))
            {
                throw new InvalidOperationException($"vocab {Name}: duplicate entry {entry}");
            }
            Index[entry] = Entries.Count;
            Entries.Add(entry);
        }
    }

    private readonly Dictionary<string, Category> _cats = new Dictionary<string, Category>(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedUnknown = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Canonical hash (header VOCAB_HASH); set by <see cref="Seal"/>.</summary>
    public int Hash { get; private set; }

    public long UnknownLookups { get; private set; }

    /// <summary>The unknown lookups ("category/name") since the list was last cleared.</summary>
    public readonly List<string> UnknownLog = new List<string>();

    public IEnumerable<Category> Categories => _cats.Values;

    public bool Has(string cat) => _cats.ContainsKey(cat);

    public Category this[string cat] => _cats[cat];

    public int Id(string cat, string? name)
    {
        if (name == null)
        {
            return PadId;
        }
        Category c = _cats[cat];
        if (c.Index.TryGetValue(name, out int id))
        {
            return id;
        }
        ReportUnknown(cat, name);
        return UnkId;
    }

    /// <summary>Vocab id of a model (by <c>Id.Entry</c>); null model = PAD.</summary>
    public int Model(string cat, AbstractModel? model)
    {
        if (model == null)
        {
            return PadId;
        }
        return ModelIdOf(cat, model.Id);
    }

    public int ModelIdOf(string cat, ModelId? id)
    {
        if (id is null)
        {
            return PadId;
        }
        Category c = _cats[cat];
        if (c.ByModelId.TryGetValue(id, out int v))
        {
            return v;
        }
        if (!c.Index.TryGetValue(id.Entry, out v))
        {
            ReportUnknown(cat, id.Entry);
            v = UnkId;
        }
        c.ByModelId[id] = v;
        return v;
    }

    private void ReportUnknown(string cat, string name)
    {
        UnknownLookups++;
        if (_reportedUnknown.Add(cat + "/" + name))
        {
            UnknownLog.Add(cat + "/" + name);
        }
    }

    // ---------------------------------------------------------------------------------------------- JSON

    public static VocabSet FromJson(object? root)
    {
        if (root is not JObj o || o.GetValueOrDefault("categories") is not JObj cats)
        {
            throw new InvalidDataException("names.txt: missing 'categories'");
        }
        VocabSet v = new VocabSet { Hash = CanonicalJson.Hash(o) };
        foreach (KeyValuePair<string, object?> kv in cats)
        {
            JObj c = (JObj)kv.Value!;
            Category cat = new Category(kv.Key);
            foreach (object? e in (List<object?>)c["entries"]!)
            {
                cat.Add((string)e!);
            }
            if (cat.Entries.Count < 2 || cat.Entries[0] != Pad || cat.Entries[1] != Unk)
            {
                throw new InvalidDataException($"vocab category {kv.Key}: entries must start with <PAD>, <UNK>");
            }
            v._cats[kv.Key] = cat;
        }
        if (!Versions.New && v._cats.TryGetValue("power", out Category? powers) && powers.Index.TryGetValue("EXTRA_TURN_POWER", out int extra))
        {
            powers.Index.TryAdd("AMBERGRIS_POWER", extra); // its name in v0.111.1
        }
        return v;
    }
}
