using System;
using System.Reflection;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;

public class Probe5213Choice
{
    private static void Dump(Type t)
    {
        Console.WriteLine("TYPE " + t.FullName);
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            Console.WriteLine("  FIELD " + f.FieldType.Name + " " + f.Name);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            if (m.Name.IndexOf("Choice", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("Wait", StringComparison.OrdinalIgnoreCase) >= 0)
                Console.WriteLine("  METHOD " + m);
    }

    public static void Main()
    {
        Dump(typeof(PlayerChoiceSynchronizer));
        Type t = typeof(MegaCrit.Sts2.Core.GameActions.PlayerChoiceResult);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            Console.WriteLine("RESULT_STATIC " + m);
    }
}
