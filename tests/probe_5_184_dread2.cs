using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.184 - READ-ONLY probe #2: ModelDb dominion/modifier APIs + power constants.
public static class Probe5184Dread2
{
    static Assembly A;
    static Type[] Types()
    {
        try { return A.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static string Sig(MethodInfo m)
    {
        return m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ") -> " + m.ReturnType.Name;
    }

    public static int Main(string[] args)
    {
        A = typeof(AbstractModel).Assembly;
        Type db = A.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        Console.WriteLine("=== ModelDb methods ===");
        foreach (MethodInfo m in db.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "Contains" || m.Name == "Dominion" || m.Name == "Modifier" || m.Name == "Init" ||
                        m.Name.IndexOf("GoodModifiers", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        m.Name.IndexOf("BadModifiers", StringComparison.OrdinalIgnoreCase) >= 0))
            Console.WriteLine("  " + Sig(m));

        Console.WriteLine("=== Dominion/Modifier base members ===");
        foreach (string n in new string[] { "DominionModel", "ModifierModel" })
        {
            Type t = Types().FirstOrDefault(x => x != null && x.Name == n);
            if (t == null) { Console.WriteLine(n + " NULL"); continue; }
            Console.WriteLine(n + " -> " + t.FullName + " abstract=" + t.IsAbstract);
            foreach (MemberInfo mi in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (mi is MethodInfo) Console.WriteLine("   M " + Sig((MethodInfo)mi));
                else if (mi is PropertyInfo) Console.WriteLine("   P " + mi.Name + " : " + ((PropertyInfo)mi).PropertyType.Name);
                else if (mi is FieldInfo) Console.WriteLine("   F " + mi.Name + " : " + ((FieldInfo)mi).FieldType.Name);
            }
        }

        Console.WriteLine("=== PowerModel Amount members (inherited) ===");
        foreach (string n in new string[] { "SlipperyPower", "ExplosivePower", "RitualPower", "PlatingPower", "StrengthPower", "DexterityPower", "WeakPower", "VulnerablePower", "FrailPower" })
        {
            Type t = Types().FirstOrDefault(x => x != null && x.Name == n);
            if (t == null) { Console.WriteLine("  " + n + " NULL"); continue; }
            Console.WriteLine("  " + n + " -> " + t.FullName);
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (p.Name.IndexOf("Amount", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name == "Id")
                    Console.WriteLine("     P " + p.Name + " : " + p.PropertyType.Name);
            }
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (f.Name.IndexOf("Amount", StringComparison.OrdinalIgnoreCase) >= 0)
                    Console.WriteLine("     F " + f.Name + " : " + f.FieldType.Name);
            }
        }

        Console.WriteLine("=== Concrete Modifier declared members ===");
        Type modBase = Types().First(x => x != null && x.Name == "ModifierModel");
        foreach (Type t in Types().Where(x => x != null && !x.IsAbstract && modBase.IsAssignableFrom(x)).OrderBy(x => x.Name))
        {
            Console.WriteLine("  " + t.Name + " [" + t.Namespace + "]");
            foreach (MemberInfo mi in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (mi is PropertyInfo) Console.WriteLine("     P " + mi.Name + " : " + ((PropertyInfo)mi).PropertyType.Name);
                else if (mi is MethodInfo && ((MethodInfo)mi).Name.IndexOf("On", StringComparison.OrdinalIgnoreCase) >= 0)
                    Console.WriteLine("     M " + ((MethodInfo)mi).Name);
            }
        }
        return 0;
    }
}
