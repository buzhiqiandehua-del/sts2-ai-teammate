using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate.AlphaDefect
{
    /// <summary>
    /// Directive #5.261 Task 2:
    /// Ports AlphaDefect `python/sts2rl/content.py` + `Catalog.cs` to C# runtime reflection over the
    /// user's locally installed `sts2.dll` (`ModelDb`, `DynamicVars`, keywords, tags, upgrades, and IL
    /// hook/command/model-ref signatures) + MIT `enchant_effects` rules.
    /// Zero Mega Crit derived `catalog.json` or `baked_content` tables are ever shipped or read.
    /// </summary>
    public static class AlphaDefectContentExtractor
    {
        private static readonly object _sync = new object();
        private static Dictionary<string, AbstractModel> _modelsByVocabKey;
        private static readonly Dictionary<string, CachedMatrix> _matrixCache =
            new Dictionary<string, CachedMatrix>(StringComparer.OrdinalIgnoreCase);

        public sealed class CachedMatrix
        {
            public float[] Data;
            public int VocabRows;
            public int FeatureCols;
        }

        private static readonly Dictionary<string, Dictionary<string, float>> EnchantEffects = BuildEnchantEffects();

        private static Dictionary<string, Dictionary<string, float>> BuildEnchantEffects()
        {
            var d = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
            Action<string, object[]> add = delegate(string name, object[] kv)
            {
                var eff = new Dictionary<string, float>(StringComparer.Ordinal);
                for (int i = 0; i + 1 < kv.Length; i += 2)
                {
                    eff["ench:" + (string)kv[i]] = Sq(Convert.ToDouble(kv[i + 1], CultureInfo.InvariantCulture));
                }
                d[name] = eff;
            };
            add("ADROIT", new object[] { "block_gain_amt", 1, "on_play", 1 });
            add("CLONE", new object[] { "duplicable", 1 });
            add("CORRUPTED", new object[] { "damage_mult", 0.5, "hp_loss", 2, "on_play", 1 });
            add("DEPRECATED_ENCHANTMENT", new object[] { "removed", 1 });
            add("GLAM", new object[] { "replay", 1, "once_per_combat", 1 });
            add("GOOPY", new object[] { "exhaust_gain", 1, "block_grow", 1 });
            add("IMBUED", new object[] { "autoplay", 1 });
            add("INKY", new object[] { "weak", 1, "on_play", 1 });
            add("INSTINCT", new object[] { "damage_mult", 1 });
            add("MOCK_FREE_ENCHANTMENT", new object[] { "removed", 1 });
            add("MOMENTUM", new object[] { "damage_grow_amt", 1 });
            add("NIMBLE", new object[] { "block_add_amt", 1 });
            add("PERFECT_FIT", new object[] { "topdeck", 1 });
            add("ROYALLY_APPROVED", new object[] { "innate", 1, "retain", 1 });
            add("SHARP", new object[] { "damage_add_amt", 1 });
            add("SLITHER", new object[] { "cost_random", 1 });
            add("SLUMBERING_ESSENCE", new object[] { "cost_reduce_held", 1 });
            add("SOULS_POWER", new object[] { "exhaust_remove", 1 });
            add("SOWN", new object[] { "energy_amt", 1, "first_play", 1 });
            add("SPIRAL", new object[] { "replay", 1 });
            add("STEADY", new object[] { "retain", 1 });
            add("SWIFT", new object[] { "draw_amt", 1, "first_play", 1 });
            add("TEZCATARAS_EMBER", new object[] { "cost_zero", 1, "damage_add", 3, "eternal", 1 });
            add("VIGOROUS", new object[] { "damage_add_amt", 1, "first_play", 1 });
            return d;
        }

        public static float Sq(double x)
        {
            if (x == 0.0) return 0.0f;
            double s = x > 0.0 ? 1.0 : -1.0;
            return (float)(s * Math.Log(1.0 + Math.Abs(x)));
        }

        public static string[] LoadContentNamesFromMeta(string metaPath)
        {
            if (string.IsNullOrEmpty(metaPath) || !File.Exists(metaPath)) return new string[0];
            string json = File.ReadAllText(metaPath);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement root = doc.RootElement;
                JsonElement namesEl;
                if (root.TryGetProperty("content_names", out namesEl) && namesEl.ValueKind == JsonValueKind.Array)
                {
                    List<string> list = new List<string>(namesEl.GetArrayLength());
                    foreach (JsonElement el in namesEl.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            string s = el.GetString();
                            if (!string.IsNullOrEmpty(s)) list.Add(s);
                        }
                    }
                    return list.ToArray();
                }
            }
            return new string[0];
        }

        public static CachedMatrix GetOrBuildContentMatrix(string cacheKey, AlphaDefectVocab vocab, string metaPath)
        {
            if (vocab == null || vocab.Count <= 0) return null;
            string normKey = string.IsNullOrEmpty(cacheKey) ? "DEFAULT" : cacheKey.Trim().ToUpperInvariant();
            lock (_sync)
            {
                CachedMatrix cached;
                if (_matrixCache.TryGetValue(normKey, out cached) && cached != null)
                {
                    return cached;
                }
            }

            string[] contentNames = LoadContentNamesFromMeta(metaPath);
            if (contentNames.Length == 0)
            {
                CachedMatrix empty = new CachedMatrix();
                empty.VocabRows = vocab.Count;
                empty.FeatureCols = 1195;
                empty.Data = new float[empty.VocabRows * empty.FeatureCols];
                return empty;
            }

            CachedMatrix built = BuildContentMatrix(vocab, contentNames);
            lock (_sync)
            {
                CachedMatrix race;
                if (_matrixCache.TryGetValue(normKey, out race) && race != null) return race;
                _matrixCache[normKey] = built;
            }
            return built;
        }

        public static void ClearCache()
        {
            lock (_sync)
            {
                _matrixCache.Clear();
                _modelsByVocabKey = null;
            }
        }

        public static CachedMatrix BuildContentMatrix(AlphaDefectVocab vocab, string[] contentNames)
        {
            int rows = vocab.Count;
            int cols = contentNames.Length;
            float[] matrix = new float[rows * cols];

            Dictionary<string, int> colIdx = new Dictionary<string, int>(cols, StringComparer.Ordinal);
            for (int c = 0; c < cols; c++)
            {
                if (!colIdx.ContainsKey(contentNames[c])) colIdx[contentNames[c]] = c;
            }

            EnsureModelIndexInitialized();

            // Cache per-model feature dicts so aliases share extraction cleanly
            Dictionary<AbstractModel, Dictionary<string, float>> extractedByModel =
                new Dictionary<AbstractModel, Dictionary<string, float>>();
            Dictionary<string, List<string>> sigCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            // Track global sig:* counts for MIN_SIG = 2 filtering when not pre-filtered
            for (int row = 0; row < rows; row++)
            {
                string key = vocab.GetKey(row);
                if (string.IsNullOrEmpty(key) || key == "<pad>" || key == "<unk>") continue;

                AbstractModel model = ResolveModelForVocabKey(row, key, vocab);
                if (model == null) continue;

                Dictionary<string, float> feats;
                if (!extractedByModel.TryGetValue(model, out feats))
                {
                    feats = ExtractModelFeatures(model, sigCache);
                    extractedByModel[model] = feats;
                }

                int rowOffset = row * cols;
                foreach (KeyValuePair<string, float> kv in feats)
                {
                    int col;
                    if (colIdx.TryGetValue(kv.Key, out col))
                    {
                        matrix[rowOffset + col] = kv.Value;
                    }
                }
            }

            CachedMatrix res = new CachedMatrix();
            res.VocabRows = rows;
            res.FeatureCols = cols;
            res.Data = matrix;
            return res;
        }

        private static void EnsureModelIndexInitialized()
        {
            lock (_sync)
            {
                if (_modelsByVocabKey != null) return;
                var map = new Dictionary<string, AbstractModel>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    FieldInfo field = typeof(ModelDb).GetField("_contentById", BindingFlags.Static | BindingFlags.NonPublic);
                    System.Collections.IDictionary dict = field != null ? field.GetValue(null) as System.Collections.IDictionary : null;
                    if (dict != null)
                    {
                        foreach (object val in dict.Values)
                        {
                            AbstractModel m = val as AbstractModel;
                            if (m == null || m.Id == null) continue;
                            string vk = (m.Id.Category + "." + m.Id.Entry).ToUpperInvariant();
                            if (!map.ContainsKey(vk)) map[vk] = m;
                        }
                    }
                    if (map.Count == 0)
                    {
                        foreach (Type t in typeof(ModelDb).Assembly.GetTypes())
                        {
                            if (t == null || t.IsAbstract || !t.IsSubclassOf(typeof(AbstractModel))) continue;
                            if (t.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null) == null) continue;
                            try
                            {
                                AbstractModel m = Activator.CreateInstance(t, true) as AbstractModel;
                                if (m == null || m.Id == null) continue;
                                string vk = (m.Id.Category + "." + m.Id.Entry).ToUpperInvariant();
                                if (!map.ContainsKey(vk)) map[vk] = m;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                _modelsByVocabKey = map;
            }
        }

        private static AbstractModel ResolveModelForVocabKey(int row, string key, AlphaDefectVocab vocab)
        {
            if (_modelsByVocabKey == null || string.IsNullOrEmpty(key)) return null;
            AbstractModel m;
            if (_modelsByVocabKey.TryGetValue(key.ToUpperInvariant(), out m)) return m;
            IList<string> aliases = vocab != null ? vocab.GetAliasNamesForId(row) : null;
            if (aliases != null)
            {
                for (int i = 0; i < aliases.Count; i++)
                {
                    if (!string.IsNullOrEmpty(aliases[i]) && _modelsByVocabKey.TryGetValue(aliases[i].ToUpperInvariant(), out m))
                    {
                        return m;
                    }
                }
            }
            return null;
        }

        private static Dictionary<string, float> ExtractModelFeatures(AbstractModel m, Dictionary<string, List<string>> sigCache)
        {
            var f = new Dictionary<string, float>(StringComparer.Ordinal);
            string category = m.Id != null ? m.Id.Category : "";
            string entry = m.Id != null ? m.Id.Entry : "";
            if (!string.IsNullOrEmpty(category)) f["cat:" + category] = 1.0f;

            try
            {
                CardModel card = m as CardModel;
                if (card != null)
                {
                    f["type:" + card.Type.ToString()] = 1.0f;
                    f["rarity:" + card.Rarity.ToString()] = 1.0f;
                    f["target:" + card.TargetType.ToString()] = 1.0f;
                    try
                    {
                        if (card.Pool != null && card.Pool.Id != null)
                            f["pool:" + card.Pool.Id.Entry] = 1.0f;
                    }
                    catch { }

                    HashSet<string> baseKws = new HashSet<string>(StringComparer.Ordinal);
                    if (card.CanonicalKeywords != null)
                    {
                        foreach (CardKeyword kw in card.CanonicalKeywords)
                        {
                            string ks = kw.ToString();
                            baseKws.Add(ks);
                            f["kw:" + ks] = 1.0f;
                        }
                    }
                    if (card.Tags != null)
                    {
                        foreach (CardTag tag in card.Tags)
                        {
                            f["tag:" + tag.ToString()] = 1.0f;
                        }
                    }

                    int baseCost = -1;
                    bool costsX = false;
                    try
                    {
                        if (card.EnergyCost != null)
                        {
                            baseCost = card.EnergyCost.Canonical;
                            costsX = card.EnergyCost.CostsX;
                        }
                    }
                    catch { }
                    if (baseCost >= 0) f["num:cost"] = Sq(baseCost);
                    if (costsX) f["num:cost_x"] = 1.0f;

                    int baseStar = -1;
                    try { baseStar = card.CanonicalStarCost; } catch { }
                    if (baseStar >= 0) f["num:star_cost"] = Sq(baseStar);

                    Dictionary<string, double> baseVars = ExtractDynamicVars(card.DynamicVars);
                    foreach (KeyValuePair<string, double> kv in baseVars)
                    {
                        f["var:" + kv.Key] = Sq(kv.Value);
                    }

                    // Card upgrade diff features (mirrors content.py upgrade_features)
                    try
                    {
                        CardModel mc = card.ToMutable() as CardModel;
                        if (mc != null && mc.IsUpgradable)
                        {
                            mc.UpgradeInternal();
                            f["up:can"] = 1.0f;
                            int upCost = -1;
                            try
                            {
                                if (mc.EnergyCost != null)
                                {
                                    upCost = mc.EnergyCost.CostsX ? -1 : mc.EnergyCost.GetWithModifiers(CostModifiers.None);
                                }
                            }
                            catch { }
                            if (!costsX && baseCost >= 0 && upCost >= 0 && upCost != baseCost)
                            {
                                f["up:dcost"] = (float)(upCost - baseCost);
                            }

                            int upStar = -1;
                            try { upStar = mc.BaseStarCost; } catch { }
                            if (baseStar >= 0 && upStar >= 0 && upStar != baseStar)
                            {
                                f["up:dstar"] = (float)(upStar - baseStar);
                            }

                            HashSet<string> upKws = new HashSet<string>(StringComparer.Ordinal);
                            if (mc.Keywords != null)
                            {
                                foreach (CardKeyword kw in mc.Keywords) upKws.Add(kw.ToString());
                            }
                            foreach (string k in upKws)
                            {
                                if (!baseKws.Contains(k)) f["up:kw+:" + k] = 1.0f;
                            }
                            foreach (string k in baseKws)
                            {
                                if (!upKws.Contains(k)) f["up:kw-:" + k] = 1.0f;
                            }

                            Dictionary<string, double> upVars = ExtractDynamicVars(mc.DynamicVars);
                            foreach (KeyValuePair<string, double> kv in upVars)
                            {
                                double bVal;
                                if (!baseVars.TryGetValue(kv.Key, out bVal))
                                {
                                    f["up:var+:" + kv.Key] = Sq(kv.Value);
                                }
                                else if (Math.Abs(kv.Value - bVal) > 1e-9)
                                {
                                    f["up:dvar:" + kv.Key] = Sq(kv.Value) - Sq(bVal);
                                }
                            }
                        }
                    }
                    catch { }
                }
                else if (m is RelicModel)
                {
                    RelicModel r = (RelicModel)m;
                    f["rarity:" + r.Rarity.ToString()] = 1.0f;
                    try { if (r.Pool != null && r.Pool.Id != null) f["pool:" + r.Pool.Id.Entry] = 1.0f; } catch { }
                    foreach (KeyValuePair<string, double> kv in ExtractDynamicVars(r.DynamicVars))
                        f["var:" + kv.Key] = Sq(kv.Value);
                }
                else if (m is PotionModel)
                {
                    PotionModel p = (PotionModel)m;
                    f["rarity:" + p.Rarity.ToString()] = 1.0f;
                    f["usage:" + p.Usage.ToString()] = 1.0f;
                    f["target:" + p.TargetType.ToString()] = 1.0f;
                    try
                    {
                        foreach (PotionPoolModel pp in ModelDb.AllPotionPools)
                        {
                            if (pp == null || pp.AllPotions == null) continue;
                            foreach (PotionModel pm in pp.AllPotions)
                            {
                                if (pm != null && pm.Id == p.Id && pp.Id != null)
                                {
                                    f["pool:" + pp.Id.Entry] = 1.0f;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                    foreach (KeyValuePair<string, double> kv in ExtractDynamicVars(p.DynamicVars))
                        f["var:" + kv.Key] = Sq(kv.Value);
                }
                else if (m is PowerModel)
                {
                    PowerModel pw = (PowerModel)m;
                    f["type:" + pw.Type.ToString()] = 1.0f;
                    f["stack:" + pw.StackType.ToString()] = 1.0f;
                    foreach (KeyValuePair<string, double> kv in ExtractDynamicVars(pw.DynamicVars))
                        f["var:" + kv.Key] = Sq(kv.Value);
                }
                else if (m is MonsterModel)
                {
                    MonsterModel mo = (MonsterModel)m;
                    f["num:min_hp"] = Sq(mo.MinInitialHp);
                    f["num:max_hp"] = Sq(mo.MaxInitialHp);
                }
                else if (m is EncounterModel)
                {
                    EncounterModel en = (EncounterModel)m;
                    f["room:" + en.RoomType.ToString()] = 1.0f;
                    if (en.IsWeak) f["num:weak"] = 1.0f;
                }
                else if (string.Equals(category, "ENCHANTMENT", StringComparison.OrdinalIgnoreCase))
                {
                    Dictionary<string, float> enchEff;
                    if (!string.IsNullOrEmpty(entry) && EnchantEffects.TryGetValue(entry, out enchEff))
                    {
                        foreach (KeyValuePair<string, float> kv in enchEff)
                            f[kv.Key] = kv.Value;
                    }
                }
            }
            catch { }

            // Effect signatures (IL hooks, command calls, ModelDb generic references)
            try
            {
                Type mt = m.GetType();
                string typeName = mt.FullName ?? mt.Name;
                List<string> sigs;
                if (!sigCache.TryGetValue(typeName, out sigs))
                {
                    sigs = ExtractSignature(mt);
                    sigCache[typeName] = sigs;
                }
                for (int i = 0; i < sigs.Count; i++)
                {
                    f["sig:" + sigs[i]] = 1.0f;
                }
            }
            catch { }

            return f;
        }

        private static Dictionary<string, double> ExtractDynamicVars(DynamicVarSet dynVars)
        {
            var res = new Dictionary<string, double>(StringComparer.Ordinal);
            if (dynVars == null) return res;
            try
            {
                foreach (KeyValuePair<string, DynamicVar> kv in dynVars)
                {
                    if (kv.Value != null) res[kv.Key] = (double)kv.Value.BaseValue;
                }
            }
            catch { }
            return res;
        }

        private static List<string> ExtractSignature(Type t)
        {
            var sig = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.IsVirtual && !m.IsSpecialName)
                    {
                        MethodInfo baseDef = m.GetBaseDefinition();
                        if (baseDef != null && baseDef.DeclaringType != t)
                        {
                            sig.Add("hook:" + m.Name);
                        }
                    }
                }
                List<MethodInfo> methods = new List<MethodInfo>();
                CollectMethodsRecursive(t, methods);
                for (int mi = 0; mi < methods.Count; mi++)
                {
                    MethodInfo m = methods[mi];
                    MethodBody body = null;
                    try { body = m.GetMethodBody(); } catch { }
                    byte[] il = body != null ? body.GetILAsByteArray() : null;
                    if (il == null || il.Length < 5) continue;

                    Type[] typeArgs = (m.DeclaringType != null && m.DeclaringType.IsGenericType) ? m.DeclaringType.GetGenericArguments() : null;
                    Type[] methodArgs = m.IsGenericMethod ? m.GetGenericArguments() : null;

                    for (int i = 0; i + 4 < il.Length; i++)
                    {
                        byte op = il[i];
                        bool isCall = op == 0x28 || op == 0x6F || op == 0x73;
                        bool isFtn = op == 0xFE && i + 5 < il.Length && il[i + 1] == 0x06;
                        if (!isCall && !isFtn) continue;
                        int token = BitConverter.ToInt32(il, isFtn ? i + 2 : i + 1);
                        int table = (token >> 24) & 0xFF;
                        if (table != 0x06 && table != 0x0A && table != 0x2B) continue;

                        MethodBase callee = null;
                        try { callee = m.Module.ResolveMethod(token, typeArgs, methodArgs); } catch { }
                        if (callee == null) continue;

                        Type dt = callee.DeclaringType;
                        if (dt != null && dt.Namespace != null && dt.Namespace.StartsWith("MegaCrit.Sts2.Core.Commands", StringComparison.Ordinal) && !dt.Name.StartsWith("<", StringComparison.Ordinal))
                        {
                            sig.Add("cmd:" + dt.Name + "." + callee.Name);
                        }

                        if (callee is MethodInfo && ((MethodInfo)callee).IsGenericMethod)
                        {
                            AddModelRefTypeArgs(sig, ((MethodInfo)callee).GetGenericArguments(), t);
                        }
                        if (dt != null && dt.IsGenericType)
                        {
                            AddModelRefTypeArgs(sig, dt.GetGenericArguments(), t);
                        }
                    }
                }
            }
            catch { }
            return new List<string>(sig);
        }

        private static void AddModelRefTypeArgs(SortedSet<string> sig, Type[] args, Type ownerType)
        {
            if (args == null) return;
            for (int i = 0; i < args.Length; i++)
            {
                Type ga = args[i];
                if (ga != null && ga.IsSubclassOf(typeof(AbstractModel)) && !ga.IsAbstract && ga != ownerType)
                {
                    try
                    {
                        string cat = ModelDb.GetCategory(ga).ToUpperInvariant();
                        string ent = ModelDb.GetEntry(ga);
                        sig.Add("ref:" + cat + "." + ent);
                    }
                    catch { }
                }
            }
        }

        private static void CollectMethodsRecursive(Type t, List<MethodInfo> outList)
        {
            if (t == null) return;
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!m.IsAbstract && !m.ContainsGenericParameters) outList.Add(m);
            }
            foreach (Type nested in t.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (!nested.ContainsGenericParameters) CollectMethodsRecursive(nested, outList);
            }
        }
    }
}
