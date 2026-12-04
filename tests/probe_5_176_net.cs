using System;
using System.Reflection;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;

public static class ProbeNet
{
    static void DumpType(Type t, string label)
    {
        Console.WriteLine("=== " + label + " :: " + (t == null ? "NULL" : t.FullName));
        if (t == null) return;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name);
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  F " + f.FieldType.Name + " " + f.Name);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (!m.IsSpecialName) Console.WriteLine("  M " + m.ReturnType.Name + " " + m.Name + "(" + string.Join(",", Array.ConvertAll(m.GetParameters(), x => x.ParameterType.Name)) + ")");
    }
    public static void Main()
    {
        var asm = typeof(CardModel).Assembly;
        // Find NetService / NetGameType / RunManager.NetService
        foreach (var t in asm.GetTypes())
        {
            if (t.Name == "NetService" || t.Name == "NetGameType" || t.Name == "NetClient" || t.Name == "NetHost"
                || t.Name == "RunManager" || t.Name == "HandshakeManager" || t.Name == "LocalContext")
            {
                if (t.Name == "RunManager" || t.Name == "HandshakeManager" || t.Name == "LocalContext" || t.Name == "NetService" || t.Name == "NetGameType")
                    DumpType(t, t.Name);
            }
        }
        // Enum values for NetGameType
        foreach (var t in asm.GetTypes())
            if (t.IsEnum && t.Name.IndexOf("Net", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Console.WriteLine("ENUM " + t.FullName + " : " + string.Join(",", Enum.GetNames(t)));
            }
    }
}
