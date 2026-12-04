using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class Probe5179Cards
{
    static Type[] T()
    {
        try { return typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    public static void Main()
    {
        string[] names = { "Ricochet", "RipAndTear", "SwordBoomerang", "SweepingGaze", "DingyDagger", "StrikeSilent", "DefendSilent", "Hologram", "MementoMori", "Neutralize" };
        foreach (string n in names)
        {
            Type t = T().FirstOrDefault(x => x.Name == n && typeof(CardModel).IsAssignableFrom(x) && !x.IsAbstract);
            if (t == null) { Console.WriteLine(n + " -> NOT FOUND"); continue; }
            CardModel c = null;
            try { c = (CardModel)Activator.CreateInstance(t, true); } catch (Exception e) { Console.WriteLine(n + " ctor fail " + e.Message); }
            if (c == null) continue;
            Console.WriteLine(n + " id=" + (c.Id != null ? c.Id.Entry : "?") + " type=" + c.Type + " target=" + c.TargetType
                + " cost=" + c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All));
            try
            {
                if (c.DynamicVars != null)
                    foreach (var kv in c.DynamicVars) Console.WriteLine("   DV " + kv.Key + "=" + kv.Value.BaseValue);
            }
            catch { }
        }
    }
}
