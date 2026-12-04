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
    public static void Run()
    {
        var asm = Assembly.LoadFrom(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll");
        Type potionBase = asm.GetTypes().FirstOrDefault(t => t.Name == "PotionModel" && t.IsClass);
        Console.WriteLine("PotionModel = " + (potionBase != null ? potionBase.FullName : "NOT FOUND"));
        var subs = new List<Type>();
        foreach (var t in asm.GetTypes())
        {
            if (t.IsClass && !t.IsAbstract && potionBase != null && potionBase.IsAssignableFrom(t)) subs.Add(t);
        }
        subs.Sort(delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });
        Console.WriteLine("subclass count = " + subs.Count);

        Type potionUsage = asm.GetTypes().FirstOrDefault(t => t.Name == "PotionUsage");
        Type targetType = asm.GetTypes().FirstOrDefault(t => t.Name == "TargetType");
        Type rarityType = asm.GetTypes().FirstOrDefault(t => t.Name == "PotionRarity");

        foreach (var t in subs)
        {
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            string id = "?";
            string usage = "?";
            string ttype = "?";
            string rarity = "?";
            string vars = "";
            string targetMode = "";
            if (inst != null)
            {
                try
                {
                    var pid = t.GetProperty("Id") != null ? t.GetProperty("Id").GetValue(inst, null) : null;
                    if (pid != null) id = pid.ToString();
                }
                catch { }
                try { var u = t.GetProperty("Usage"); if (u != null) usage = u.GetValue(inst, null).ToString(); } catch { }
                try { var tt = t.GetProperty("TargetType"); if (tt != null) ttype = tt.GetValue(inst, null).ToString(); } catch { }
                try { var r = t.GetProperty("Rarity"); if (r != null) rarity = r.GetValue(inst, null).ToString(); } catch { }
                try
                {
                    var dv = t.GetProperty("DynamicVars");
                    var dict = dv != null ? dv.GetValue(inst, null) as System.Collections.IEnumerable : null;
                    if (dict != null)
                    {
                        var parts = new List<string>();
                        foreach (var kv in dict)
                        {
                            var kt = kv.GetType();
                            var k = kt.GetProperty("Key").GetValue(kv, null);
                            var v = kt.GetProperty("Value").GetValue(kv, null);
                            string sval = "?";
                            if (v != null)
                            {
                                var bv = v.GetType().GetProperty("BaseValue");
                                if (bv != null) sval = bv.GetValue(v, null).ToString();
                            }
                            parts.Add(k + "=" + sval);
                        }
                        vars = string.Join(",", parts);
                    }
                }
                catch { }
                try
                {
                    var mode = t.GetProperty("PotionTargetMode");
                    if (mode != null) targetMode = mode.GetValue(inst, null).ToString();
                }
                catch { }
            }
            Console.WriteLine(string.Format("{0} | id={1} | usage={2} | tgt={3} | rarity={4} | vars={5} | mode={6}",
                t.Name, id, usage, ttype, rarity, vars, targetMode));
        }
    }
}
