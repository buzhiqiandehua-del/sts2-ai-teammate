using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

public class Program
{
    public static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string path = Path.Combine(@"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64", name);
            if (File.Exists(path)) return Assembly.LoadFrom(path);
            return null;
        };
        Runner.Run();
    }
}

public class Runner
{
    const string STS2 = @"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64/sts2.dll";
    static Assembly asm;
    static Type[] allTypes;

    static Type[] SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static string Fmt(string s) { return s == null ? "" : s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

    static Type T(string n) { return allTypes.FirstOrDefault(t => t.Name == n); }

    static string Sig(MethodBase m)
    {
        if (m == null) return "NULL";
        string ps = string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name));
        string ret = (m as MethodInfo) != null ? ((MethodInfo)m).ReturnType.Name : "void";
        return ret + " " + m.Name + "(" + ps + ")";
    }

    static void DumpType(Type t, int depth)
    {
        Console.WriteLine("TYPE\t" + t.FullName + "\tbase=" + (t.BaseType == null ? "" : t.BaseType.Name) + "\tabstract=" + t.IsAbstract);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  PROP\t" + p.PropertyType.Name + "\t" + p.Name);
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  FIELD\t" + f.FieldType.Name + "\t" + f.Name);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (!m.IsSpecialName) Console.WriteLine("  METHOD\t" + Sig(m) + (m.IsVirtual ? " virtual" : ""));
    }

    static string IdOf(object obj, Type t)
    {
        try
        {
            var idProp = t.GetProperty("Id");
            object id = idProp != null ? idProp.GetValue(obj, null) : null;
            if (id == null) return "";
            var entry = id.GetType().GetProperty("Entry");
            object e = entry != null ? entry.GetValue(id, null) : null;
            return e == null ? id.ToString() : e.ToString();
        }
        catch { return "?"; }
    }

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        allTypes = SafeTypes(asm);
        Console.WriteLine("=== ASSEMBLY " + asm.GetName().Name + " " + asm.GetName().Version + " types=" + allTypes.Length);

        // ---------------------------------------------------------------
        // A. AfflictionModel subclasses
        // ---------------------------------------------------------------
        Console.WriteLine("\n=== SECTION A: AfflictionModel");
        Type affBase = T("AfflictionModel");
        Console.WriteLine("AFF_BASE\t" + (affBase == null ? "NULL" : affBase.FullName) + "\tabstract=" + (affBase != null && affBase.IsAbstract));
        if (affBase != null) DumpType(affBase, 0);
        int affCount = 0;
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.ContainsGenericParameters) continue;
            if (affBase == null || !affBase.IsAssignableFrom(t)) continue;
            if (t == affBase) continue;
            affCount++;
            string id = "";
            try
            {
                object inst = Activator.CreateInstance(t, true);
                id = IdOf(inst, t);
            }
            catch (Exception ex) { id = "CTOR_FAIL:" + ex.GetType().Name; }
            Console.WriteLine("AFFLICTION\t" + t.Name + "\t" + t.FullName + "\tabstract=" + t.IsAbstract + "\tid=" + Fmt(id));
            DumpType(t, 1);
        }
        Console.WriteLine("AFFLICTION_COUNT\t" + affCount);

        // ---------------------------------------------------------------
        // B. CardRarity enum + counts
        // ---------------------------------------------------------------
        Console.WriteLine("\n=== SECTION B: CardRarity");
        Type rarityEnum = allTypes.FirstOrDefault(t => t.IsEnum && t.Name == "CardRarity");
        if (rarityEnum != null) Console.WriteLine("RARITY_ENUM\t" + string.Join(",", Enum.GetNames(rarityEnum)));

        Type cardBase = T("CardModel");
        Type cardTypeEnum = allTypes.FirstOrDefault(t => t.IsEnum && t.Name == "CardType");
        if (cardTypeEnum != null) Console.WriteLine("CARDTYPE_ENUM\t" + string.Join(",", Enum.GetNames(cardTypeEnum)));

        var buckets = new Dictionary<string, List<object>>();
        var instOf = new Dictionary<string, Type>();
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            object c = null;
            try { c = Activator.CreateInstance(t, true); } catch { continue; }
            if (c == null) continue;
            object rar = null;
            try { rar = t.GetProperty("Rarity").GetValue(c, null); } catch { }
            string r = rar == null ? "NULL" : rar.ToString();
            if (!buckets.ContainsKey(r)) buckets[r] = new List<object>();
            buckets[r].Add(c);
            instOf[t.Name] = t;
        }
        var bucketKeys = new List<string>(buckets.Keys);
        bucketKeys.Sort(StringComparer.Ordinal);
        foreach (var bk in bucketKeys)
            Console.WriteLine("RARITY_BUCKET\t" + bk + "\t" + buckets[bk].Count);

        // ---------------------------------------------------------------
        // C. Ancient cards
        // ---------------------------------------------------------------
        DumpBucket(buckets, "Ancient", "ANCIENT", cardBase, cardTypeEnum);
        DumpBucket(buckets, "Token", "TOKEN", cardBase, cardTypeEnum);
        DumpBucket(buckets, "Event", "EVENT", cardBase, cardTypeEnum);

        // ---------------------------------------------------------------
        // D. RestSite decision surface
        // ---------------------------------------------------------------
        Console.WriteLine("\n=== SECTION D: RestSiteOption surface");
        Type mend = allTypes.FirstOrDefault(t => t.Name == "MendRestSiteOption");
        Type evolve = allTypes.FirstOrDefault(t => t.Name == "EvolveRestSiteOption");
        Type healT = allTypes.FirstOrDefault(t => t.Name == "HealRestSiteOption");
        Type rso = T("RestSiteOption");
        if (rso != null) DumpType(rso, 0);
        if (mend != null) DumpType(mend, 0);
        if (evolve != null) DumpType(evolve, 0);
        if (healT != null) DumpType(healT, 0);

        Type ntm = T("NTargetManager");
        if (ntm != null) DumpType(ntm, 0);

        Type nrsr = T("NRestSiteRoom");
        if (nrsr != null)
        {
            Console.WriteLine("NRSR\t" + nrsr.FullName + " base=" + (nrsr.BaseType == null ? "" : nrsr.BaseType.Name));
            foreach (var p in nrsr.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  NRSR_PROP\t" + p.PropertyType.Name + "\t" + p.Name);
            foreach (var m in nrsr.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!m.IsSpecialName) Console.WriteLine("  NRSR_METHOD\t" + Sig(m));
        }

        // ---------------------------------------------------------------
        // E. Sync + command surface used by the Mend prefix
        // ---------------------------------------------------------------
        Console.WriteLine("\n=== SECTION E: sync/heal surface");
        Type pcs = T("PlayerChoiceSynchronizer");
        if (pcs != null)
        {
            Console.WriteLine("PCS\t" + pcs.FullName);
            foreach (var m in pcs.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                if (!m.IsSpecialName && (m.Name.Contains("Choice") || m.Name.Contains("Reserve") || m.Name.Contains("Sync")))
                    Console.WriteLine("  PCS_METHOD\t" + Sig(m) + (m.IsStatic ? " static" : ""));
        }
        Type pcr = T("PlayerChoiceResult");
        if (pcr != null)
        {
            Console.WriteLine("PCR\t" + pcr.FullName);
            foreach (var m in pcr.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (!m.IsSpecialName && m.Name.StartsWith("From")) Console.WriteLine("  PCR_FACTORY\t" + Sig(m));
        }
        Type creatureCmd = T("CreatureCmd");
        if (creatureCmd != null)
        {
            foreach (var m in creatureCmd.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (m.Name == "Heal" || m.Name == "Damage" || m.Name == "GainMaxHp")
                    Console.WriteLine("  CREATURECMD\t" + Sig(m));
        }
        Type hook = T("Hook");
        if (hook != null)
        {
            foreach (var m in hook.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (m.Name.Contains("RestSiteHeal")) Console.WriteLine("  HOOK\t" + Sig(m));
        }

        // ---------------------------------------------------------------
        // F. Affliction related powers
        // ---------------------------------------------------------------
        Console.WriteLine("\n=== SECTION F: affliction powers");
        Type powerBase = T("PowerModel");
        string[] want = { "ChainsOfBinding", "Tangled", "Galvanic", "Hex", "Ringing", "Smoggy", "Tainted", "VitalSpark", "Doom" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.ContainsGenericParameters) continue;
            if (powerBase != null && !powerBase.IsAssignableFrom(t) && !(t.BaseType != null && t.BaseType.Name.Contains("Power"))) continue;
            if (!want.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
            Console.WriteLine("POWER\t" + t.Name + "\t" + t.FullName);
        }
    }

    static void DumpBucket(Dictionary<string, List<object>> buckets, string key, string tag, Type cardBase, Type cardTypeEnum)
    {
        Console.WriteLine("\n=== " + tag + " cards");
        List<object> list;
        if (!buckets.TryGetValue(key, out list)) { Console.WriteLine(tag + "_COUNT\t0"); return; }
        foreach (var c in list)
        {
            Type t = c.GetType();
            string id = IdOf(c, t);
            string type = "", cost = "", kw = "", vars = "", upg = "";
            try { type = t.GetProperty("Type").GetValue(c, null).ToString(); } catch { }
            try
            {
                object ec = t.GetProperty("EnergyCost").GetValue(c, null);
                if (ec != null)
                {
                    var gw = ec.GetType().GetMethod("GetWithModifiers");
                    object v = gw.Invoke(ec, new object[] { Enum.Parse(allTypes.First(x => x.IsEnum && x.Name == "CostModifiers"), "All") });
                    cost = v.ToString();
                }
            }
            catch { }
            try
            {
                object k = t.GetProperty("Keywords").GetValue(c, null);
                if (k is System.Collections.IEnumerable) kw = string.Join("|", ((System.Collections.IEnumerable)k).Cast<object>().Select(o => o.ToString()));
            }
            catch { }
            try
            {
                object mv = t.GetProperty("MaxUpgradeLevel").GetValue(c, null);
                upg = mv == null ? "" : mv.ToString();
            }
            catch { }
            try
            {
                object dv = t.GetProperty("DynamicVars").GetValue(c, null);
                if (dv is System.Collections.IEnumerable)
                {
                    var parts = new List<string>();
                    foreach (var item in (System.Collections.IEnumerable)dv)
                    {
                        if (item == null) continue;
                        var it = item.GetType();
                        string nm = ""; string val = "";
                        try { nm = it.GetProperty("Name").GetValue(item, null).ToString(); } catch { }
                        try
                        {
                            var baseV = it.GetProperty("BaseValue").GetValue(item, null);
                            val = baseV == null ? "" : baseV.ToString();
                        }
                        catch { }
                        parts.Add(nm + "=" + val);
                    }
                    vars = string.Join(",", parts);
                }
            }
            catch { }
            Console.WriteLine(tag + "\t" + t.Name + "\t" + Fmt(id) + "\ttype=" + type + "\tcost=" + cost + "\tupg=" + upg + "\tkw=" + Fmt(kw) + "\tvars=" + Fmt(vars));
        }
        Console.WriteLine(tag + "_COUNT\t" + list.Count);
    }
}
