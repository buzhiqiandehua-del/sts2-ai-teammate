using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.184 - READ-ONLY probe: Dread Dominions, Modifiers, RunState readers, key powers.
public static class Probe5184Dread
{
    static Assembly _asm;

    static Type[] Types()
    {
        try { return _asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static object Get(object o, string name)
    {
        if (o == null) return null;
        try
        {
            var p = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (p != null) return p.GetValue(o, null);
            var f = o.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (f != null) return f.GetValue(o);
        }
        catch (Exception ex) { Console.WriteLine("  GET " + name + " ERR " + ex.Message); }
        return null;
    }

    static bool Contains(Type db, Type t)
    {
        try
        {
            var m = db.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object v = m.Invoke(null, new object[] { t });
            return v is bool && (bool)v;
        }
        catch { return false; }
    }

    static void Boot(Type db)
    {
        try
        {
            var abstractModel = _asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
            var subs = new List<Type>();
            foreach (var t in Types())
                if (t != null && !t.IsAbstract && !t.IsGenericTypeDefinition && abstractModel.IsAssignableFrom(t)) subs.Add(t);
            var init = db.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
            init.Invoke(null, new object[] { subs.ToArray() });
        }
        catch (Exception ex) { Console.WriteLine("BOOT " + ex.GetType().Name + " " + ex.Message); }
    }

    static void DumpHierarchy(string label, string baseName, string nsPrefix)
    {
        Type baseType = _asm.GetType(baseName);
        Console.WriteLine("=== " + label + " base=" + (baseType == null ? "NULL" : baseType.FullName) + " ===");
        if (baseType == null) return;
        var rows = new List<string>();
        foreach (Type t in Types())
        {
            if (t == null || t.IsAbstract || t.IsInterface || t.IsGenericTypeDefinition) continue;
            if (!baseType.IsAssignableFrom(t)) continue;
            if (nsPrefix != null && (t.Namespace == null || t.Namespace.IndexOf(nsPrefix, StringComparison.OrdinalIgnoreCase) < 0)) continue;
            rows.Add(t.Namespace + "." + t.Name + " | base=" + (t.BaseType != null ? t.BaseType.Name : "?"));
        }
        rows.Sort(StringComparer.Ordinal);
        Console.WriteLine(label + "_COUNT=" + rows.Count);
        foreach (string r in rows) Console.WriteLine("  " + r);
    }

    public static int Main(string[] args)
    {
        _asm = typeof(AbstractModel).Assembly;
        Type db = _asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        Boot(db);

        Console.WriteLine("MODELDB_DREAD_MEMBERS=" + string.Join(",", db.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name.IndexOf("Dominion", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("Modifier", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(m => m.MemberType + ":" + m.Name).Distinct().ToArray()));

        // Broad discovery: print all namespaces containing Dominion/Modifier-like types.
        var nsSet = new SortedSet<string>();
        foreach (Type t in Types())
        {
            if (t == null) continue;
            if (t.Name.IndexOf("Dominion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.Name.IndexOf("Modifier", StringComparison.OrdinalIgnoreCase) >= 0)
                nsSet.Add((t.Namespace ?? "?") + " [" + t.Name + "]");
        }
        Console.WriteLine("DISCOVERY_NAMESPACES=" + nsSet.Count);
        foreach (string s in nsSet) Console.WriteLine("  " + s);

        DumpHierarchy("DOMINION", "MegaCrit.Sts2.Core.Models.Dread.DominionModel", "MegaCrit.Sts2.Core.Models.Dread");
        DumpHierarchy("MODIFIER", "MegaCrit.Sts2.Core.Models.Modifiers.ModifierModel", "MegaCrit.Sts2.Core.Models.Modifiers");

        // Fallback hierarchy discovery if the guessed base names are wrong.
        foreach (string guess in new string[] { "DominionModel", "ModifierModel" })
        {
            foreach (Type t in Types())
            {
                if (t == null || !string.Equals(t.Name, guess, StringComparison.Ordinal)) continue;
                Console.WriteLine("BASEFOUND " + guess + " -> " + t.FullName + " abstract=" + t.IsAbstract);
            }
        }

        // RunState members
        Type rs = _asm.GetType("MegaCrit.Sts2.Core.Runs.RunState");
        Console.WriteLine("RUNSTATE=" + (rs == null ? "NULL" : rs.FullName));
        if (rs != null)
        {
            foreach (MemberInfo mi in rs.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (mi.Name.IndexOf("Dominion", StringComparison.OrdinalIgnoreCase) < 0 &&
                    mi.Name.IndexOf("Modifier", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string sig = "";
                if (mi is PropertyInfo) sig = "PROP type=" + ((PropertyInfo)mi).PropertyType.FullName;
                else if (mi is FieldInfo) sig = "FIELD type=" + ((FieldInfo)mi).FieldType.FullName;
                else if (mi is MethodInfo) sig = "METHOD";
                Console.WriteLine("  RS " + mi.Name + " " + sig);
            }
        }

        // Power models: Amount-like members.
        string[] powers = { "SlipperyPower", "ExplosivePower", "RitualPower", "PlatingPower", "WitherPower",
            "YouAreMinePower", "BeckonPower", "AmnesiaPower", "SlothPower" };
        foreach (string n in powers)
        {
            Type pt = Types().FirstOrDefault(t => t != null && string.Equals(t.Name, n, StringComparison.Ordinal));
            if (pt == null) { Console.WriteLine("POWER " + n + " NOT_FOUND"); continue; }
            Console.WriteLine("POWER " + n + " -> " + pt.FullName + " base=" + (pt.BaseType != null ? pt.BaseType.Name : "?"));
            foreach (MemberInfo mi in pt.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (mi.Name.IndexOf("Amount", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    mi.Name.IndexOf("Id", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    mi.Name.IndexOf("Damage", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string sig = "";
                    if (mi is PropertyInfo) sig = "PROP " + ((PropertyInfo)mi).PropertyType.Name;
                    else if (mi is FieldInfo) sig = "FIELD " + ((FieldInfo)mi).FieldType.Name;
                    else if (mi is MethodInfo) sig = "METHOD";
                    Console.WriteLine("   " + mi.Name + " " + sig);
                }
            }
        }

        // Concrete Dominion/Modifier model instances: print Id + interesting flags.
        Type domBase = Types().FirstOrDefault(t => t != null && t.Name == "DominionModel");
        Type modBase = Types().FirstOrDefault(t => t != null && t.Name == "ModifierModel");
        foreach (Type baseT in new Type[] { domBase, modBase })
        {
            if (baseT == null) continue;
            Console.WriteLine("=== INSTANCES " + baseT.Name + " ===");
            foreach (Type t in Types())
            {
                if (t == null || t.IsAbstract || t.IsInterface || !baseT.IsAssignableFrom(t)) continue;
                object inst = null;
                try { inst = Activator.CreateInstance(t, true); }
                catch (Exception ex) { Console.WriteLine("  " + t.Name + " CTOR_ERR " + ex.GetType().Name); continue; }
                object id = Get(inst, "Id");
                Console.WriteLine("  " + t.Name + " id=" + (id == null ? "null" : id.ToString()) + " contains=" + Contains(db, t));
            }
        }
        return 0;
    }
}
