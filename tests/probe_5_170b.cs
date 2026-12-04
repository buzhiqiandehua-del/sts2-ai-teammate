using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

public class Program
{
    public static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string path = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(path)) return Assembly.LoadFrom(path);
            return null;
        };
        var asm = Assembly.LoadFrom(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll");

        Type player = asm.GetTypes().First(t => t.Name == "Player" && t.IsClass);
        Console.WriteLine("--- Player relic/deck members ---");
        foreach (var p in player.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (p.Name.Contains("Relic") || p.Name.Contains("Deck") || p.Name.Contains("Potion") || p.Name.Contains("Act"))
                Console.WriteLine("PROP " + p.PropertyType.Name + " " + p.Name);
        }
        foreach (var f in player.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (f.Name.Contains("relic") || f.Name.Contains("deck") || f.Name.Contains("potion"))
                Console.WriteLine("FIELD " + f.FieldType.Name + " " + f.Name);
        }

        Type ccr = asm.GetTypes().FirstOrDefault(t => t.Name == "CardCreationResult");
        Console.WriteLine("--- CardCreationResult = " + (ccr != null ? ccr.FullName : "NOT FOUND") + " ---");
        if (ccr != null)
        {
            foreach (var c in ccr.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("CTOR (" + string.Join(",", c.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name)) + ")");
            foreach (var p in ccr.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("CCPROP " + p.PropertyType.Name + " " + p.Name + " canWrite=" + p.CanWrite);
            foreach (var f in ccr.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("CCFIELD " + f.FieldType.Name + " " + f.Name);
        }

        Type cm = asm.GetTypes().First(t => t.Name == "CombatManager" && t.IsClass);
        Console.WriteLine("--- CombatManager static/instance ---");
        foreach (var p in cm.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Take(12))
            Console.WriteLine("CMPROP(static) " + p.PropertyType.Name + " " + p.Name + " canWrite=" + p.CanWrite);

        Type rm = asm.GetTypes().First(t => t.Name == "RunManager");
        foreach (var p in rm.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            Console.WriteLine("RMPROP(static) " + p.PropertyType.Name + " " + p.Name + " canWrite=" + p.CanWrite);
    }
}
