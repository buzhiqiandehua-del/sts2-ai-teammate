using System;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;

public static class ProbeUpg3
{
    static string DumpMeta(CardModel c)
    {
        string s = "";
        try { s += "IsMutable=" + c.IsMutable + " IsCanonical=" + c.IsCanonical + " "; } catch (Exception e) { s += "IM-ERR:" + e.Message + " "; }
        try { s += "EnergyCost=" + (c.EnergyCost == null ? "NULL" : c.EnergyCost.Canonical.ToString()) + " "; } catch (Exception e) { s += "EC-ERR:" + e.Message + " "; }
        try { s += "DynNull=" + (c.DynamicVars == null) + " Count=" + (c.DynamicVars == null ? -1 : c.DynamicVars.Count) + " "; } catch (Exception e) { s += "DV-ERR:" + e.Message + " "; }
        try { foreach (var k in c.Keywords) s += "KW:" + k + " "; } catch { }
        return s;
    }
    static string VarsStr(CardModel c)
    {
        if (c.DynamicVars == null) return "";
        List<string> p = new List<string>();
        try
        {
            foreach (var k in c.DynamicVars.Keys)
            {
                object v = c.DynamicVars[k];
                decimal bv = -9999m;
                if (v != null) { var bp = v.GetType().GetProperty("BaseValue"); if (bp != null) try { bv = Convert.ToDecimal(bp.GetValue(v, null)); } catch { } }
                p.Add(k + "=" + bv);
            }
        }
        catch (Exception e) { p.Add("ERR:" + e.Message); }
        p.Sort(); return string.Join(",", p.ToArray());
    }
    static MethodInfo FindUpgradeInternal(Type t)
    {
        var m = t.GetMethod("UpgradeInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return m;
    }
    static MethodInfo FindOnUpgrade(Type t)
    {
        var m = t.GetMethod("OnUpgrade", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return m;
    }
    public static void Main()
    {
        string[] samples = { "Apotheosis", "Corruption", "Apparition", "StrikeIronclad", "Afterimage", "Armaments" };
        foreach (var name in samples)
        {
            Type t = null;
            foreach (var x in typeof(CardModel).Assembly.GetTypes()) if (x.Name == name && typeof(CardModel).IsAssignableFrom(x)) { t = x; break; }
            if (t == null) { Console.WriteLine(name + " NO_TYPE"); continue; }
            CardModel c = null;
            try { c = (CardModel)Activator.CreateInstance(t, true); } catch (Exception e) { Console.WriteLine(name + " CTOR_ERR " + e.Message); continue; }
            Console.WriteLine("=== " + name + " BEFORE " + DumpMeta(c) + " vars=[" + VarsStr(c) + "]");
            // Try OnUpgrade directly
            var ou = FindOnUpgrade(t);
            Console.WriteLine("  OnUpgrade declared in " + (ou == null ? "NULL" : ou.DeclaringType.Name));
            if (ou != null)
            {
                try { ou.Invoke(c, null); Console.WriteLine("  OnUpgrade OK  AFTER " + DumpMeta(c) + " vars=[" + VarsStr(c) + "]"); }
                catch (Exception e) { Console.WriteLine("  OnUpgrade ERR " + (e.InnerException != null ? e.InnerException.GetType().Name + ":" + e.InnerException.Message : e.Message)); }
            }
        }
    }
}
