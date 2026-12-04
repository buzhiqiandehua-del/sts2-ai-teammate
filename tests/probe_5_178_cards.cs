using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;

// Directive #5.178: read-only sts2.dll probe for the 10 enemy-Strength-loss cards,
// SHACKLING_POTION, SUNDER and the out-of-combat scaling cards. No decompilation:
// only Activator.CreateInstance + public/protected reflection.
public static class Probe5178Cards
{
    static Type[] StsTypes()
    {
        try { return typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static CardModel Make(string typeName)
    {
        Type t = StsTypes().FirstOrDefault(x => x.Name == typeName && typeof(CardModel).IsAssignableFrom(x) && !x.IsAbstract);
        if (t == null) return null;
        try { return (CardModel)Activator.CreateInstance(t, true); }
        catch (Exception e) { Console.WriteLine("  CREATE FAIL " + typeName + " " + e.Message); return null; }
    }

    static string Safe(object o)
    {
        if (o == null) return "null";
        try { return o.ToString(); } catch { return "?"; }
    }

    public static void Main()
    {
        string[] names = {
            "PiercingWail", "DarkShackles", "CrushUnder", "DyingStar", "EnfeeblingTouch",
            "Mangle", "Malaise", "Resonance", "SharedFate", "MonarchsGaze",
            "ShacklingPotion", "Sunder", "Feed", "HandOfGreed", "ShowOff",
            "Alchemize", "GeneticAlgorithm", "TheScythe", "Royalties", "ForbiddenGrimoire", "MadScience",
            "Coolheaded"
        };
        foreach (string n in names)
        {
            CardModel c = Make(n);
            Console.WriteLine("\n=== " + n + " -> " + (c == null ? "NULL" : Safe(c.Id != null ? c.Id.Entry : "?")));
            if (c == null) continue;
            Console.WriteLine("  Type=" + Safe(c.Type) + " Target=" + Safe(c.TargetType));
            try { Console.WriteLine("  Cost=" + c.EnergyCost.GetWithModifiers(CostModifiers.All)); } catch (Exception e) { Console.WriteLine("  Cost ERR " + e.Message); }
            try
            {
                if (c.DynamicVars != null)
                    foreach (var kv in c.DynamicVars)
                        Console.WriteLine("  DV " + kv.Key + " = " + Safe(kv.Value != null ? kv.Value.BaseValue : -999));
            }
            catch (Exception e) { Console.WriteLine("  DV ERR " + e.Message); }
            // Powers attached to the card (if public)
            try
            {
                var pt = c.GetType().GetProperty("Powers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pt != null)
                {
                    object pv = pt.GetValue(c, null);
                    if (pv != null) Console.WriteLine("  Powers=" + Safe(pv));
                }
            }
            catch { }
        }
        Console.WriteLine("\n=== Power types presence ===");
        foreach (string pn in new[] { "PiercingWailPower", "ShackledPower", "MonarchsGazePower", "MinionPower", "ImprovementPower" })
        {
            Type t = StsTypes().FirstOrDefault(x => x.Name == pn);
            Console.WriteLine("  " + pn + " -> " + (t == null ? "NULL" : t.FullName));
        }
    }
}
