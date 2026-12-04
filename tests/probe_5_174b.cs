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

    static string Sig(MethodBase m)
    {
        if (m == null) return "NULL";
        string ps = string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name));
        string ret = (m as MethodInfo) != null ? ((MethodInfo)m).ReturnType.Name : "void";
        return ret + " " + m.Name + "(" + ps + ")" + (m.IsStatic ? " static" : "");
    }

    static void DumpFull(Type t)
    {
        if (t == null) { Console.WriteLine("TYPE NULL"); return; }
        Console.WriteLine("TYPE\t" + t.FullName + "\tbase=" + (t.BaseType == null ? "" : t.BaseType.Name) + "\tabstract=" + t.IsAbstract);
        foreach (var c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            Console.WriteLine("  CTOR\t(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  PROP\t" + p.PropertyType.Name + "\t" + p.Name + (p.CanWrite ? " rw" : " r"));
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  FIELD\t" + f.FieldType.Name + "\t" + f.Name);
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (!m.IsSpecialName) Console.WriteLine("  METHOD\t" + Sig(m));
    }

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        allTypes = SafeTypes(asm);

        Console.WriteLine("=== PlayerChoiceResult");
        DumpFull(T("PlayerChoiceResult"));

        Console.WriteLine("\n=== RunManager");
        Type rm = T("RunManager");
        if (rm != null)
        {
            foreach (var p in rm.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                if (p.Name.Contains("Choice") || p.Name == "Instance") Console.WriteLine("  RM_PROP\t" + p.PropertyType.Name + "\t" + p.Name);
        }

        Console.WriteLine("\n=== CreatureCmd.Heal");
        Type cc = T("CreatureCmd");
        if (cc != null)
            foreach (var m in cc.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (m.Name == "Heal" || m.Name == "Damage" || m.Name == "GainMaxHp" || m.Name == "LoseMaxHp") Console.WriteLine("  CC\t" + Sig(m));

        Console.WriteLine("\n=== Hook.AfterRestSiteHeal");
        Type hook = T("Hook");
        if (hook != null)
            foreach (var m in hook.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (m.Name.Contains("RestSite")) Console.WriteLine("  HOOK\t" + Sig(m));

        Console.WriteLine("\n=== LocalContext");
        DumpFull(T("LocalContext"));

        Console.WriteLine("\n=== DynamicVar");
        Type dv = allTypes.FirstOrDefault(t => t.Name == "DynamicVar");
        if (dv != null) DumpFull(dv);
        Type dvr = allTypes.FirstOrDefault(t => t.Name == "DynamicVarSet" || t.Name == "DynamicVars");
        if (dvr != null) DumpFull(dvr);

        Console.WriteLine("\n=== Affliction powers");
        foreach (var nm in new[] { "ChainsOfBindingPower", "TangledPower", "GalvanicPower", "HexPower", "RingingPower", "SmoggyPower", "SmogPower", "TaintedPower", "VitalSparkPower", "DoomPower" })
        {
            Type t = T(nm);
            Console.WriteLine("POWER_TYPE\t" + nm + "\t" + (t == null ? "NULL" : t.FullName));
        }

        Console.WriteLine("\n=== MadScience");
        DumpFull(T("MadScience"));
        foreach (var t in allTypes)
            if (t.IsEnum && (t.Name.Contains("TinkerTime"))) Console.WriteLine("ENUM\t" + t.Name + "\t" + string.Join(",", Enum.GetNames(t)));

        Console.WriteLine("\n=== Affliction OnPlay / all mem");
        foreach (var nm in new[] { "Bound", "Entangled", "Galvanized", "Hexed", "Ringing", "Smog", "Tainted" })
        {
            Type t = allTypes.FirstOrDefault(x => x.Name == nm && x.Namespace != null && x.Namespace.Contains("Afflictions"));
            Console.WriteLine("-- " + nm);
            DumpFull(t);
        }

        Console.WriteLine("\n=== Judgement / TheTower / Stack / Clash dynamic vars runtime");
        foreach (var nm in new[] { "Judgement", "TheTower", "Stack", "Clash", "TheShot", "BrightestFlame", "TheHangedMan", "Death", "Enlightenment", "MightyShield", "MightyWeapon", "FeedingFrenzy", "GodByrd", "ByrdSwoop", "Whistle", "Wish", "Abundance" })
        {
            Type t = T(nm);
            if (t == null) continue;
            object c = null;
            try { c = Activator.CreateInstance(t, true); } catch (Exception ex) { Console.WriteLine("INST_FAIL\t" + nm + "\t" + ex.GetType().Name); continue; }
            Console.WriteLine("CARD\t" + nm + "\t" + DumpVars(c, t));
        }
    }

    static string DumpVars(object c, Type t)
    {
        var sb = new System.Text.StringBuilder();
        object dv = null;
        try { dv = t.GetProperty("DynamicVars").GetValue(c, null); } catch { }
        if (dv == null) return "dv=null";
        var en = dv as System.Collections.IEnumerable;
        if (en == null) return "dv=notenum:" + dv.GetType().Name;
        foreach (var item in en)
        {
            if (item == null) continue;
            var it = item.GetType();
            var parts = new List<string>();
            foreach (var f in it.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object v = null;
                try { v = f.GetValue(item); } catch { }
                string s = v == null ? "null" : v.ToString();
                if (s.Length > 40) s = s.Substring(0, 40);
                parts.Add(f.Name + ":" + s);
            }
            sb.Append("{" + string.Join(";", parts) + "}");
        }
        return sb.ToString();
    }
}
