using System;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Cards;

public static class ProbeUpg4
{
    static void DumpFields(object o, string label)
    {
        Console.WriteLine("=== FIELDS " + label);
        Type t = o.GetType();
        while (t != null)
        {
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                string n = f.Name.ToLower();
                if (n.Contains("canonical") || n.Contains("mutable") || n.Contains("clone"))
                {
                    object v = null;
                    try { v = f.GetValue(o); } catch { }
                    Console.WriteLine("  " + t.Name + "." + f.Name + " = " + (v == null ? "null" : v.ToString()));
                }
            }
            t = t.BaseType;
        }
    }
    static void SetField(object o, string name, object val)
    {
        Type t = o.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(o, val); return; }
            t = t.BaseType;
        }
    }
    public static void Main()
    {
        CardModel c = (CardModel)Activator.CreateInstance(typeof(Apotheosis), true);
        DumpFields(c, "Apotheosis fresh");
        Console.WriteLine("IsMutable=" + c.IsMutable + " IsCanonical=" + c.IsCanonical);
        // Try to find the backing fields by any name containing canonical/mutable
        Type t = c.GetType();
        List<FieldInfo> cands = new List<FieldInfo>();
        while (t != null)
        {
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                string n = f.Name.ToLower();
                if (n.Contains("canonical") || n.Contains("mutable") || n.Contains("isabstract") || n.Contains("status"))
                    cands.Add(f);
            }
            t = t.BaseType;
        }
        foreach (var f in cands)
        {
            Console.WriteLine("try set " + f.DeclaringType.Name + "." + f.Name + " type=" + f.FieldType.Name);
        }
    }
}
