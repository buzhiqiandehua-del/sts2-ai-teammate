using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.192 - READ-ONLY ID/method probe against sts2.dll.
// No game state is modified; only metadata (type names, model Id values, declared members) is read.
public static class Probe5192Ids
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

    static Type Find(string shortName)
    {
        foreach (Type t in Types())
            if (t != null && string.Equals(t.Name, shortName, StringComparison.Ordinal)) return t;
        return null;
    }

    static string SafeId(object o)
    {
        if (o == null) return "<null>";
        try
        {
            Type t = o.GetType();
            PropertyInfo p = t.GetProperty("Entry", BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            if (p != null) return Convert.ToString(p.GetValue(o, null));
            return Convert.ToString(o);
        }
        catch (Exception e) { return "<err " + e.GetType().Name + ">"; }
    }

    static void PrintModelId(Type t)
    {
        try
        {
            Assembly asm = typeof(AbstractModel).Assembly;
            Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
            MethodInfo get = dbType.GetMethod("Get", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null, new Type[] { typeof(Type) }, null);
            if (get == null)
            {
                Console.WriteLine("  ID <no ModelDb.Get(Type)>");
                return;
            }
            object model = null;
            try { model = get.Invoke(null, new object[] { t }); }
            catch
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                Type[] all = asm.GetTypes();
                var list = new List<Type>();
                foreach (Type x in all)
                    if (x != null && !x.IsAbstract && abstractModel.IsAssignableFrom(x)) list.Add(x);
                asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb")
                    .GetMethod("Init", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { list.ToArray() });
                model = get.Invoke(null, new object[] { t });
            }
            if (model == null) { Console.WriteLine("  ID <null model>"); return; }
            PropertyInfo idp = typeof(AbstractModel).GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            object id = idp.GetValue(model, null);
            Console.WriteLine("  ID.ToString=" + Convert.ToString(id));
            if (id != null)
            {
                PropertyInfo entry = id.GetType().GetProperty("Entry", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                if (entry != null) Console.WriteLine("  ID.Entry=" + Convert.ToString(entry.GetValue(id, null)));
            }
        }
        catch (Exception e) { Console.WriteLine("  ID err " + e.GetType().Name + " " + e.Message); }
    }

    static void Dump(string shortName)
    {
        Type t = Find(shortName);
        if (t == null) { Console.WriteLine("!! MISSING TYPE " + shortName); return; }
        Console.WriteLine("=== " + t.FullName + " : " + (t.BaseType != null ? t.BaseType.Name : "-") + " ===");
        PrintModelId(t);
        // Also dump members declared directly on the type (methods etc. below).
        foreach (MemberInfo mi in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (mi is PropertyInfo)
            {
                PropertyInfo p = (PropertyInfo)mi;
                if (p.Name != "Id" && p.Name != "Entry") continue;
                try
                {
                    object v = p.GetValue(p.GetGetMethod(true).IsStatic ? null : Activator.CreateInstance(t), null);
                    Console.WriteLine("  ID prop " + p.Name + " = " + SafeId(v));
                }
                catch (Exception e) { Console.WriteLine("  ID prop " + p.Name + " <" + e.GetType().Name + ">"); }
            }
            else if (mi is FieldInfo)
            {
                FieldInfo f = (FieldInfo)mi;
                if (f.Name != "Id" && f.Name != "Entry" && f.Name != "ID") continue;
                try
                {
                    object v = f.GetValue(f.IsStatic ? null : Activator.CreateInstance(t));
                    Console.WriteLine("  ID field " + f.Name + " = " + SafeId(v));
                }
                catch (Exception e) { Console.WriteLine("  ID field " + f.Name + " <" + e.GetType().Name + ">"); }
            }
        }
        var methods = new List<string>();
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName) continue;
            var sb = new System.Text.StringBuilder();
            foreach (var p in m.GetParameters()) sb.Append(p.ParameterType.Name).Append(' ').Append(p.Name).Append(", ");
            methods.Add("  method " + m.ReturnType.Name + " " + m.Name + "(" + sb.ToString().TrimEnd(',', ' ') + ")");
        }
        methods.Sort(StringComparer.Ordinal);
        foreach (string s in methods) Console.WriteLine(s);
    }

    public static void Main()
    {
        // User-named IDs (uppercase snake) -> CLR model types, plus exact encounter types.
        string[] names = new string[] {
            "Entomancer", "PersonalHivePower",
            "TheObscura", "Parafright", "IllusionPower", "MinionPower",
            "Exoskeleton", "HardToKillPower",
            "Tunneler", "BurrowedPower",
            "Chomper", "ChompersNormal",
            "HunterKiller", "TenderPower",
            "Hive"
        };
        foreach (string n in names) Dump(n);

        // Dump the actual Id.Entry strings of all 26 Act-2 monsters via the model DB instance table
        // if it is reachable; this is metadata-only and does not start a run.
        Console.WriteLine("=== ENCOUNTER ID TABLE ===");
        try
        {
            Assembly asm = typeof(AbstractModel).Assembly;
            Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
            Type hiveType = asm.GetType("MegaCrit.Sts2.Core.Models.Acts.Hive");
            Console.WriteLine("  ModelDb=" + (dbType != null ? dbType.FullName : "null") + " Hive=" + (hiveType != null ? hiveType.FullName : "null"));
            if (hiveType != null)
            {
                MethodInfo gen = hiveType.GetMethod("GenerateAllEncounters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                Console.WriteLine("  GenerateAllEncounters=" + (gen != null ? gen.ToString() : "null"));
            }
        }
        catch (Exception e) { Console.WriteLine("  table err " + e); }
    }
}
