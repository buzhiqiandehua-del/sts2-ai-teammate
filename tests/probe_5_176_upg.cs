using System;
using System.Collections;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Cards;

public static class ProbeUpg
{
    static void DumpType(Type t)
    {
        Console.WriteLine("=== TYPE " + t.FullName);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name + (p.CanRead ? " get" : "") + (p.CanWrite ? " set" : ""));
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (!m.IsSpecialName)
                Console.WriteLine("  M " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(",", Array.ConvertAll(m.GetParameters(), x => x.ParameterType.Name + " " + x.Name)) + ")");
    }

    public static void Main()
    {
        Console.WriteLine("=== CardModel upgrade / clone API");
        DumpType(typeof(CardModel));

        Console.WriteLine("\n=== EnergyCost type");
        Type ec = typeof(CardEnergyCost);
        DumpType(ec);

        Console.WriteLine("\n=== CardKeyword enum");
        foreach (var v in Enum.GetValues(typeof(CardKeyword))) Console.WriteLine("  KW " + v + "=" + (int)v);

        Console.WriteLine("\n=== DynamicVarSet type");
        foreach (var x in typeof(CardModel).Assembly.GetTypes())
            if (x.Name == "DynamicVarSet") { DumpType(x); break; }

        Console.WriteLine("\n=== CardDynamicVar type");
        foreach (var x in typeof(CardModel).Assembly.GetTypes())
            if (x.Name == "CardDynamicVar" || x.Name == "DynamicVariable") { DumpType(x); break; }

        Console.WriteLine("\n=== ModelDb API");
        foreach (var x in typeof(CardModel).Assembly.GetTypes())
            if (x.Name == "ModelDb" || x.Name == "ModelDatabase")
            {
                Console.WriteLine("TYPE " + x.FullName);
                foreach (var m in x.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    Console.WriteLine("  M " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(",", Array.ConvertAll(m.GetParameters(), p => p.ParameterType.Name)) + ")");
            }
    }
}
