using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.189 - READ-ONLY monster-model shape probe.
// Dumps declared properties/fields/methods of the 12 encounters named in the directive so the
// live rules can bind to real members instead of guessed names. Metadata only.
public static class Probe5189Monsters
{
    static Type[] Types()
    {
        try { return typeof(AbstractModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            return l.ToArray();
        }
    }

    static void Dump(string shortName)
    {
        Type t = null;
        foreach (Type x in Types()) if (x != null && x.Name == shortName) { t = x; break; }
        if (t == null) { Console.WriteLine("!! missing " + shortName); return; }
        Console.WriteLine("=== " + t.FullName + " : " + (t.BaseType != null ? t.BaseType.Name : "-") + " ===");
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  prop " + p.PropertyType.Name + " " + p.Name);
        foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  field " + f.FieldType.Name + " " + f.Name + (f.IsLiteral ? " = " + f.GetRawConstantValue() : ""));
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
        string[] names = new string[] {
            "LagavulinMatriarch", "Vantom", "WaterfallGiant", "Byrdonis", "CeremonialBeast",
            "TerrorEel", "TheKinBoss", "KinFollower", "KinPriest", "PhantasmalGardener",
            "SoulFysh", "BygoneEffigy", "FlyconidNormal", "Flyconid", "CubexConstruct",
            "CultistsNormal", "DenseVegetationEventEncounter", "DenseVegetation"
        };
        foreach (string n in names) Dump(n);
    }
}
