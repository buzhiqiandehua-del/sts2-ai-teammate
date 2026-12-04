using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class ProbeDv
{
    public static void Main()
    {
        Type t = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(x => x.Name == "MadScience");
        Console.WriteLine("TYPE " + t.FullName);
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            Console.WriteLine("F " + f.FieldType + " " + f.Name);
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            Console.WriteLine("P " + p.PropertyType + " " + p.Name + " canwrite=" + p.CanWrite);
    }
}
