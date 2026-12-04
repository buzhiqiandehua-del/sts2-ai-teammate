using System;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Cards;

public static class ProbeUpg6
{
    static FieldInfo _mutableField;
    static MethodInfo _upgradeInternal;
    static void Init()
    {
        _mutableField = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _upgradeInternal = typeof(CardModel).GetMethod("UpgradeInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    }
    static void DumpEC(object ec, string label)
    {
        Console.WriteLine("  EC " + label + " type=" + ec.GetType().Name);
        foreach (var f in ec.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            if (f.FieldType == typeof(int) || f.FieldType == typeof(bool))
                Console.WriteLine("    " + f.Name + "=" + f.GetValue(ec));
    }
    public static void Main()
    {
        Init();
        string[] samples = { "WellLaidPlans", "Apotheosis", "Corruption", "ToolsOfTheTrade", "Nightmare", "BulletTime", "FeedingFrenzy" };
        foreach (var name in samples)
        {
            Type t = null;
            foreach (var x in typeof(CardModel).Assembly.GetTypes()) if (x.Name == name && typeof(CardModel).IsAssignableFrom(x)) { t = x; break; }
            if (t == null) { Console.WriteLine(name + " NO_TYPE"); continue; }
            CardModel c = (CardModel)Activator.CreateInstance(t, true);
            _mutableField.SetValue(c, true);
            Console.WriteLine("=== " + name);
            DumpEC(c.EnergyCost, "before");
            _upgradeInternal.Invoke(c, null);
            DumpEC(c.EnergyCost, "after");
            Console.WriteLine("  EC.Canonical=" + c.EnergyCost.Canonical);
        }
    }
}
