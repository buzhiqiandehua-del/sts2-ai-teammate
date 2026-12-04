using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.179: read-only sts2.dll probe. Enumerates EVERY real PowerModel subclass
// (non-abstract, not Mock*, not Deprecated*) and diffs it against the shipped
// BattleTraceRecorder.PowerSemanticsRegistry. No decompilation: type metadata + Id only.
public static class Probe5179Powers
{
    static Type[] StsTypes()
    {
        try { return typeof(PowerModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { var l = new List<Type>(); foreach (var t in ex.Types) if (t != null) l.Add(t); return l.ToArray(); }
    }

    static bool IsRealPower(Type t)
    {
        if (t == null || t.IsAbstract || !typeof(PowerModel).IsAssignableFrom(t)) return false;
        if (t.IsGenericTypeDefinition) return false;
        string n = t.Name;
        if (n.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) return false;
        if (n.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    static string EntryOf(Type t)
    {
        try
        {
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            if (inst == null) return "";
            PropertyInfo p = t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            if (p == null) return "";
            object id = p.GetValue(inst, null);
            if (id == null) return "";
            PropertyInfo ep = id.GetType().GetProperty("Entry", BindingFlags.Public | BindingFlags.Instance);
            object e = ep != null ? ep.GetValue(id, null) : null;
            return e != null ? e.ToString() : "";
        }
        catch { return ""; }
    }

    public static void Main()
    {
        Type[] all = StsTypes();
        var real = new List<Type>(); foreach (Type t in all) if (IsRealPower(t)) real.Add(t);
        real.Sort(delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });
        var registry = AiTeammate.LearnedValueStore.PowerSemanticsRegistry;
        Console.WriteLine("REAL_POWERMODEL_COUNT=" + real.Count);
        Console.WriteLine("REGISTRY_COUNT=" + registry.Count);
        var missing = new List<string>();
        foreach (Type t in real)
        {
            if (!registry.ContainsKey(t.Name)) missing.Add(t.Name);
        }
        Console.WriteLine("MISSING_COUNT=" + missing.Count);
        Console.WriteLine("=== ALL REAL POWERS (name|entry) ===");
        foreach (Type t in real)
        {
            Console.WriteLine(t.Name + "|" + EntryOf(t));
        }
        Console.WriteLine("=== MISSING ===");
        foreach (string m in missing) Console.WriteLine(m);
        Console.WriteLine("=== REGISTRY ONLY (no live type) ===");
        var realNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach (Type t in real) realNames.Add(t.Name);
        var keys = new List<string>(registry.Keys); keys.Sort(delegate(string a, string b) { return string.CompareOrdinal(a, b); });
        foreach (string k in keys)
        {
            if (!realNames.Contains(k)) Console.WriteLine(k);
        }
    }
}
