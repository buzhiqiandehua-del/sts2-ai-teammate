using System;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class ProbeNet2
{
    public static void Main()
    {
        var asm = typeof(CardModel).Assembly;
        foreach (var t in asm.GetTypes())
        {
            if (t.Name == "INetGameService")
            {
                Console.WriteLine("=== " + t.FullName);
                foreach (var p in t.GetProperties()) Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name);
                foreach (var m in t.GetMethods()) if (!m.IsSpecialName) Console.WriteLine("  M " + m.ReturnType.Name + " " + m.Name);
            }
        }
        // Look for GameType / NetGameType properties on any net service
        foreach (var t in asm.GetTypes())
        {
            if (t.Name.IndexOf("NetGameService", StringComparison.OrdinalIgnoreCase) >= 0 || t.Name.IndexOf("NetService", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Console.WriteLine("TYPE " + t.FullName);
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                    if (p.Name.IndexOf("Type", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("Mode", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("Local", StringComparison.OrdinalIgnoreCase) >= 0)
                        Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name);
            }
        }
    }
}
