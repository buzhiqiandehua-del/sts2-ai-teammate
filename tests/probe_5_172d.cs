using System;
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
        string[] want = { "Serpent", "Gravity", "Strangle", "Oblivion", "Panache", "Juggernaut", "Afterimage",
            "Speedster", "Corrosive", "Monologue", "SealedThrone", "Tracking", "Accuracy", "FanOfKnives",
            "WellLaid", "Blur", "Envenom", "Noxious", "Accelerant", "Footwork", "WraithForm", "EchoForm",
            "DemonForm", "Corruption", "Barricade", "BiasedCognition", "Defragment", "CreativeAi", "FeelNoPain",
            "DarkEmbrace", "PhantomBlades", "NecroMastery", "Demesne", "Genesis", "Pyre", "Honing", "Quiver",
            "LostLute", "MonarchsGaze", "SwordSage", "Furnace", "Unmovable", "TrashToTreasure", "Buffer",
            "EternalArmor", "NeutronAegis", "MythicForm", "ReaperForm", "VoidForm", "Storm", "Thunder" };
        var types = asm.GetTypes().Where(t => t.IsClass && !t.IsAbstract).ToArray();
        Array.Sort(types, delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });
        foreach (var t in types)
        {
            if (!t.Name.EndsWith("Power")) continue;
            foreach (var w in want)
            {
                if (t.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string entry = "";
                    try { var idp = t.BaseType; } catch { }
                    Console.WriteLine("POWER\t" + t.Name + "\t" + t.FullName);
                    break;
                }
            }
        }
    }
}
