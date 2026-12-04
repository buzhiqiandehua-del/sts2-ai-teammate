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
            string path = Path.Combine(@"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64", name);
            if (File.Exists(path)) return Assembly.LoadFrom(path);
            return null;
        };
        Runner.Run();
    }
}

public class Runner
{
    const string STS2 = @"F:/SteamLibrary/steamapps/common/Slay the Spire 2/data_sts2_windows_x86_64/sts2.dll";
    static Assembly asm;
    static Type[] allTypes;

    static Type[] SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static Type T(string n) { return allTypes.FirstOrDefault(t => t.Name == n); }

    static void Dump(Type t, string label)
    {
        if (t == null) { Console.WriteLine(label + " NULL"); return; }
        Console.WriteLine("\n== " + label + " :: " + t.FullName + " base=" + (t.BaseType == null ? "" : t.BaseType.Name));
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (!m.IsSpecialName) Console.WriteLine("  M " + (m as MethodInfo).ReturnType.Name + " " + m.Name + "(" + string.Join(",", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name)) + ")");
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  F " + f.FieldType.Name + " " + f.Name);
    }

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        allTypes = SafeTypes(asm);

        Dump(T("CombatManager"), "CombatManager");
        Dump(T("CombatHistory"), "CombatHistory");
        Dump(T("CardPlayStartedEntry"), "CardPlayStartedEntry");
        Dump(T("CombatHistoryEntry"), "CombatHistoryEntry");
        Dump(T("CardPlay"), "CardPlay");
        Dump(T("ModelDb"), "ModelDb");
        Dump(T("Byrdpip"), "Byrdpip");
        Dump(T("Byrdine"), "Byrdine");
        Dump(T("RelicCmd"), "RelicCmd");
        Dump(T("PowerModel"), "PowerModel");
        Dump(T("PlayerCombatState"), "PlayerCombatState");
        Dump(T("Creature"), "Creature");
        Dump(T("AbstractModel"), "AbstractModel");
        Dump(T("ValuePropExtensions"), "ValuePropExtensions");
        Dump(T("CardCmd"), "CardCmd");
        Dump(T("PlayerChoiceContext"), "PlayerChoiceContext");
    }
}
