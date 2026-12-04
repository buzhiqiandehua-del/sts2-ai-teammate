using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

public static class ProbeFool
{
    private const string DataDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string p = Path.Combine(DataDir, shortName);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
        var asm = Assembly.LoadFrom(Path.Combine(DataDir, "sts2.dll"));
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var list = new List<Type>();
            foreach (var t in ex.Types) if (t != null) list.Add(t);
            types = list.ToArray();
        }

        string mode = args.Length > 0 ? args[0] : "summary";

        if (mode == "tags" || mode == "summary")
        {
            foreach (var t in types)
            {
                if (t.FullName == "MegaCrit.Sts2.Core.Entities.Cards.CardTag" && t.IsEnum)
                {
                    Console.WriteLine("=== CardTag values ===");
                    foreach (var v in Enum.GetValues(t)) Console.WriteLine("  " + Convert.ToInt32(v) + " = " + v);
                }
            }
        }

        string[] keys = {
            "Fool", "Arrow", "Melody", "Impale", "Wah", "Cho", "Ki", "Sorrow", "Joy",
            "Stretch", "AimPower", "Note", "Coda", "Quiet", "Quiver", "Uproot", "Wrest",
            "Recall", "Rhythm", "Harmonic", "Lullaby", "Motif", "ViolentChord", "SongPath",
            "LostLute", "FreeSkill", "Honing", "AllIsWell", "EpicRetrieval", "BowSmack",
            "DivineShot", "SkyShot", "RapidShot", "RainShot", "BlossomShot", "Memento"
        };

        var matched = new List<Type>();
        foreach (var t in types)
        {
            if (t == null || t.FullName == null) continue;
            foreach (var k in keys)
            {
                if (t.FullName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) { matched.Add(t); break; }
            }
        }
        matched.Sort(delegate(Type a, Type b) { return string.Compare(a.FullName, b.FullName, StringComparison.Ordinal); });

        if (mode == "summary")
        {
            Console.WriteLine("=== Matched types (" + matched.Count + ") ===");
            foreach (var t in matched) Console.WriteLine("  " + t.FullName + "   [base=" + (t.BaseType != null ? t.BaseType.Name : "-") + "]");
            return 0;
        }

        if (mode == "types")
        {
            Console.WriteLine("=== Full member dump ===");
            foreach (var t in matched) DumpType(t);
            return 0;
        }

        if (mode == "one")
        {
            string needle = args.Length > 1 ? args[1] : "";
            foreach (var t in matched)
                if (t.FullName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) DumpType(t);
            return 0;
        }

        if (mode == "find")
        {
            string needle = args.Length > 1 ? args[1] : "";
            foreach (var t in types)
            {
                if (t == null || t.FullName == null) continue;
                if (t.FullName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0
                    && t.FullName.IndexOf('<') < 0) DumpType(t);
            }
            return 0;
        }

        if (mode == "ilname")
        {
            string needle = args.Length > 1 ? args[1] : "";
            foreach (var t in types)
            {
                if (t == null || t.FullName == null || t.FullName.IndexOf('<') >= 0) continue;
                if (t.FullName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (t.BaseType == null) continue;
                string bn = t.BaseType.Name;
                if (bn != "CardModel" && bn != "PowerModel") continue;
                var ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                foreach (var m in ms)
                {
                    if (m.Name != "OnPlay" && m.Name != "OnApply" && m.Name != "Amount" && m.Name != "BuildDescription"
                        && m.Name != "ModifyDamageMultiplicative" && m.Name != "ModifyDamageAdditive" && m.Name != "CalculatedVar"
                        && m.Name != "AfterCardPlayed") continue;
                    Console.WriteLine("### " + t.FullName + "." + m.Name + "()");
                    DumpIl(m);
                }
                foreach (var nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (nt.FullName.IndexOf("OnPlay", StringComparison.OrdinalIgnoreCase) < 0
                        && nt.FullName.IndexOf("OnApply", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (var nm in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (nm.Name != "MoveNext") continue;
                        Console.WriteLine("### " + nt.FullName + ".MoveNext()");
                        DumpIl(nm);
                    }
                }
            }
            return 0;
        }

        if (mode == "il")
        {
            string needle = args.Length > 1 ? args[1] : "";
            foreach (var t in matched)
            {
                if (t.FullName.IndexOf('<') >= 0) continue;
                if (needle.Length > 0 && t.FullName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (t.BaseType == null) continue;
                string bn = t.BaseType.Name;
                if (bn != "CardModel" && bn != "PowerModel") continue;
                var ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                foreach (var m in ms)
                {
                    if (m.Name != "OnPlay" && m.Name != "OnApply" && m.Name != "Amount" && m.Name != "BuildDescription"
                        && m.Name != "ModifyDamageMultiplicative" && m.Name != "ModifyDamageAdditive" && m.Name != "CalculatedVar"
                        && m.Name != "AfterCardPlayed") continue;
                    Console.WriteLine("### " + t.FullName + "." + m.Name + "()");
                    DumpIl(m);
                }
                foreach (var nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (nt.FullName.IndexOf("OnPlay", StringComparison.OrdinalIgnoreCase) < 0
                        && nt.FullName.IndexOf("OnApply", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    foreach (var nm in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (nm.Name != "MoveNext") continue;
                        Console.WriteLine("### " + nt.FullName + ".MoveNext()");
                        DumpIl(nm);
                    }
                }
            }
            return 0;
        }

        Console.WriteLine("Unknown mode: " + mode);
        return 1;
    }

    private static void DumpType(Type t)
    {
        Console.WriteLine();
        Console.WriteLine("### " + t.FullName + "  [base=" + (t.BaseType != null ? t.BaseType.FullName : "-") + "]");
        if (t.IsEnum)
        {
            foreach (var v in Enum.GetValues(t)) Console.WriteLine("    ENUM " + Convert.ToInt32(v) + " = " + v);
            return;
        }
        try
        {
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("    F " + (f.IsStatic ? "S " : "I ") + TypeName(f.FieldType) + " " + f.Name + (f.IsLiteral ? " = " + f.GetRawConstantValue() : ""));
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("    P " + TypeName(p.PropertyType) + " " + p.Name + " {" + (p.CanRead ? "get;" : "") + (p.CanWrite ? "set;" : "") + "}");
            foreach (var ctor in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var ps = ctor.GetParameters();
                var parts = new List<string>();
                foreach (var x in ps) parts.Add(TypeName(x.ParameterType) + " " + x.Name);
                Console.WriteLine("    CTOR (" + string.Join(", ", parts.ToArray()) + ")");
            }
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                var ps = m.GetParameters();
                var parts = new List<string>();
                foreach (var x in ps) parts.Add(TypeName(x.ParameterType) + " " + x.Name);
                Console.WriteLine("    M " + TypeName(m.ReturnType) + " " + m.Name + "(" + string.Join(", ", parts.ToArray()) + ")");
            }
        }
        catch (Exception ex) { Console.WriteLine("    <members error: " + ex.Message + ">"); }
    }

    private static void DumpIl(MethodBase m)
    {
        var body = m.GetMethodBody();
        if (body == null) return;
        byte[] il = body.GetILAsByteArray();
        Module module = m.Module;
        var seen = new List<string>();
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
                        var target = module.ResolveMethod(token);
                        string s = target.DeclaringType.Name + "." + target.Name;
                        if (!seen.Contains(s)) seen.Add(s);
                    }
                    catch { }
                    i += 4;
                }
            }
            else if (op == 0x72)
            {
                if (i + 4 < il.Length)
                {
                    int token = BitConverter.ToInt32(il, i + 1);
                    try
                    {
                        string s = "STR:" + module.ResolveString(token);
                        if (!seen.Contains(s)) seen.Add(s);
                    }
                    catch { }
                    i += 4;
                }
            }
            else if (op == 0x7e || op == 0x8d || op == 0x7b)
            {
                if (i + 4 < il.Length)
                {
                    int token = BitConverter.ToInt32(il, i + 1);
                    try
                    {
                        var f = module.ResolveField(token);
                        string s = "F:" + f.DeclaringType.Name + "." + f.Name;
                        if (!seen.Contains(s)) seen.Add(s);
                    }
                    catch { }
                    i += 4;
                }
            }
        }
        Console.WriteLine("    " + string.Join(" | ", seen.ToArray()));
    }

    private static string TypeName(Type t)
    {
        if (t == null) return "?";
        if (t.IsGenericType)
        {
            string n = t.Name;
            int tick = n.IndexOf('`');
            if (tick > 0) n = n.Substring(0, tick);
            var args = new List<string>();
            foreach (var a in t.GetGenericArguments()) args.Add(TypeName(a));
            return n + "<" + string.Join(",", args.ToArray()) + ">";
        }
        return t.Name;
    }
}
