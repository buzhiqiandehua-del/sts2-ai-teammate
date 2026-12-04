using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using MegaCrit.Sts2.Core.Models;

// Directive #5.183 - READ-ONLY probe: full card catalog + GlassOrb semantics.
public static class Probe5183Cards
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

    public static int Main(string[] args)
    {
        _asm = typeof(AbstractModel).Assembly;
        Type db = _asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        Boot(db);
        Console.WriteLine("MODELDB_METHODS=" + string.Join(",", db.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name.IndexOf("Card", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("All", StringComparison.OrdinalIgnoreCase) >= 0)
            .Select(m => m.Name).Distinct().ToArray()));

        int total = 0;
        var byNs = new Dictionary<string, int>();
        var ids = new List<string>();
        foreach (Type t in Types())
        {
            if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) continue;
            if (!typeof(CardModel).IsAssignableFrom(t) || !Contains(db, t)) continue;
            total++;
            string ns = t.Namespace ?? "?";
            if (!byNs.ContainsKey(ns)) byNs[ns] = 0;
            byNs[ns]++;
            ids.Add(t.Name);
        }
        Console.WriteLine("CARD_TOTAL=" + total);
        Console.WriteLine("CARD_NAMES=" + string.Join(",", ids.ToArray()));
        foreach (var kv in byNs) Console.WriteLine("NS " + kv.Key + " = " + kv.Value);

        string[] names = { "Radiate", "LunarBlast", "HeavenlyDrill", "DeathsDoor", "Glasswork", "PerfectedStrike",
            "GunkUp", "RocketPunch", "Uproar", "Bolas", "ThrummingHatchet", "BeatIntoShape", "MakeItSo",
            "DeathMarch", "TimesUp", "PullFromBelow", "SoulStorm", "Squeeze", "BansheesCry", "HighFive",
            "WahHammer", "Nail", "Uproot", "WahBlast", "HarmonicShield", "CrescentSpear", "KinglyKick" };
        Type[] all = Types();
        foreach (string n in names)
        {
            Type t = null; foreach (var x in all) if (x != null && x.Name == n && typeof(CardModel).IsAssignableFrom(x)) { t = x; break; }
            if (t == null) { Console.WriteLine("CARD " + n + " | MISSING"); continue; }
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            if (inst == null) try { inst = FormatterServices.GetUninitializedObject(t); } catch { }
            string dvs = "";
            object d = Get(inst, "DynamicVars");
            IDictionary dict = d as IDictionary;
            if (dict != null)
            {
                var parts = new List<string>();
                foreach (DictionaryEntry de in dict) parts.Add(de.Key + "=" + Get(de.Value, "BaseValue"));
                dvs = string.Join(",", parts.ToArray());
            }
            Console.WriteLine("CARD " + n + " | id=" + Get(inst, "Id") + " | star=" + Get(inst, "CanonicalStarCost")
                + " | dv=[" + dvs + "]");
        }

        Type glassT = null; foreach (var x in all) if (x != null && x.Name == "GlassOrb") { glassT = x; break; }
        if (glassT != null)
        {
            foreach (var ci in glassT.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                byte[] cil = null; try { cil = ci.GetMethodBody().GetILAsByteArray(); } catch { }
                Console.WriteLine("CTORIL = " + (cil == null ? "none" : string.Join(" ", cil.Select(b => b.ToString("X2")).ToArray())));
            }
            foreach (var mi in glassT.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (mi.Name != ".ctor" && mi.Name != "get_PassiveVal" && mi.Name != "get_EvokeVal") continue;
                byte[] il = null; try { il = mi.GetMethodBody().GetILAsByteArray(); } catch { }
                Console.WriteLine("IL " + mi.Name + " = " + (il == null ? "none" : string.Join(" ", il.Select(b => b.ToString("X2")).ToArray())));
            }
            foreach (int tok in new int[] { 0x06001C48, 0x06001C4D, 0x06001C1B, 0x0A001658, 0x0A0015ED })
            {
                try
                {
                    var mb = glassT.Module.ResolveMethod(tok);
                    byte[] il2 = null; try { il2 = mb.GetMethodBody().GetILAsByteArray(); } catch { }
                    Console.WriteLine("RESOLVE " + tok.ToString("X8") + " " + mb.DeclaringType.Name + "." + mb.Name + " IL=" + (il2 == null ? "none" : string.Join(" ", il2.Select(b => b.ToString("X2")).ToArray())));
                }
                catch (Exception ex) { Console.WriteLine("RESOLVE " + tok.ToString("X8") + " ERR " + ex.GetType().Name); }
            }
            Console.WriteLine("GLASS_BASE=" + glassT.BaseType.FullName);
            foreach (var p0 in glassT.BaseType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  BASEPROP " + p0.Name + " type=" + p0.PropertyType.FullName);
        }
        foreach (string on in new string[] { "GlassOrb", "Glasswork" })
        {
            Type t = null; foreach (var x in all) if (x != null && x.Name == on) { t = x; break; }
            Console.WriteLine("ORB " + on + " => " + (t == null ? "MISSING" : t.FullName));
            if (t == null) continue;
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                object v = null;
                try { v = p.GetValue(null, null); } catch { }
                if (v == null)
                {
                    object inst = null;
                    try { inst = FormatterServices.GetUninitializedObject(t); } catch { }
                    if (inst != null) try { v = p.GetValue(inst, null); } catch { }
                }
                Console.WriteLine("  PROP " + p.Name + " type=" + (p.PropertyType != null ? p.PropertyType.FullName : "?") + " = [" + v + "]");
                if (v != null && (p.Name == "PassiveVal" || p.Name == "EvokeVal"))
                {
                    foreach (var f2 in v.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                        Console.WriteLine("    VFIELD " + f2.Name + " = " + (f2.IsStatic ? f2.GetValue(null) : f2.GetValue(v)));
                    foreach (var p2 in v.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                    { object v2 = null; try { v2 = p2.GetValue(v, null); } catch { } Console.WriteLine("    VPROP " + p2.Name + " = [" + v2 + "]"); }
                }
            }
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("  FIELD " + f.Name + " = " + (f.IsStatic ? f.GetValue(null) : "instance"));
            object uinst = null;
            try { uinst = FormatterServices.GetUninitializedObject(t); } catch { }
            if (uinst != null)
                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                { object fv = null; try { fv = f.GetValue(uinst); } catch { } Console.WriteLine("  UFIELD " + f.Name + " = [" + fv + "]"); }
            object ginst = null;
            try { ginst = Activator.CreateInstance(t, true); } catch (Exception ex) { Console.WriteLine("  ACT ERR " + ex.GetType().Name); }
            if (ginst != null)
            {
                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                { object fv = null; try { fv = f.GetValue(ginst); } catch { } Console.WriteLine("  IFIELD " + f.Name + " = [" + fv + "]"); }
                foreach (var pn in new string[] { "PassiveVal", "EvokeVal" })
                { object pv = null; try { pv = t.GetProperty(pn, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ginst, null); } catch (Exception ex) { Console.WriteLine("  PERR " + pn + " " + ex.GetType().Name); } Console.WriteLine("  IPROP " + pn + " = [" + pv + "]"); }
            }
        }
        return 0;
    }
}
