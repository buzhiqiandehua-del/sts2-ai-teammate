using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.190 - READ-ONLY sts2.dll metadata probe for the NECROBINDER investigation.
//  * every CardModel whose Id.Entry mentions the Osty / Doom / Soul families
//  * live DynamicVars (Damage / OstyDamage / Hits / DoomPower / Summon ...) as printed
//  * PowerModel surface for DOOM_POWER and anything Osty / Minion / Summon shaped
// No decompilation, no writes, no game state touched.
public static class Probe5190Necro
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

    static object TryNew(Type t)
    {
        try { return Activator.CreateInstance(t, true); }
        catch { return null; }
    }

    static string EntryOf(object inst)
    {
        if (inst == null) return "";
        try
        {
            PropertyInfo p = inst.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p == null) return "";
            object id = p.GetValue(inst, null);
            if (id == null) return "";
            PropertyInfo ep = id.GetType().GetProperty("Entry", BindingFlags.Public | BindingFlags.Instance);
            object e = ep != null ? ep.GetValue(id, null) : null;
            return e != null ? e.ToString() : "";
        }
        catch { return ""; }
    }

    static string SafeStr(object o)
    {
        try { return o == null ? "null" : o.ToString(); } catch (Exception ex) { return "<" + ex.GetType().Name + ">"; }
    }

    static void DumpCard(Type t)
    {
        object inst = TryNew(t);
        if (inst == null) { Console.WriteLine("  !! cannot instantiate " + t.Name); return; }

        string entry = EntryOf(inst);
        string cost = "?", type = "?", rarity = "?", target = "?";
        try
        {
            PropertyInfo pc = t.GetProperty("EnergyCost", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            object c = pc != null ? pc.GetValue(inst, null) : null;
            if (c != null)
            {
                MethodInfo gm = c.GetType().GetMethod("GetWithModifiers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object[] none = null;
                if (gm != null)
                {
                    var ps = gm.GetParameters();
                    if (ps.Length == 1)
                    {
                        Type enumT = ps[0].ParameterType;
                        object zero = Enum.ToObject(enumT, 0);
                        none = new object[] { zero };
                    }
                }
                cost = gm != null && none != null ? SafeStr(gm.Invoke(c, none)) : SafeStr(c);
            }
            PropertyInfo pt = t.GetProperty("Type", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (pt != null) type = SafeStr(pt.GetValue(inst, null));
            PropertyInfo pr = t.GetProperty("Rarity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (pr != null) rarity = SafeStr(pr.GetValue(inst, null));
            PropertyInfo ptg = t.GetProperty("TargetType", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (ptg != null) target = SafeStr(ptg.GetValue(inst, null));
        }
        catch (Exception ex) { Console.WriteLine("  !! meta " + ex.GetType().Name + ": " + ex.Message); }

        Console.WriteLine("=== " + entry + "  [" + t.Name + "]  cost=" + cost + " type=" + type + " rarity=" + rarity + " target=" + target);

        try
        {
            PropertyInfo pdv = t.GetProperty("DynamicVars", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            object dv = pdv != null ? pdv.GetValue(inst, null) : null;
            if (dv == null) { Console.WriteLine("  dynamicvars=<null>"); return; }
            PropertyInfo pKeys = dv.GetType().GetProperty("Keys", BindingFlags.Public | BindingFlags.Instance);
            object keys = pKeys != null ? pKeys.GetValue(dv, null) : null;
            var list = new List<string>();
            var en = keys as IEnumerable;
            if (en != null) foreach (object k in en) { if (k != null) list.Add(k.ToString()); }
            if (list.Count == 0) { Console.WriteLine("  dv <empty>"); return; }
            for (int i = 0; i < list.Count; i++)
            {
                string bv = "?";
                try
                {
                    object val = dv.GetType().GetProperty("Item", new Type[] { typeof(string) }) != null
                        ? dv.GetType().GetProperty("Item", new Type[] { typeof(string) }).GetValue(dv, new object[] { list[i] })
                        : null;
                    if (val != null)
                    {
                        PropertyInfo bp = val.GetType().GetProperty("BaseValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (bp != null) bv = SafeStr(bp.GetValue(val, null));
                    }
                }
                catch (Exception exv) { bv = "<" + exv.GetType().Name + ">"; }
                Console.WriteLine("  dv " + list[i] + " = " + bv);
            }
        }
        catch (Exception ex) { Console.WriteLine("  !! dv " + ex.GetType().Name + ": " + ex.Message); }
    }

    static void DumpType(string name)
    {
        Type t = null;
        foreach (Type x in Types()) if (x != null && (x.Name == name || x.FullName == name)) { t = x; break; }
        if (t == null) { Console.WriteLine("!! type not found: " + name); return; }
        Console.WriteLine("=== TYPE " + t.FullName + " (base " + (t.BaseType != null ? t.BaseType.Name : "-") + ") ===");
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  prop " + p.PropertyType.Name + " " + p.Name);
        foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  field " + f.FieldType.Name + " " + f.Name + (f.IsLiteral ? " = " + f.GetRawConstantValue() : ""));
    }

    public static void Main()
    {
        Type[] all = Types();

        // Discover the exact card entries in the Necrobinder families from the model types themselves.
        var wanted = new List<string>();
        foreach (Type t in all)
        {
            if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            wanted.Add(t.Name);
        }
        wanted.Sort(StringComparer.Ordinal);

        Console.WriteLine("=== ALL CARD MODEL TYPES (" + wanted.Count + ") ===");
        foreach (string n in wanted) Console.WriteLine("  " + n);

        Console.WriteLine();
        Console.WriteLine("=== NECROBINDER FAMILY CARDS ===");
        string[] family = new string[] {
            "OSTY", "UNLEASH", "BODYGUARD", "HIGH_FIVE", "FETCH", "GRAVE_WARDEN", "DEFILE",
            "DOOM", "SOUL", "SACRIFICE", "PROTECTOR", "NECRO", "BONE", "REANIMATE", "SPUR",
            "INVOKE", "DIRGE", "PULL_AGGRO", "CLEANSE", "CALCIFY", "SQUEEZE", "RATTLE",
            "SIC_EM", "BECKON", "DEATHBRINGER", "END_OF_DAYS", "NEGATIVE_PULSE", "OBLIVION",
            "SCOURGE", "COUNTDOWN", "REAPER_FORM", "UNDERWORLD", "SHROUD", "TIMES_UP",
            "NO_ESCAPE", "DEATHS_DOOR", "BLIGHT_STRIKE", "DANSE_MACABRE", "ERADICATE",
            "SNAP", "POKE", "HIGH_FIVE", "FLATTEN", "RIGHT_HAND", "DEFY", "DREDGE",
            "GRAVE", "EIDOLON", "AFTERLIFE", "GLIMPSE", "REAVE", "SEANCE", "SEVERANCE",
            "DEVOUR", "HAUNT", "MERGE", "BURY", "DELAY", "MELANCHOLY", "UNDEATH", "MISERY"
        };
        foreach (Type t in all)
        {
            if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            string up = t.Name.ToUpperInvariant();
            bool hit = false;
            foreach (string k in family) if (up.Contains(k)) { hit = true; break; }
            if (!hit) continue;
            DumpCard(t);
        }

        Console.WriteLine();
        Console.WriteLine("=== POWER MODELS: doom / osty / minion / summon ===");
        foreach (Type t in all)
        {
            if (t == null || t.IsAbstract || !typeof(PowerModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) continue;
            string up = t.Name.ToUpperInvariant();
            if (up.Contains("DOOM") || up.Contains("OSTY") || up.Contains("MINION") || up.Contains("SUMMON")
                || up.Contains("SOUL") || up.Contains("SKELETON") || up.Contains("BONE"))
                Console.WriteLine("  " + t.Name + "|" + EntryOf(TryNew(t)));
        }

        Console.WriteLine();
        Console.WriteLine("=== TYPES: osty / minion / summon shaped ===");
        foreach (Type t in all)
        {
            if (t == null) continue;
            string up = t.Name.ToUpperInvariant();
            if (up.Contains("OSTY") || up.Contains("MINION") || up.Contains("SUMMON"))
                Console.WriteLine("  " + t.FullName + " : base=" + (t.BaseType != null ? t.BaseType.Name : "-"));
        }

        DumpType("DoomPower");
        DumpType("PlayerCombatState");
        DumpType("Creature");
    }
}
