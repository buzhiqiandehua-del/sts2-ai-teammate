using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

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
        Runner.Run();
    }
}

public class Runner
{
    const string STS2 = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.dll";

    static object GetProp(object o, string name)
    {
        if (o == null) return null;
        try
        {
            Type t = o.GetType();
            while (t != null)
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
                t = t.BaseType;
            }
        }
        catch { }
        return null;
    }

    public static void Run()
    {
        var asm = Assembly.LoadFrom(STS2);
        Type cardBase = asm.GetTypes().FirstOrDefault(t => t.Name == "CardModel" && t.IsClass);

        string[] names = new string[]
        {
            "Beckon","Toxic","Slimed","Debris","FranticEscape","Enthralled","SporeMind",
            "Burn","Infection","Wither","Dazed","Void","Wound","Soot","Sadness",
            "Amnesia","Disintegration","MindRot","Sloth","WasteAway",
            "StrikeIronclad","DefendIronclad","FeelNoPain","HiddenDaggers","Survivor","TrueGrit",
            "BurningPact","Brand","Scavenge","TheHermit","ShadowStep","WheelOfFortune","Cinder","Thrash",
            "StormOfSteel","CalculatedGamble","FiendFire","SecondWind","Stoke","TheDevil","FlakCannon",
            "DualWield","Nightmare","Begone","Guards","Transfigure","Purity","AscendersBane"
        };

        Console.WriteLine("NAME\tTYPE\tISPLAYABLE\tCANPLAY0\tCOST\tKW");
        foreach (string n in names)
        {
            Type t = asm.GetTypes().FirstOrDefault(x => x.Name == n && x.IsClass && !x.IsAbstract);
            if (t == null) { Console.WriteLine(n + "\tNOT_FOUND"); continue; }
            object card = null;
            try { card = Activator.CreateInstance(t, true); } catch { }
            if (card == null) { Console.WriteLine(n + "\tCTOR_FAIL"); continue; }
            object type = GetProp(card, "Type");
            object isPl = GetProp(card, "IsPlayable");
            string canPlay = "n/a";
            try
            {
                MethodInfo m = cardBase.GetMethod("CanPlay", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (m != null) { object r = m.Invoke(card, null); canPlay = r != null ? r.ToString() : "null"; }
            }
            catch (Exception ex) { canPlay = "EX:" + (ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name); }
            object cost = GetProp(card, "EnergyCost");
            object canon = cost != null ? GetProp(cost, "Canonical") : null;
            var kws = new List<string>();
            object kwObj = GetProp(card, "Keywords");
            if (kwObj is System.Collections.IEnumerable)
                foreach (object k in (System.Collections.IEnumerable)kwObj) if (k != null) kws.Add(k.ToString());
            Console.WriteLine(n + "\t" + (type != null ? type.ToString() : "?") + "\t" + (isPl != null ? isPl.ToString() : "?")
                + "\t" + canPlay + "\t" + (canon != null ? canon.ToString() : "?") + "\t" + string.Join("|", kws.ToArray()));
        }

        // Tungsten Rod / Buffer relic ids
        Type relicBase = asm.GetTypes().FirstOrDefault(t => t.Name == "RelicModel" && t.IsClass);
        Console.WriteLine("--- relics matching TUNGSTEN/BUFFER ---");
        foreach (Type t in asm.GetTypes())
        {
            if (!t.IsClass || t.IsAbstract) continue;
            string ln = t.Name.ToLowerInvariant();
            if (ln.Contains("tungsten") || ln.Contains("buffer")) Console.WriteLine("  " + t.Name);
        }

        // CardPile / hand helpers
        Console.WriteLine("--- CardReward.Cards element type ---");
        Type cr = asm.GetTypes().FirstOrDefault(t => t.Name == "CardReward");
        PropertyInfo cardsProp = cr.GetProperty("Cards", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Console.WriteLine("Cards -> " + cardsProp.PropertyType.FullName);
        FieldInfo fCards = cr.GetField("_cards", BindingFlags.NonPublic | BindingFlags.Instance);
        Console.WriteLine("_cards -> " + (fCards != null ? fCards.FieldType.FullName : "NONE"));
    }
}
