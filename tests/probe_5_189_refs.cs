using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.189 - READ-ONLY sts2.dll metadata probe.
//  * PowerModel Id.Entry lookup for the 12 mechanics named in the directive
//  * CardModel Id.Entry lookup around BECKON / multi-hit attacks
//  * RunState / ActModel surface for act kind + boss preview
//  * CardReward / NCardRewardSelectionScreen / PlayerChoiceResult surface for the
//    "bad player choice index" bound (cards + alternatives)
// No decompilation, no writes. Pure metadata + instantiated Id properties.
public static class Probe5189Refs
{
    static Assembly _asm = typeof(AbstractModel).Assembly;

    static Type[] Types()
    {
        try { return _asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            return l.ToArray();
        }
    }

    static string EntryOf(Type t)
    {
        try
        {
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            if (inst == null) return "";
            PropertyInfo p = t.GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p == null) return "";
            object id = p.GetValue(inst, null);
            if (id == null) return "";
            PropertyInfo ep = id.GetType().GetProperty("Entry", BindingFlags.Public | BindingFlags.Instance);
            object e = ep != null ? ep.GetValue(id, null) : null;
            return e != null ? e.ToString() : "";
        }
        catch { return ""; }
    }

    static void DumpType(string fullOrShort)
    {
        Type t = null;
        foreach (Type x in Types())
        {
            if (x == null) continue;
            if (x.FullName == fullOrShort || x.Name == fullOrShort) { t = x; break; }
        }
        if (t == null) { Console.WriteLine("!! type not found: " + fullOrShort); return; }
        Console.WriteLine("=== TYPE " + t.FullName + " (base " + (t.BaseType != null ? t.BaseType.Name : "-") + ") ===");
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  prop " + p.PropertyType.Name + " " + p.Name + " get=" + (p.GetMethod != null) + " set=" + (p.SetMethod != null));
        foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  field " + f.FieldType.Name + " " + f.Name);
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName) continue;
            var ps = m.GetParameters();
            var sb = new System.Text.StringBuilder();
            foreach (var p in ps) sb.Append(p.ParameterType.Name).Append(" ").Append(p.Name).Append(", ");
            Console.WriteLine("  method " + m.ReturnType.Name + " " + m.Name + "(" + sb.ToString().TrimEnd(',', ' ') + ")");
        }
    }

    public static void Main()
    {
        string[] powerKeys = new string[] {
            "ASLEEP", "SLIPPERY", "PLOW", "SHRIEK", "SKITTISH", "SLOW", "ARTIFACT",
            "STUNNED", "AWAKE", "SHELL", "TERROR", "INERTIA", "ENLARGE", "ENRAGED"
        };
        var all = Types();
        Console.WriteLine("=== POWER MODELS matching directive keys (name|entry) ===");
        var names = new List<string>();
        foreach (Type t in all)
        {
            if (t == null || t.IsAbstract || !typeof(PowerModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            names.Add(t.Name + "|" + EntryOf(t));
        }
        names.Sort(StringComparer.Ordinal);
        foreach (string n in names)
        {
            string up = n.ToUpperInvariant();
            bool hit = false;
            foreach (string k in powerKeys) if (up.Contains(k)) { hit = true; break; }
            if (hit) Console.WriteLine("  " + n);
        }

        Console.WriteLine("=== CARD MODELS matching BECKON / MULTI ===");
        var cards = new List<string>();
        foreach (Type t in all)
        {
            if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            string e = EntryOf(t);
            string up = (t.Name + "|" + e).ToUpperInvariant();
            if (up.Contains("BECKON") || up.Contains("MULTI") || up.Contains("BARRAGE") || up.Contains("SWORD_BOOMERANG"))
                cards.Add(t.Name + "|" + e);
        }
        cards.Sort(StringComparer.Ordinal);
        foreach (string c in cards) Console.WriteLine("  " + c);

        DumpType("RunState");
        DumpType("ActModel");
        DumpType("CardReward");
        DumpType("NCardRewardSelectionScreen");
        DumpType("PlayerChoiceResult");
        DumpType("PlayerChoiceSynchronizer");
        DumpType("CardRewardAlternative");
        DumpType("CardRewardAlternatives");

        Console.WriteLine("=== types mentioning CardRewardAlternative ===");
        foreach (Type t in all)
            if (t != null && t.Name.IndexOf("Alternative", StringComparison.OrdinalIgnoreCase) >= 0) Console.WriteLine("  " + t.FullName);

        Console.WriteLine("=== types mentioning PlayerChoice ===");
        foreach (Type t in all)
            if (t != null && t.Name.IndexOf("PlayerChoice", StringComparison.OrdinalIgnoreCase) >= 0) Console.WriteLine("  " + t.FullName);
    }
}
