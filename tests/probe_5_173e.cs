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

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        try { allTypes = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(x => x != null).ToArray(); }

        Console.WriteLine("=== async state machines of rest-site options");
        var names = allTypes.Where(t => t.IsClass && t.Name != null && t.Name.EndsWith("RestSiteOption") && t.Name != "RestSiteOption")
            .Select(t => t.Name).ToList();
        names.Sort(StringComparer.Ordinal);
        foreach (var n in names)
        {
            var t = allTypes.First(x => x.Name == n);
            var nested = t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
            if (nested.Length == 0) { Console.WriteLine("OPT\t" + n + "\t<nested none>"); continue; }
            foreach (var nt in nested)
            {
                var mv = nt.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mv == null) continue;
                Console.WriteLine("OPT\t" + n + "\tSM=" + nt.Name);
                foreach (var c in Tokens(mv)) Console.WriteLine("\t" + c);
            }
        }

        Console.WriteLine("\n=== Wuppy / PumpkinCandle / Girya member surface");
        foreach (var tn in new string[] { "Wuppy", "PumpkinCandle", "Girya", "Byrdpip", "MeatCleaver", "Shovel", "MiniatureTent" })
        {
            var t = allTypes.FirstOrDefault(x => x.Name == tn);
            if (t == null) { Console.WriteLine("MISSING\t" + tn); continue; }
            Console.WriteLine("T\t" + tn + "\tbase=" + (t.BaseType != null ? t.BaseType.Name : "?"));
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name);
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("\t F\t" + f.FieldType.Name + "\t" + f.Name);
        }

        Console.WriteLine("\n=== IRunState act/floor members");
        var irs = allTypes.FirstOrDefault(t => t.Name == "IRunState");
        if (irs != null)
        {
            foreach (var p in irs.GetProperties())
                Console.WriteLine("\t P\t" + p.PropertyType.Name + "\t" + p.Name);
        }
        Console.WriteLine("\n=== Player rest-site / relic helpers");
        var pl = allTypes.FirstOrDefault(t => t.Name == "Player");
        if (pl != null)
        {
            foreach (var m in pl.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName && (m.Name.IndexOf("Relic", StringComparison.OrdinalIgnoreCase) >= 0)))
                Console.WriteLine("\t M\t" + m.ReturnType.Name + "\t" + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name).ToArray()) + ")");
        }
        Console.Out.Flush();
    }
}
