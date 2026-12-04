using System;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;

public static class ProbeUpg5
{
    static FieldInfo _mutableField;
    static MethodInfo _upgradeInternal;
    static MethodInfo _finalizeUpgrade;
    static void Init()
    {
        Type am = typeof(AbstractModel);
        _mutableField = am.GetField("<IsMutable>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _upgradeInternal = typeof(CardModel).GetMethod("UpgradeInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _finalizeUpgrade = typeof(CardModel).GetMethod("FinalizeUpgradeInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    }
    static void MakeMutable(CardModel c)
    {
        if (_mutableField != null) _mutableField.SetValue(c, true);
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
    static string Meta(CardModel c)
    {
        string s = "mutable=" + c.IsMutable + " canonical=" + c.IsCanonical + " cost=" + (c.EnergyCost == null ? -1 : c.EnergyCost.Canonical) + " star=" + c.CanonicalStarCost + " upg=" + c.IsUpgraded + " kw=";
        foreach (var k in c.Keywords) s += k + ",";
        return s;
    }
    public static void Main()
    {
        Init();
        string[] samples = { "Apotheosis", "Corruption", "Apparition", "StrikeIronclad", "Afterimage", "Armaments", "WellLaidPlans", "Hologram", "Discovery", "CalculatedGamble" };
        foreach (var name in samples)
        {
            Type t = null;
            foreach (var x in typeof(CardModel).Assembly.GetTypes()) if (x.Name == name && typeof(CardModel).IsAssignableFrom(x)) { t = x; break; }
            if (t == null) { Console.WriteLine(name + " NO_TYPE"); continue; }
            CardModel c = (CardModel)Activator.CreateInstance(t, true);
            MakeMutable(c);
            Console.WriteLine("=== " + name + " BEFORE " + Meta(c) + " vars=[" + VarsStr(c) + "]");
            try { _upgradeInternal.Invoke(c, null); Console.WriteLine("  UPG_OK   AFTER " + Meta(c) + " vars=[" + VarsStr(c) + "]"); }
            catch (Exception e) { Console.WriteLine("  UPG_ERR " + (e.InnerException != null ? e.InnerException.GetType().Name + ":" + e.InnerException.Message : e.Message)); }
        }
    }
}
