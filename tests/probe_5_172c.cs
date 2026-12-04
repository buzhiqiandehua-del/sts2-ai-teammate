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

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        var ns = new SortedSet<string>();
        foreach (var t in asm.GetTypes())
        {
            if (!t.IsClass || t.IsAbstract) continue;
            if (t.Namespace == null) continue;
            if (t.Namespace.Contains("Cards")) ns.Add(t.Namespace);
        }
        foreach (var s in ns) Console.WriteLine("NS " + s);
        Console.WriteLine("--- silent-named types ---");
        foreach (var t in asm.GetTypes().Where(t => t.Name.StartsWith("Silent")||t.Name.Contains("SilentCard")).OrderBy(t=>t.Name))
            Console.WriteLine("T " + t.FullName + " kind=" + (t.IsClass?"class":t.IsEnum?"enum":"other"));
    }
}
