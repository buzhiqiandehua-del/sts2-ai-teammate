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

    static string Clean(string s)
    {
        if (s == null) return "";
        s = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        if (s.Length > 140) s = s.Substring(0, 140) + "...";
        return s;
    }

    static IEnumerable<string> StringsOf(MethodBase m)
    {
        if (m == null) return new string[0];
        var body = m.GetMethodBody();
        if (body == null) return new string[0];
        byte[] il = body.GetILAsByteArray();
        if (il == null) return new string[0];
        var outp = new List<string>();
        Module mod = m.Module;
        for (int i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] != 0x72) continue; // ldstr
            int tok = BitConverter.ToInt32(il, i + 1);
            try
            {
                string s = mod.ResolveString(tok);
                if (!string.IsNullOrEmpty(s) && !outp.Contains(s)) outp.Add(s);
            }
            catch { }
        }
        return outp;
    }

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        try { allTypes = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(x => x != null).ToArray(); }

        Console.WriteLine("=== A: RestSiteOption OptionId literals + OnSelect strings");
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract) continue;
            if (t.Name == null || !t.Name.EndsWith("RestSiteOption")) continue;
            if (t.Name == "RestSiteOption") continue;
            Console.WriteLine("OPT\t" + t.Name);
            var idGet = t.GetMethod("get_OptionId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Console.WriteLine("\t OptionIdStrings\t" + string.Join(" | ", StringsOf(idGet).Select(Clean).ToArray()));
            var onsel = t.GetMethod("OnSelect", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Console.WriteLine("\t OnSelectStrings\t" + string.Join(" | ", StringsOf(onsel).Select(Clean).ToArray()));
            var gen = t.GetMethod("Generate", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (gen != null) Console.WriteLine("\t GenerateStatic\ttrue");
            var en = t.GetProperty("IsEnabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (en != null)
            {
                var g = en.GetGetMethod(true);
                Console.WriteLine("\t IsEnabledStrings\t" + string.Join(" | ", StringsOf(g).Select(Clean).ToArray()));
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\t F\t" + f.FieldType.Name + "\t" + f.Name);
        }

        Console.WriteLine("\n=== B: Player / Deck / Relic plumbing");
        foreach (var tn in new string[] { "Player", "CardPile", "RelicModel", "PlayerCombatState" })
        {
            var t = allTypes.FirstOrDefault(x => x.Name == tn);
            if (t == null) { Console.WriteLine("MISSING\t" + tn); continue; }
            Console.WriteLine("TYPE\t" + t.FullName);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0) continue;
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name);
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("\t F\t" + f.FieldType.Name + "\t" + f.Name);
        }

        Console.WriteLine("\n=== C: RunState act index / IRunState");
        foreach (var t in allTypes)
        {
            if (t.Name != "IRunState" && t.Name != "RunState" && t.Name != "ActMap" && t.Name != "RunManager") continue;
            Console.WriteLine("TYPE\t" + t.FullName + "\tiface=" + t.IsInterface);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0) continue;
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name);
            }
        }

        Console.WriteLine("\n=== D: quest card instance state (Dowsing.RoomsEntered / SpoilsMap)");
        Type cardBase = allTypes.FirstOrDefault(t => t.Name == "CardModel");
        foreach (var tn in new string[] { "Dowsing", "SpoilsMap", "ByrdonisEgg", "LanternKey" })
        {
            var t = allTypes.FirstOrDefault(x => x.Name == tn && cardBase != null && cardBase.IsAssignableFrom(x));
            if (t == null) { Console.WriteLine("MISSING_CARD\t" + tn); continue; }
            Console.WriteLine("QUESTCARD\t" + tn);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name + "\tpublic=" + (p.GetGetMethod(true) != null && p.GetGetMethod(true).IsPublic));
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\t F\t" + f.FieldType.Name + "\t" + f.Name);
        }

        Console.WriteLine("\n=== E: MapCoord / SpoilsCoord type");
        var mc = allTypes.FirstOrDefault(x => x.Name == "MapCoord");
        if (mc != null)
        {
            Console.WriteLine("MapCoord\t" + mc.FullName + "\tisStruct=" + mc.IsValueType);
            foreach (var p in mc.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name);
            foreach (var f in mc.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("\t F\t" + f.FieldType.Name + "\t" + f.Name);
            foreach (var m in mc.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.WriteLine("\t M\t" + m.ReturnType.Name + "\t" + m.Name);
            }
        }
        Console.Out.Flush();
    }
}
