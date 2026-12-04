using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Models;

public static class ProbeEventOptions175
{
    static string ReadUserString(Module module, int token)
    {
        try { return module.ResolveString(token); } catch { return null; }
    }

    public static void Main()
    {
        Assembly asm = typeof(EventModel).Assembly;
        Type baseT = typeof(EventModel);
        List<Type> all = new List<Type>();
        foreach (Type t in asm.GetTypes())
        {
            if (t == baseT || t.IsAbstract || !baseT.IsAssignableFrom(t)) continue;
            all.Add(t);
        }
        all.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        foreach (Type t in all)
        {
            HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
            // scan all declared methods (including nested MoveNext for async) for string literals
            ScanType(t, keys);
            foreach (Type nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                ScanType(nt, keys);

            List<string> sorted = new List<string>(keys);
            sorted.Sort(StringComparer.Ordinal);
            Console.WriteLine("EV\t" + t.Name);
            foreach (string k in sorted) Console.WriteLine("  OPT\t" + k);
        }
    }

    static void ScanType(Type t, HashSet<string> keys)
    {
        foreach (MethodBase m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            ScanMethod(m, keys);
        foreach (ConstructorInfo c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            ScanMethod(c, keys);
    }
    static void ScanMethod(MethodBase m, HashSet<string> keys)
    {
        MethodBody body = null;
        try { body = m.GetMethodBody(); } catch { return; }
        if (body == null) return;
        byte[] il = body.GetILAsByteArray();
        if (il == null) return;
        Module module = m.Module;
        for (int i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] != 0x72) continue; // ldstr
            int token = BitConverter.ToInt32(il, i + 1);
            string s = ReadUserString(module, token);
            if (string.IsNullOrEmpty(s)) continue;
            if (s.IndexOf(".options.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                s.IndexOf("options.", StringComparison.OrdinalIgnoreCase) == 0)
            {
                // take the trailing option id after the last ".options." or last '.'
                string norm = s.Replace('\\', '/');
                int oi = norm.LastIndexOf(".options.", StringComparison.OrdinalIgnoreCase);
                string tail = oi >= 0 ? norm.Substring(oi + 9) : norm;
                int dot = tail.LastIndexOf('.');
                if (dot >= 0) tail = tail.Substring(dot + 1);
                if (tail.Length > 0 && tail.Length < 48) keys.Add(tail.ToUpperInvariant());
            }
        }
    }
}
