using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

public static class ProbeLoc2
{
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string p = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", shortName);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
        return Run();
    }

    private static void PrintMethodIL(MethodBase m)
    {
        if (m == null) return;
        var body = m.GetMethodBody();
        if (body == null) return;
        byte[] il = body.GetILAsByteArray();
        Module module = m.Module;
        List<string> calls = new List<string>();
        for (int i = 0; i < il.Length; i++)
        {
            byte op = il[i];
            if (op == 0x28 || op == 0x6f)
            {
                if (i + 4 < il.Length)
                {
                    int token = BitConverter.ToInt32(il, i + 1);
                    try
                    {
                        MethodBase target = module.ResolveMethod(token);
                        calls.Add(target.DeclaringType.Name + "." + target.Name);
                    }
                    catch { }
                    i += 4;
                }
            }
        }
        Console.WriteLine("  " + m.DeclaringType.Name + "." + m.Name + " calls: " + string.Join(", ", calls));
    }

    private static int Run()
    {
        PrintMethodIL(typeof(EnchantmentModel).GetProperty("Title").GetGetMethod());
        PrintMethodIL(typeof(EnchantmentModel).GetProperty("Description").GetGetMethod());
        return 0;
    }
}
