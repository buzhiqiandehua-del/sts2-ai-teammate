using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class ProbeEventApi175
{
    static void DumpType(Type t, string label)
    {
        Console.WriteLine("===== " + label + " : " + (t != null ? t.FullName : "NULL"));
        if (t == null) return;
        for (Type cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            Console.WriteLine("-- " + cur.FullName);
            foreach (var p in cur.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name + " get=" + (p.GetGetMethod(true) != null) + " set=" + (p.GetSetMethod(true) != null));
            foreach (var f in cur.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("  FIELD " + f.FieldType.Name + " " + f.Name);
        }
    }

    public static void Main()
    {
        DumpType(typeof(EventModel), "EventModel");
        Type eventOpt = null;
        foreach (var x in typeof(EventModel).Assembly.GetTypes())
        {
            if (x.Name == "EventOption") { eventOpt = x; break; }
        }
        DumpType(eventOpt, "EventOption");
        // DynamicVarSet / DynamicVar
        foreach (var x in typeof(EventModel).Assembly.GetTypes())
        {
            if (x.Name == "DynamicVarSet" || x.Name == "DynamicVar" || x.Name.EndsWith("Var") && x.Namespace != null && x.Namespace.Contains("Dynamic"))
                DumpType(x, "DYN " + x.Name);
        }
    }
}
