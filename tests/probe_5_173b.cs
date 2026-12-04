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
    static Type[] allTypes;

    static string Fmt(string s) { return s == null ? "" : s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        try { allTypes = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(x => x != null).ToArray(); }
        Console.WriteLine("=== types=" + allTypes.Length);

        SectionB_RestSiteOptions();
        SectionC_MapPoint();
        SectionD_RelicsAndCards();
        SectionE_Services();
        Console.Out.Flush();
    }

    static void SectionB_RestSiteOptions()
    {
        Console.WriteLine("\n=== SECTION B: RestSiteOption (reflection only, no instantiation)");
        Type rso = allTypes.FirstOrDefault(t => t.Name == "RestSiteOption");
        Console.WriteLine("BASE\t" + (rso == null ? "NULL" : rso.FullName) + "\tabstract=" + (rso != null && rso.IsAbstract));
        if (rso != null)
        {
            foreach (var p in rso.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("\tBASE_P\t" + p.PropertyType.Name + "\t" + p.Name);
            foreach (var m in rso.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.WriteLine("\tBASE_M\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                    string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            }
            foreach (var f in rso.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("\tBASE_F\t" + f.FieldType.Name + "\t" + f.Name);
        }
        int n = 0;
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.ContainsGenericParameters) continue;
            if (rso == null || !rso.IsAssignableFrom(t) || t == rso) continue;
            n++;
            Console.WriteLine("RSO\t" + t.Name + "\tfull=" + t.FullName + "\tabstract=" + t.IsAbstract);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\tP\t" + p.PropertyType.Name + "\t" + p.Name + "\tabstract=" + (p.GetGetMethod(true) != null && p.GetGetMethod(true).IsAbstract));
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.WriteLine("\tM\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                    string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\tF\t" + f.FieldType.Name + "\t" + f.Name);
        }
        Console.WriteLine("RSO_CONCRETE_COUNT\t" + n);
    }

    static void SectionC_MapPoint()
    {
        Console.WriteLine("\n=== SECTION C: MapPoint / ActMap");
        string[] want = { "MapPoint", "MapCoord", "MapPointType", "ActMap", "MapPointRoomType" };
        foreach (var t in allTypes)
        {
            if (!want.Contains(t.Name)) continue;
            Console.WriteLine("MAPTYPE\t" + t.FullName + "\tenum=" + t.IsEnum + "\tnested=" + t.IsNested);
            if (t.IsEnum)
            {
                Console.WriteLine("\tVALUES\t" + string.Join(",", Enum.GetNames(t)));
                continue;
            }
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length > 0) continue;
                Console.WriteLine("\tPROP\t" + p.PropertyType.Name + "\t" + p.Name + "\tpublic=" + (p.GetGetMethod(true) != null && p.GetGetMethod(true).IsPublic));
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("\tFIELD\t" + f.FieldType.Name + "\t" + f.Name);
        }
    }

    static void SectionD_RelicsAndCards()
    {
        Console.WriteLine("\n=== SECTION D: quest-related relics");
        Type relicBase = allTypes.FirstOrDefault(t => t.Name == "RelicModel");
        string[] relicWant = { "Byrd", "Girya", "Shovel", "MeatCleaver", "Pumpkin", "MiniatureTent", "RegalPillow",
            "DreamCatcher", "TinyMailbox", "StoneHumidifier", "Bird", "Egg" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || relicBase == null || !relicBase.IsAssignableFrom(t)) continue;
            if (!relicWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
            string id = "?";
            try
            {
                object r = Activator.CreateInstance(t, true);
                object idd = t.GetProperty("Id").GetValue(r, null);
                object e = idd.GetType().GetProperty("Entry").GetValue(idd, null);
                id = e == null ? "?" : e.ToString();
            }
            catch (Exception ex) { id = "CTOR_FAIL:" + ex.GetType().Name; }
            Console.WriteLine("RELIC\t" + t.Name + "\t" + id);
            foreach (var prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\tP\t" + prop.PropertyType.Name + "\t" + prop.Name);
        }

        Console.WriteLine("\n=== SECTION D2: quest-related cards");
        Type cardBase = allTypes.FirstOrDefault(t => t.Name == "CardModel");
        string[] cardWant = { "Byrd", "Abundance", "GodByrd", "Swoop" };
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            if (!cardWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
            string id = "?";
            try
            {
                object c = Activator.CreateInstance(t, true);
                object idd = t.GetProperty("Id").GetValue(c, null);
                object e = idd.GetType().GetProperty("Entry").GetValue(idd, null);
                id = e == null ? "?" : e.ToString();
            }
            catch (Exception ex) { id = "CTOR_FAIL:" + ex.GetType().Name; }
            Console.WriteLine("CARD\t" + t.Name + "\t" + id);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.WriteLine("\tM\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                    string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            }
        }
    }

    static void SectionE_Services()
    {
        Console.WriteLine("\n=== SECTION E: rest-site / quest services");
        string[] svcWant = { "RestSite", "Quest", "RelicGain", "CardCmd" };
        foreach (var t in allTypes)
        {
            if ((!t.IsClass && !t.IsInterface) || t.IsNested) continue;
            if (!svcWant.Any(w => t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName).ToArray();
            if (methods.Length == 0) continue;
            Console.WriteLine("SVC\t" + t.Name + "\tfull=" + t.FullName + "\tstatic=" + (t.IsAbstract && t.IsSealed));
            foreach (var m in methods)
            {
                if (!(m.IsPublic || m.IsFamily || m.IsAssembly)) continue;
                Console.WriteLine("\t M\t" + m.ReturnType.Name + "\t" + m.Name + "(" +
                    string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            }
        }
    }
}
