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
        Type poolT = asm.GetTypes().FirstOrDefault(t => t.Name == "SilentCardPool");
        Console.WriteLine("SilentCardPool = " + (poolT != null ? poolT.FullName : "NOT FOUND"));
        if (poolT == null) return;

        object pool = null;
        try { pool = Activator.CreateInstance(poolT, true); } catch (Exception ex) { Console.WriteLine("ctor fail " + ex.Message); }
        if (pool == null)
        {
            try { pool = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(poolT); } catch { }
        }

        foreach (var p in poolT.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            Console.WriteLine("PROP " + p.PropertyType.Name + " " + p.Name);
        }
        foreach (var f in poolT.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => !f.Name.Contains("<")))
        {
            Console.WriteLine("FIELD " + f.FieldType.Name + " " + f.Name);
        }

        object cards = GetProp(pool, "Cards") ?? GetProp(pool, "AllCards") ?? GetProp(pool, "CardModels") ?? GetProp(pool, "AllCards");
        if (cards is System.Collections.IEnumerable)
        {
            int n = 0;
            foreach (object c in (System.Collections.IEnumerable)cards)
            {
                if (c == null) continue;
                object id = GetProp(c, "Id");
                object e = id != null ? GetProp(id, "Entry") : null;
                object ty = GetProp(c, "Type");
                object cost = GetProp(c, "EnergyCost");
                string cs = "?";
                if (cost != null) { object canon = GetProp(cost, "Canonical"); cs = canon != null ? canon.ToString() : "?"; }
                Console.WriteLine("CARD\t" + (e != null ? e.ToString() : "?") + "\t" + c.GetType().Name + "\t" + (ty != null ? ty.ToString() : "?") + "\tCOST=" + cs);
                n++;
            }
            Console.WriteLine("COUNT=" + n);
        }
        else Console.WriteLine("no cards enumerable");
    }
}
