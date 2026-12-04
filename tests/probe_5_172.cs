using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

public class Program
{
    public static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string path = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(path)) return Assembly.LoadFrom(path);
            return null;
        };
        Runner.Run();
    }
}

public class Runner
{
    const string STS2 = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll";

    static object GetProp(object o, string name)
    {
        if (o == null) return null;
        try
        {
            Type t = o.GetType();
            while (t != null)
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
                t = t.BaseType;
            }
        }
        catch { }
        return null;
    }

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        Type cardBase = asm.GetTypes().FirstOrDefault(t => t.Name == "CardModel" && t.IsClass);

        var subs = new List<Type>();
        foreach (var t in asm.GetTypes())
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            subs.Add(t);
        }
        subs.Sort(delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });

        var powerRows = new List<string>();
        var silentRows = new List<string>();
        int inst = 0;
        foreach (Type t in subs)
        {
            object card = null;
            try { card = Activator.CreateInstance(t, true); }
            catch
            {
                try { card = FormatterServices.GetUninitializedObject(t); } catch { }
            }
            if (card == null) continue;
            inst++;

            object typeVal = GetProp(card, "Type");
            object idVal = GetProp(card, "Id");
            string entry = "?";
            if (idVal != null)
            {
                object e = GetProp(idVal, "Entry");
                if (e != null) entry = e.ToString();
            }
            string typeName = typeVal != null ? typeVal.ToString() : "?";

            object cost = GetProp(card, "EnergyCost");
            string costStr = "?";
            if (cost != null)
            {
                object canon = GetProp(cost, "Canonical");
                costStr = canon != null ? canon.ToString() : "?";
            }

            object rarity = GetProp(card, "Rarity");
            string rarityStr = rarity != null ? rarity.ToString() : "?";

            string poolName = "?";
            object pool = GetProp(card, "Pool");
            if (pool != null) poolName = pool.GetType().Name;

            string tgt = "?";
            object tgtv = GetProp(card, "TargetType");
            if (tgtv != null) tgt = tgtv.ToString();

            var kws = new List<string>();
            object kwObj = GetProp(card, "Keywords");
            if (kwObj is System.Collections.IEnumerable)
            {
                foreach (object k in (System.Collections.IEnumerable)kwObj) if (k != null) kws.Add(k.ToString());
            }

            string line = entry + "\t" + t.Name + "\tCOST=" + costStr + "\tRARITY=" + rarityStr
                + "\tPOOL=" + poolName + "\tTARGET=" + tgt + "\tKW=" + string.Join("|", kws.ToArray());

            if (typeName == "Power") powerRows.Add(line);
            if (t.Name.IndexOf("Silent", StringComparison.OrdinalIgnoreCase) >= 0) silentRows.Add(line);
        }

        Console.WriteLine("INSTANTIATED=" + inst);
        Console.WriteLine("POWER_COUNT=" + powerRows.Count);
        Console.WriteLine("--- POWERS ---");
        foreach (string s in powerRows) Console.WriteLine(s);
        Console.WriteLine("SILENT_CLASSNAME_COUNT=" + silentRows.Count);
        Console.WriteLine("--- SILENT ---");
        foreach (string s in silentRows) Console.WriteLine(s);
    }
}
