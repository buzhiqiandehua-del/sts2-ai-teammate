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

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        allTypes = SafeTypes(asm);

        Console.WriteLine("=== ASSEMBLY " + asm.GetName().Name + " " + asm.GetName().Version + " types=" + allTypes.Length);

        // ------------------------------------------------------------------
        // A. CardType.Quest cards
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== SECTION A: CardType.Quest");
        Type cardBase = allTypes.FirstOrDefault(t => t.Name == "CardModel");
        object questEnum = null;
        foreach (var t in allTypes)
        {
            if (t.IsEnum && t.Name == "CardType")
            {
                Console.WriteLine("CARD_TYPE_ENUM\t" + t.FullName + "\t" + string.Join(",", Enum.GetNames(t)));
                questEnum = Enum.Parse(t, "Quest");
            }
        }
        var quests = new List<object>();
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            object c = null;
            try { c = Activator.CreateInstance(t, true); } catch { continue; }
            if (c == null) continue;
            object type = null;
            try { type = t.GetProperty("Type").GetValue(c, null); } catch { }
            if (type == null || questEnum == null) continue;
            if (!type.Equals(questEnum)) continue;
            quests.Add(c);
            Console.WriteLine("QUEST\t" + t.Name + "\t" + Fmt(cardBase.GetProperty("Id") != null ? IdEntry(c) : ""));
            DumpCard(c, t);
        }
        Console.WriteLine("QUEST_COUNT\t" + quests.Count);

        // ------------------------------------------------------------------
        // B. RestSiteOption subclasses
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== SECTION B: RestSiteOption");
        Type rso = allTypes.FirstOrDefault(t => t.Name == "RestSiteOption");
        Console.WriteLine("RESTSITEOPTION_BASE\t" + (rso == null ? "NULL" : rso.FullName) + "\tabstract=" + (rso != null && rso.IsAbstract));
        int rsoCount = 0;
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.ContainsGenericParameters) continue;
            if (rso == null || !rso.IsAssignableFrom(t)) continue;
            if (t == rso) continue;
            Console.WriteLine("RSO\t" + t.Name + "\tfull=" + t.FullName + "\tabstract=" + t.IsAbstract);
            rsoCount++;
            DumpTypeMembers(t, 1);
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch (Exception ex) { Console.WriteLine("\t CTOR_FAIL\t" + Fmt(ex.GetType().Name + ": " + ex.Message)); }
            if (inst != null) DumpInstance(inst, t, 1);
        }
        Console.WriteLine("RSO_CONCRETE_COUNT\t" + rsoCount);

        // ------------------------------------------------------------------
        // C. MapPoint / map node quest plumbing
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== SECTION C: MapPoint");
        foreach (var t in allTypes)
        {
            if (t.Name != "MapPoint" && t.Name != "MapCoord" && t.Name != "MapPointType" && t.Name != "MapPointRoomType") continue;
            Console.WriteLine("MAPTYPE\t" + t.FullName + "\tenum=" + t.IsEnum);
            if (t.IsEnum) { Console.WriteLine("\tVALUES\t" + string.Join(",", Enum.GetNames(t))); continue; }
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                Console.WriteLine("\tPROP\t" + p.PropertyType.Name + "\t" + p.Name);
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                Console.WriteLine("\tFIELD\t" + f.FieldType.Name + "\t" + f.Name);
            }
        }

        // ------------------------------------------------------------------
        // D. Relics / companion cards behind the quests
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== SECTION D: quest-related relics & cards");
        Type relicBase = allTypes.FirstOrDefault(t => t.Name == "RelicModel");
        string[] relicWant = { "Byrd", "Girya", "Shovel", "MeatCleaver", "Pumpkin", "MiniatureTent", "RegalPillow",
            "DreamCatcher", "TinyMailbox", "StoneHumidifier", "Bird", "Egg", "Dowsing", "Lantern", "Spoils" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || relicBase == null || !relicBase.IsAssignableFrom(t)) continue;
            bool hit = relicWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) continue;
            object r = null;
            try { r = Activator.CreateInstance(t, true); } catch { }
            Console.WriteLine("RELIC\t" + t.Name + "\t" + (r != null ? IdEntry(r) : "?"));
            if (r != null)
            {
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.GetIndexParameters().Length > 0) continue;
                    object v = null;
                    try { v = p.GetValue(r, null); } catch { continue; }
                    if (v == null) continue;
                    string s = v as string;
                    if (s != null) { Console.WriteLine("\t RVAL\t" + p.Name + " = " + Fmt(s)); continue; }
                    if (v.GetType().IsPrimitive || v is Enum) Console.WriteLine("\t RVAL\t" + p.Name + " = " + v);
                }
            }
            DumpTypeMembers(t, 1);
        }

        Console.WriteLine("\n=== SECTION D2: quest-related CARD classes");
        string[] cardWant = { "Byrd", "Abundance", "GodByrd", "Swoop", "Dowsing", "Spoils", "Lantern", "Egg" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            bool hit = cardWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) continue;
            object c = null;
            try { c = Activator.CreateInstance(t, true); } catch { continue; }
            if (c == null) continue;
            Console.WriteLine("CARD\t" + t.Name + "\t" + IdEntry(c));
            DumpCard(c, t);
        }

        // ------------------------------------------------------------------
        // E. rest-site / quest service classes
        // ------------------------------------------------------------------
        Console.WriteLine("\n=== SECTION E: services");
        string[] svcWant = { "RestSite", "Quest", "MapPoint", "Event" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass && !t.IsInterface) continue;
            bool hit = svcWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) continue;
            if (t.IsNested) continue;
            if (t.Name == "RestSiteOption") continue;
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName).ToArray();
            if (methods.Length == 0) continue;
            Console.WriteLine("SVC\t" + t.Name + "\tstatic=" + (t.IsAbstract && t.IsSealed));
            foreach (var m in methods)
            {
                Console.WriteLine("\t M\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                    string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            }
        }
    }

    static string IdEntry(object card)
    {
        try
        {
            object id = card.GetType().GetProperty("Id").GetValue(card, null);
            if (id == null) return "?";
            object e = id.GetType().GetProperty("Entry").GetValue(id, null);
            return e == null ? "?" : e.ToString();
        }
        catch { return "?"; }
    }

    static void DumpCard(object c, Type t)
    {
        Type ct = c.GetType();
        foreach (var pn in new string[] { "Type", "Rarity", "TargetType", "MaxUpgradeLevel" })
        {
            try
            {
                var p = ct.GetProperty(pn);
                if (p != null) Console.WriteLine("\t " + pn + " = " + p.GetValue(c, null));
            }
            catch { }
        }
        try
        {
            Object cost = ct.GetProperty("EnergyCost").GetValue(c, null);
            if (cost != null)
            {
                object canon = cost.GetType().GetProperty("Canonical").GetValue(cost, null);
                Console.WriteLine("\t COST = " + canon);
            }
        }
        catch { }
        try
        {
            var dv = ct.GetProperty("DynamicVars").GetValue(c, null) as System.Collections.IEnumerable;
            if (dv != null)
            {
                foreach (var kv in dv)
                {
                    if (kv == null) continue;
                    var kt = kv.GetType();
                    var key = kt.GetProperty("Key").GetValue(kv, null);
                    var val = kt.GetProperty("Value").GetValue(kv, null);
                    object bv = null;
                    if (val != null) { var bp = val.GetType().GetProperty("BaseValue"); if (bp != null) bv = bp.GetValue(val, null); }
                    Console.WriteLine("\t VAR\t" + key + " = " + bv);
                }
            }
        }
        catch { }
        DumpTypeMembers(t, 1);
    }

    static void DumpTypeMembers(Type t, int indent)
    {
        string pad = new string('\t', indent);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            Console.WriteLine(pad + "P\t" + p.PropertyType.Name + "\t" + p.Name + "\tpublic=" + (p.GetGetMethod(true) != null && p.GetGetMethod(true).IsPublic));
        }
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName) continue;
            if (m.Name.StartsWith("get_") || m.Name.StartsWith("set_")) continue;
            if (m.Name == "ToString" || m.Name == "Equals" || m.Name == "GetHashCode") continue;
            Console.WriteLine(pad + "M\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
        }
    }

    static void DumpInstance(object inst, Type t, int indent)
    {
        string pad = new string('\t', indent);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object v = null;
            try { v = p.GetValue(inst, null); } catch { continue; }
            if (v == null) continue;
            if (v is string || v.GetType().IsPrimitive || v is Enum)
                Console.WriteLine(pad + "IVAL\t" + p.Name + " = " + Fmt(v.ToString()));
        }
    }
}
