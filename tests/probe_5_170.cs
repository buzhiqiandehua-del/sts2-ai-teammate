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


    static T[] Sorted<T>(T[] arr) where T : MemberInfo
    {
        Array.Sort(arr, delegate(T a, T b) { return string.CompareOrdinal(a.Name, b.Name); });
        return arr;
    }

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        Type relicBase = asm.GetTypes().FirstOrDefault(t => t.Name == "RelicModel" && t.IsClass);
        Console.WriteLine("RelicModel = " + (relicBase != null ? relicBase.FullName : "NOT FOUND"));

        Console.WriteLine("--- RelicModel instance members ---");
        foreach (var p in Sorted(relicBase.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)))
            Console.WriteLine("PROP " + p.PropertyType.Name + " " + p.Name);
        foreach (var f in Sorted(relicBase.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => !f.Name.Contains("<")).ToArray()))
            Console.WriteLine("FIELD " + f.FieldType.Name + " " + f.Name);

        var subs = new List<Type>();
        foreach (var t in asm.GetTypes())
        {
            if (t.IsClass && !t.IsAbstract && relicBase != null && relicBase.IsAssignableFrom(t)) subs.Add(t);
        }
        subs.Sort(delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });
        Console.WriteLine("TOTAL_SUBCLASSES=" + subs.Count);

        int ok = 0, skip = 0;
        var skipNames = new List<string>();
        foreach (var t in subs)
        {
            string low = t.Name.ToLowerInvariant();
            if (low.StartsWith("mock") || low.StartsWith("deprecated"))
            {
                skip++;
                skipNames.Add(t.Name);
                continue;
            }
            ok++;
            string ctorSig = "";
            foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                ctorSig += "(" + string.Join(",", c.GetParameters().Select(pp => pp.ParameterType.Name)) + ")";

            string idEntry = "?";
            string rarity = "?";
            string vars = "";
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            if (inst != null)
            {
                try { var pid = relicBase.GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance); if (pid != null) { var v = pid.GetValue(inst, null); if (v != null) idEntry = v.ToString(); } }
                catch { }
                try
                {
                    var pr = relicBase.GetProperty("Rarity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (pr != null) { var v = pr.GetValue(inst, null); if (v != null) rarity = v.ToString(); }
                }
                catch { }
                try
                {
                    var pcv = relicBase.GetProperty("CanonicalVars", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var dict = pcv != null ? pcv.GetValue(inst, null) as System.Collections.IEnumerable : null;
                    if (dict != null)
                    {
                        var parts = new List<string>();
                        foreach (var kv in dict)
                        {
                            var kt = kv.GetType();
                            var k = kt.GetProperty("Key").GetValue(kv, null);
                            var v = kt.GetProperty("Value").GetValue(kv, null);
                            string sval = "?";
                            if (v != null) { var bv = v.GetType().GetProperty("BaseValue"); if (bv != null) sval = bv.GetValue(v, null).ToString(); }
                            parts.Add(k + "=" + sval);
                        }
                        vars = string.Join(",", parts);
                    }
                }
                catch { }
            }
            Console.WriteLine(string.Format("RELIC|{0}|{1}|{2}|{3}|{4}|{5}",
                t.Name, t.FullName, idEntry, rarity, vars, ctorSig));
        }
        Console.WriteLine("COUNT_OK=" + ok + " SKIPPED=" + skip);
        foreach (var s in skipNames) Console.WriteLine("SKIP|" + s);

        // CardReward shape (Task 2)
        Type cr = asm.GetTypes().FirstOrDefault(t => t.Name == "CardReward" && t.IsClass);
        Console.WriteLine("--- CardReward = " + (cr != null ? cr.FullName : "NOT FOUND") + " ---");
        if (cr != null)
        {
            foreach (var p in Sorted(cr.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)))
                Console.WriteLine("CRPROP " + p.PropertyType.Name + " " + p.Name);
            foreach (var f in Sorted(cr.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => !f.Name.Contains("<")).ToArray()))
                Console.WriteLine("CRFIELD " + f.FieldType.Name + " " + f.Name);
        }

        // Rewards base shape
        Type rw = asm.GetTypes().FirstOrDefault(t => t.Name == "Reward" && t.IsClass);
        Console.WriteLine("--- Reward = " + (rw != null ? rw.FullName : "NOT FOUND") + " ---");
        if (rw != null)
        {
            foreach (var p in Sorted(rw.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)))
                Console.WriteLine("RWPROP " + p.PropertyType.Name + " " + p.Name);
        }
    }
}
