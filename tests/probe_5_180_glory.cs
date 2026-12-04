using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.180: read-only sts2.dll probe.
//  1) Act 3 (Glory) -> every EncounterModel from Glory.GenerateAllEncounters() and each
//     EncounterModel.AllPossibleMonsters roster (ground truth for Act3GloryMonsterRegistry).
//  2) SlipperyBridge / AbyssalBaths / TabletOfTruth option TextKeys, to prove the
//     ".title" / ".description" suffix normalisation contract.
// No decompilation: type metadata + public property values only.
public static class Probe5180Glory
{
    static Type[] StsTypes()
    {
        try { return typeof(AbstractModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            return l.ToArray();
        }
    }

    static object Get(object o, string name)
    {
        if (o == null) return null;
        try
        {
            PropertyInfo p = o.GetType().GetProperty(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (p != null) return p.GetValue(o, null);
            FieldInfo f = o.GetType().GetField(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (f != null) return f.GetValue(o);
        }
        catch { }
        return null;
    }

    static bool BootstrapModelDb(Type dbType, Assembly asm)
    {
        try
        {
            Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
            if (abstractModel == null) return false;
            Type[] all = StsTypes();
            List<Type> subtypes = new List<Type>();
            for (int i = 0; i < all.Length; i++)
            {
                Type t = all[i];
                if (t == null || t.IsAbstract) continue;
                if (!abstractModel.IsAssignableFrom(t)) continue;
                subtypes.Add(t);
            }
            MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
            if (init == null) return false;
            init.Invoke(null, new object[] { subtypes.ToArray() });
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("BOOTSTRAP FAIL: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    static bool ModelDbContains(Type dbType, Type modelType)
    {
        try
        {
            MethodInfo contains = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (contains == null) return false;
            object v = contains.Invoke(null, new object[] { modelType });
            return v is bool && (bool)v;
        }
        catch { return false; }
    }

    static MethodInfo FindStaticOneArgTypeMethod(Type type, string name)
    {
        try
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo mi = methods[i];
                if (mi.Name != name || mi.IsGenericMethod) continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Type)) return mi;
            }
        }
        catch { }
        return null;
    }

    public static int Main(string[] args)
    {
        Assembly asm = typeof(AbstractModel).Assembly;
        Console.WriteLine("ASSEMBLY=" + asm.GetName().Name + " v" + asm.GetName().Version);

        Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        Type gloryType = asm.GetType("MegaCrit.Sts2.Core.Models.Acts.Glory");
        Console.WriteLine("ModelDb=" + (dbType != null) + " Glory=" + (gloryType != null));
        if (dbType == null || gloryType == null) return 2;

        if (!ModelDbContains(dbType, gloryType))
        {
            Console.WriteLine("ModelDb bootstrap -> " + BootstrapModelDb(dbType, asm));
        }

        MethodInfo getByType = FindStaticOneArgTypeMethod(dbType, "Get");
        if (getByType == null) { Console.WriteLine("ModelDb.Get(Type) missing"); return 2; }
        object act = getByType.Invoke(null, new object[] { gloryType });
        MethodInfo gen = gloryType.GetMethod("GenerateAllEncounters",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        IEnumerable encs = gen != null && act != null ? gen.Invoke(act, null) as IEnumerable : null;
        if (encs == null) { Console.WriteLine("GenerateAllEncounters null"); return 2; }

        var monsters = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int encCount = 0;
        Console.WriteLine("=== GLORY ENCOUNTERS ===");
        foreach (object e in encs)
        {
            if (e == null) continue;
            encCount++;
            Type et = e.GetType();
            var roster = new List<string>();
            PropertyInfo ap = et.GetProperty("AllPossibleMonsters",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            IEnumerable ms = ap != null ? ap.GetValue(e, null) as IEnumerable : null;
            if (ms != null)
            {
                foreach (object mo in ms)
                {
                    if (mo == null) continue;
                    string mn = mo.GetType().Name;
                    if (!roster.Contains(mn)) roster.Add(mn);
                    if (seen.Add(mn)) monsters.Add(mn);
                }
            }
            // room / HP hints
            object roomType = Get(e, "RoomType");
            Console.WriteLine(et.Name + " | room=" + (roomType != null ? roomType.ToString() : "?")
                + " | " + string.Join(",", roster.ToArray()));
        }
        Console.WriteLine("ENCOUNTER_COUNT=" + encCount);
        Console.WriteLine("MONSTER_COUNT=" + monsters.Count);
        monsters.Sort(StringComparer.Ordinal);
        Console.WriteLine("=== GLORY MONSTERS ===");
        foreach (string m in monsters) Console.WriteLine(m);

        Console.WriteLine("=== MONSTER HP / POWERS ===");
        foreach (string m in monsters)
        {
            Type mt = null;
            Type[] all = StsTypes();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].Name == m && typeof(MonsterModel).IsAssignableFrom(all[i])) { mt = all[i]; break; }
            }
            if (mt == null) { Console.WriteLine(m + " | (not a MonsterModel)"); continue; }
            string minHp = "", maxHp = "";
            try
            {
                object inst = Activator.CreateInstance(mt, true);
                minHp = Convert.ToString(Get(inst, "MinHp"));
                maxHp = Convert.ToString(Get(inst, "MaxHp"));
                if (string.IsNullOrEmpty(minHp)) minHp = Convert.ToString(Get(inst, "MinInitialHp"));
                if (string.IsNullOrEmpty(maxHp)) maxHp = Convert.ToString(Get(inst, "MaxInitialHp"));
            }
            catch (Exception ex) { minHp = "ctor-fail:" + ex.GetType().Name; }
            Console.WriteLine(m + " | hp=" + minHp + "-" + maxHp);
        }

        // ---- SlipperyBridge / AbyssalBaths / TabletOfTruth option keys ----
        Console.WriteLine("=== EVENT OPTION KEYS ===");
        foreach (string evName in new string[] { "SlipperyBridge", "AbyssalBaths", "TabletOfTruth" })
        {
            Type evt = null;
            Type[] all = StsTypes();
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && all[i].Name == evName) { evt = all[i]; break; }
            if (evt == null) { Console.WriteLine(evName + " | type missing"); continue; }
            object inst = null;
            try { inst = Activator.CreateInstance(evt, true); } catch (Exception ex) { Console.WriteLine(evName + " | ctor-fail " + ex.GetType().Name); continue; }
            if (inst == null) { Console.WriteLine(evName + " | null"); continue; }
            // Walk every page + its options via reflection on the event's pages dictionary.
            object pages = Get(inst, "Pages");
            IEnumerable pageEnum = pages as IEnumerable;
            int printed = 0;
            if (pageEnum != null)
            {
                foreach (object kv in pageEnum)
                {
                    object page = kv;
                    // KeyValuePair<,> -> Value
                    try
                    {
                        PropertyInfo vp = kv.GetType().GetProperty("Value");
                        if (vp != null) page = vp.GetValue(kv, null);
                    }
                    catch { }
                    object opts = Get(page, "Options");
                    IEnumerable oe = opts as IEnumerable;
                    if (oe == null) continue;
                    foreach (object o in oe)
                    {
                        if (o == null) continue;
                        string tk = Convert.ToString(Get(o, "TextKey"));
                        object title = Get(o, "Title");
                        string loc = Convert.ToString(Get(title, "LocEntryKey"));
                        Console.WriteLine(evName + " | page=" + Convert.ToString(Get(page, "Key"))
                            + " | textKey=" + tk + " | locEntry=" + loc);
                        printed++;
                    }
                }
            }
            if (printed == 0) Console.WriteLine(evName + " | (no pages/options readable)");
        }

        return 0;
    }
}
