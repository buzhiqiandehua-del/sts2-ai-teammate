using System;
using System.Collections;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;

public static class ProbeUpg2
{
    static string Vars(DynamicVarSet dvs)
    {
        if (dvs == null) return "";
        List<string> parts = new List<string>();
        try
        {
            foreach (var k in dvs.Keys)
            {
                object v = dvs[k];
                if (v == null) continue;
                decimal bv = -9999m;
                try { var bp = v.GetType().GetProperty("BaseValue"); if (bp != null) bv = Convert.ToDecimal(bp.GetValue(v, null)); } catch { }
                parts.Add(k + "=" + bv);
            }
        }
        catch (Exception e) { parts.Add("ERR:" + e.Message); }
        parts.Sort();
        return string.Join(",", parts.ToArray());
    }
    static string Kws(CardModel c)
    {
        List<string> p = new List<string>();
        try { foreach (var k in c.Keywords) p.Add(k.ToString()); } catch { }
        p.Sort();
        return string.Join("|", p.ToArray());
    }
    static int Cost(CardModel c)
    {
        try { if (c.EnergyCost != null) return c.EnergyCost.Canonical; } catch { }
        return -1;
    }

    static List<Type> CardTypes()
    {
        var list = new List<Type>();
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types; }
        foreach (var t in types)
        {
            if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
            list.Add(t);
        }
        return list;
    }

    static CardModel GetCard(Type t)
    {
        try { return Activator.CreateInstance(t, true) as CardModel; }
        catch { try { return System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t) as CardModel; } catch { return null; } }
    }

    public static void Main()
    {
        var types = CardTypes();
        Console.WriteLine("CARD_TYPES " + types.Count);
        var all = new List<CardModel>();
        foreach (var t in types) { var c = GetCard(t); if (c != null) all.Add(c); }
        Console.WriteLine("RESOLVED " + all.Count);
        int upgradable = 0;
        foreach (var c in all) { try { if (c != null && c.IsUpgradable) upgradable++; } catch { } }
        Console.WriteLine("UPGRADABLE " + upgradable);

        string[] samples = { "Apotheosis", "Corruption", "WellLaidPlans", "Apparition", "Discovery", "Hologram",
            "Afterimage", "CalculatedGamble", "StrikeIronclad", "DefendSilent", "Armaments", "Malaise", "StormOfSteel",
            "HiddenDaggers", "KnifeTrap", "TrueGrit", "FeedingFrenzy", "PiercingWail" };
        foreach (var name in samples)
        {
            CardModel src = null;
            foreach (var c in all) if (c != null && c.GetType().Name == name) { src = c; break; }
            if (src == null) { Console.WriteLine("SAMPLE " + name + " NOT_FOUND"); continue; }
            try
            {
                CardModel clone = src.ToMutable();
                if (clone == null) { Console.WriteLine("SAMPLE " + name + " CLONE_NULL"); continue; }
                int cb = Cost(clone), sb = clone.CanonicalStarCost;
                string kwb = Kws(clone), vb = Vars(clone.DynamicVars);
                bool upBefore = clone.IsUpgraded;
                clone.UpgradeInternal();
                int ca = Cost(clone), sa = clone.CanonicalStarCost;
                string kwa = Kws(clone), va = Vars(clone.DynamicVars);
                bool upAfter = clone.IsUpgraded;
                Console.WriteLine("SAMPLE " + name + " upg=" + upBefore + "->" + upAfter
                    + " cost=" + cb + "->" + ca + " star=" + sb + "->" + sa
                    + " kw=[" + kwb + "]->[" + kwa + "]"
                    + " vars=[" + vb + "]->[" + va + "]");
            }
            catch (Exception e)
            {
                Console.WriteLine("SAMPLE " + name + " UPG_ERR " + e.GetType().Name + ":" + e.Message);
            }
        }

        int ok = 0, err = 0, skip = 0;
        List<string> errNames = new List<string>();
        foreach (var c in all)
        {
            if (c == null) continue;
            bool up;
            try { up = c.IsUpgradable; } catch { continue; }
            if (!up) { skip++; continue; }
            try
            {
                CardModel clone = c.ToMutable();
                if (clone == null) { err++; errNames.Add(c.GetType().Name + ":nullclone"); continue; }
                clone.UpgradeInternal();
                ok++;
            }
            catch (Exception e) { err++; if (errNames.Count < 30) errNames.Add(c.GetType().Name + ":" + e.GetType().Name); }
        }
        Console.WriteLine("SWEEP ok=" + ok + " err=" + err + " skipNonUp=" + skip);
        foreach (var n in errNames) Console.WriteLine("  ERRCARD " + n);
    }
}
