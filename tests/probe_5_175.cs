using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class ProbeEvents175
{
    static string Safe(object o)
    {
        if (o == null) return "";
        try { return Convert.ToString(o); } catch { return o.GetType().Name; }
    }

    public static void Main()
    {
        Assembly asm = typeof(EventModel).Assembly;
        Type baseT = typeof(EventModel);
        List<Type> all = new List<Type>();
        foreach (Type t in asm.GetTypes())
        {
            if (t == baseT) continue;
            if (t.IsAbstract) continue;
            if (!baseT.IsAssignableFrom(t)) continue;
            all.Add(t);
        }
        all.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        Console.WriteLine("EVENT_COUNT\t" + all.Count);

        foreach (Type t in all)
        {
            string id = "";
            string category = "NORMAL";
            try
            {
                PropertyInfo pId = t.GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                object idv = pId != null ? pId.GetValue(null, null) : null;
                if (idv == null && t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance) != null)
                    idv = t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance).GetValue(Activator.CreateInstance(t), null);
                id = Safe(idv);
            }
            catch { }
            bool ancient = typeof(AncientEventModel).IsAssignableFrom(t);
            if (ancient) category = "ANCIENT";
            if (t.Name.Contains("Deprecated") || t.Name.Contains("Mock")) category = "PLACEHOLDER";
            Console.WriteLine("EVENT\t" + t.Name + "\t" + id + "\t" + category + "\t" + (t.BaseType != null ? t.BaseType.Name : ""));

            // instance fields declared on this type (runtime state)
            List<string> fields = new List<string>();
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (f.Name.StartsWith("<")) continue;
                fields.Add(f.Name + ":" + f.FieldType.Name);
            }
            fields.Sort(StringComparer.Ordinal);
            foreach (string f in fields) Console.WriteLine("  FIELD\t" + f);

            // DynamicVars default keys - read from a fresh instance if ctor is parameterless
            try
            {
                object inst = Activator.CreateInstance(t, true);
                PropertyInfo pDyn = t.GetProperty("DynamicVars", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pDyn != null)
                {
                    object dv = pDyn.GetValue(inst, null);
                    if (dv != null)
                    {
                        PropertyInfo pVars = dv.GetType().GetProperty("Vars", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        object varsObj = pVars != null ? pVars.GetValue(dv, null) : null;
                        IDictionary dict = varsObj as IDictionary;
                        if (dict != null)
                        {
                            List<string> keys = new List<string>();
                            foreach (object k in dict.Keys) keys.Add(Safe(k));
                            keys.Sort(StringComparer.Ordinal);
                            foreach (string k in keys) Console.WriteLine("  DYN\t" + k);
                        }
                        else
                        {
                            foreach (PropertyInfo pp in dv.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                                Console.WriteLine("  DVPROP\t" + pp.Name + ":" + pp.PropertyType.Name);
                        }
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("  DYNERR\t" + ex.GetType().Name); }

            // Options: read Methods that create options / static option id constants
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                string mn = m.Name;
                if (mn.IndexOf("Option", StringComparison.OrdinalIgnoreCase) >= 0 || mn.IndexOf("Page", StringComparison.OrdinalIgnoreCase) >= 0)
                    Console.WriteLine("  METHOD\t" + mn + "(" + m.GetParameters().Length + ")");
            }
        }
    }
}
