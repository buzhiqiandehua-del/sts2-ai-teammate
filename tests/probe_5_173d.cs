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

    static List<string> Tokens(MethodBase m)
    {
        var outp = new List<string>();
        if (m == null) return outp;
        var body = m.GetMethodBody();
        if (body == null) return outp;
        byte[] il = body.GetILAsByteArray();
        if (il == null) return outp;
        Module mod = m.Module;
        Type[] targs = m.DeclaringType != null ? m.DeclaringType.GetGenericArguments() : Type.EmptyTypes;
        Type[] margs = m.GetGenericArguments();
        for (int i = 0; i + 4 < il.Length; i++)
        {
            byte op = il[i];
            if (op != 0x28 && op != 0x6F && op != 0x73 && op != 0x72 && op != 0x7B) continue;
            int tok = BitConverter.ToInt32(il, i + 1);
            string s = null;
            try
            {
                if (op == 0x72) s = "str \"" + mod.ResolveString(tok) + "\"";
                else if (op == 0x7B)
                {
                    var fd = mod.ResolveField(tok, targs, margs);
                    s = "field " + fd.DeclaringType.Name + "." + fd.Name;
                }
                else
                {
                    var md = mod.ResolveMethod(tok, targs, margs);
                    s = (op == 0x6F ? "callvirt " : (op == 0x73 ? "newobj " : "call ")) + md.DeclaringType.Name + "." + md.Name;
                }
            }
            catch { }
            if (s != null && !outp.Contains(s)) outp.Add(s);
        }
        return outp;
    }

    static void Dump(string label, Type t, string method)
    {
        var m = t.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        if (m == null) return;
        Console.WriteLine(label + "\t" + method);
        foreach (var c in Tokens(m)) Console.WriteLine("\t" + c);
    }

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        try { allTypes = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(x => x != null).ToArray(); }

        Console.WriteLine("=== OnSelect / Generate call graph");
        var names = new List<string>();
        foreach (var t in allTypes)
        {
            if (!t.IsClass || t.IsAbstract || t.Name == null || !t.Name.EndsWith("RestSiteOption") || t.Name == "RestSiteOption") continue;
            names.Add(t.Name);
        }
        names.Sort();
        foreach (var n in names)
        {
            var t = allTypes.First(x => x.Name == n);
            Dump(n, t, "OnSelect");
            Dump(n, t, "Generate");
        }

        Console.WriteLine("\n=== quest card hook bodies");
        foreach (var tn in new string[] { "ByrdonisEgg", "Dowsing", "LanternKey", "SpoilsMap" })
        {
            var t = allTypes.FirstOrDefault(x => x.Name == tn);
            if (t == null) continue;
            Console.WriteLine("QUEST\t" + tn);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                var toks = Tokens(m);
                if (toks.Count == 0) continue;
                Console.WriteLine("\t M\t" + m.Name);
                foreach (var c in toks) Console.WriteLine("\t\t" + c);
            }
        }

        Console.WriteLine("\n=== relic hook bodies (Girya / Shovel / MeatCleaver / PumpkinCandle / Byrdpip)");
        foreach (var tn in new string[] { "Girya", "Shovel", "MeatCleaver", "PumpkinCandle", "Byrdpip", "MiniatureTent" })
        {
            var t = allTypes.FirstOrDefault(x => x.Name == tn);
            if (t == null) continue;
            Console.WriteLine("RELIC\t" + tn);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                var toks = Tokens(m);
                if (toks.Count == 0) continue;
                Console.WriteLine("\t M\t" + m.Name);
                foreach (var c in toks) Console.WriteLine("\t\t" + c);
            }
        }
        Console.Out.Flush();
    }
}
