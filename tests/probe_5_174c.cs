using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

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
    static Dictionary<short, OpCode> opcodes;

    static Type[] SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static Type T(string n) { return allTypes.FirstOrDefault(t => t.Name == n); }
    static Type TN(string ns, string n) { return allTypes.FirstOrDefault(t => t.Name == n && t.Namespace == ns); }

    static void BuildOpcodes()
    {
        opcodes = new Dictionary<short, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)f.GetValue(null);
            opcodes[op.Value] = op;
        }
    }

    static object Resolve(Module m, int token, OperandType ot)
    {
        try
        {
            switch (ot)
            {
                case OperandType.InlineString: return "\"" + m.ResolveString(token) + "\"";
                case OperandType.InlineMethod: return m.ResolveMethod(token);
                case OperandType.InlineField: return m.ResolveField(token);
                case OperandType.InlineType: return m.ResolveType(token);
                case OperandType.InlineTok: return m.ResolveMember(token);
                case OperandType.InlineSig: return "sig:" + token.ToString("x8");
            }
        }
        catch (Exception ex) { return "tok?" + ex.GetType().Name; }
        return token.ToString("x8");
    }

    static string MemberName(object o)
    {
        if (o == null) return "null";
        if (o is string) return (string)o;
        MethodBase mb = o as MethodBase;
        if (mb != null)
        {
            string sig = string.Join(",", mb.GetParameters().Select(p => p.ParameterType.Name));
            return mb.DeclaringType.Name + "::" + mb.Name + "(" + sig + ")";
        }
        FieldInfo fi = o as FieldInfo;
        if (fi != null) return fi.DeclaringType.Name + "::" + fi.Name;
        Type t = o as Type;
        if (t != null) return "T:" + t.Name;
        return o.ToString();
    }

    static void DumpMoveNext(Type declaring, string methodPrefix, string label)
    {
        foreach (var nt in declaring.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (nt.Name.IndexOf("<" + methodPrefix, StringComparison.Ordinal) != 0) continue;
            var mn = nt.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (mn != null) DumpIl(mn, label + " :: " + nt.Name + ".MoveNext");
        }
    }

    static void DumpIl(MethodBase m, string label)
    {
        Console.WriteLine("\n--- IL " + label + " :: " + (m == null ? "NULL" : m.DeclaringType.FullName + "." + m.Name));
        if (m == null) return;
        var body = m.GetMethodBody();
        if (body == null) { Console.WriteLine("  (no body)"); return; }
        byte[] il = body.GetILAsByteArray();
        Module mod = m.Module;
        int i = 0;
        while (i < il.Length)
        {
            int start = i;
            short val = il[i++];
            if (val == 0xFE) { val = (short)(0xFE00 | il[i++]); }
            OpCode op;
            if (!opcodes.TryGetValue(val, out op)) { Console.WriteLine("  ?? opcode " + val.ToString("x4")); break; }
            string operand = "";
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineI:
                    if (op == OpCodes.Ldc_I4_S) operand = ((sbyte)il[i]).ToString();
                    else operand = il[i].ToString();
                    i += 1; break;
                case OperandType.ShortInlineVar: operand = il[i].ToString(); i += 1; break;
                case OperandType.InlineVar: operand = BitConverter.ToUInt16(il, i).ToString(); i += 2; break;
                case OperandType.InlineI: operand = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                case OperandType.InlineI8: operand = BitConverter.ToInt64(il, i).ToString(); i += 8; break;
                case OperandType.ShortInlineR: operand = BitConverter.ToSingle(il, i).ToString(); i += 4; break;
                case OperandType.InlineR: operand = BitConverter.ToDouble(il, i).ToString(); i += 8; break;
                case OperandType.ShortInlineBrTarget:
                    operand = "IL_" + (i + 1 + (sbyte)il[i]).ToString("x4"); i += 1; break;
                case OperandType.InlineBrTarget:
                    operand = "IL_" + (i + 4 + BitConverter.ToInt32(il, i)).ToString("x4"); i += 4; break;
                case OperandType.InlineSwitch:
                    int n = BitConverter.ToInt32(il, i); i += 4;
                    var sb = new List<string>();
                    int baseOff = i + 4 * n;
                    for (int k = 0; k < n; k++) { sb.Add("IL_" + (baseOff + BitConverter.ToInt32(il, i)).ToString("x4")); i += 4; }
                    operand = string.Join(",", sb); break;
                case OperandType.InlineString:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                case OperandType.InlineSig:
                    int tok = BitConverter.ToInt32(il, i); i += 4;
                    operand = MemberName(Resolve(mod, tok, op.OperandType)); break;
                default: i += 4; break;
            }
            Console.WriteLine("  IL_" + start.ToString("x4") + "  " + op.Name + " " + operand);
        }
    }

    public static void Run()
    {
        asm = Assembly.LoadFrom(STS2);
        allTypes = SafeTypes(asm);
        BuildOpcodes();

        Type mend = TN("MegaCrit.Sts2.Core.Entities.RestSite", "MendRestSiteOption");
        Type evolve = TN("MegaCrit.Sts2.Core.Entities.RestSite", "EvolveRestSiteOption");
        Type heal = TN("MegaCrit.Sts2.Core.Entities.RestSite", "HealRestSiteOption");

        foreach (var t in new[] { mend, evolve, heal })
        {
            if (t == null) continue;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.Name == "OnSelect" || m.Name == "GetHealAmount" || m.Name.StartsWith("DoLocalPostSelectVfx") || m.Name.StartsWith("DoRemotePostSelectVfx"))
                    DumpIl(m, t.Name + "." + m.Name);
            }
        }

        Console.WriteLine("\n=== Static flags");
        foreach (var t in new[] { mend, evolve, heal, T("RestSiteOption") })
            if (t != null)
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    Console.WriteLine(t.Name + "::" + m.Name + " static=" + m.IsStatic + " ret=" + (m as MethodInfo).ReturnType.Name + " params=" + m.GetParameters().Length);

        Console.WriteLine("\n=== Powers");
        foreach (var nm in new[] { "ChainsOfBindingPower", "TangledPower", "GalvanicPower", "HexPower", "RingingPower", "SmoggyPower", "TaintedPower", "VitalSparkPower" })
        {
            Type t = T(nm);
            if (t == null) { Console.WriteLine(nm + " NULL"); continue; }
            Console.WriteLine("\nPOWER " + t.FullName + " base=" + t.BaseType.Name);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name);
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  FIELD " + f.FieldType.Name + " " + f.Name);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                Console.WriteLine("  METHOD " + (m as MethodInfo).ReturnType.Name + " " + m.Name + "(" + string.Join(",", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name)) + ")");
            }
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!m.IsSpecialName && (m.Name == "OnPlay" || m.Name.Contains("AfterCard") || m.Name.Contains("BeforeCard") || m.Name.Contains("ModifyCost") || m.Name.Contains("CanPlay")))
                    DumpIl(m, nm + "." + m.Name);
        }

        Console.WriteLine("\n=== CardModel play/cost surface");
        Type cm = T("CardModel");
        if (cm != null)
        {
            foreach (var p in cm.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (p.Name.IndexOf("Affliction", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("Play", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("Cost", StringComparison.OrdinalIgnoreCase) >= 0)
                    Console.WriteLine("  CM_PROP " + p.PropertyType.Name + " " + p.Name);
            foreach (var m in cm.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.Name == "CanPlay" || m.Name.Contains("Affliction") || m.Name.Contains("GetCost") || m.Name.Contains("Ethereal"))
                    Console.WriteLine("  CM_METHOD " + (m as MethodInfo).ReturnType.Name + " " + m.Name + "(" + string.Join(",", m.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name)) + ")");
        }
        Console.WriteLine("\n=== ASYNC BODIES: Mend / Evolve OnSelect");
        if (mend != null) DumpMoveNext(mend, "OnSelect", "MendRestSiteOption");
        if (evolve != null) DumpMoveNext(evolve, "OnSelect", "EvolveRestSiteOption");
        if (heal != null) DumpMoveNext(heal, "OnSelect", "HealRestSiteOption");

        Console.WriteLine("\n=== ASYNC BODIES: affliction powers");
        foreach (var nm in new[] { "TangledPower", "GalvanicPower", "VitalSparkPower", "SmoggyPower", "ChainsOfBindingPower", "RingingPower", "HexPower" })
        {
            Type t2 = T(nm);
            if (t2 == null) continue;
            foreach (var meth in t2.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!meth.IsSpecialName) DumpMoveNext(t2, meth.Name, nm);
        }

        Console.WriteLine("\n=== CardModel.CanPlay");
        if (cm != null)
            foreach (var m in cm.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.Name == "CanPlay") DumpIl(m, "CardModel.CanPlay");

        Console.WriteLine("\n=== TARGETED: cost / damage modifiers");
        DumpIl(T("TangledPower") == null ? null : T("TangledPower").GetMethod("TryModifyEnergyCostInCombat", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Tangled.TryModifyEnergyCostInCombat");
        DumpIl(T("TaintedPower") == null ? null : T("TaintedPower").GetMethod("ModifyDamageAdditive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Tainted.ModifyDamageAdditive");
        DumpIl(T("RingingPower") == null ? null : T("RingingPower").GetMethod("ShouldPlay", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Ringing.ShouldPlay");
        DumpIl(T("ChainsOfBindingPower") == null ? null : T("ChainsOfBindingPower").GetMethod("ShouldPlay", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Chains.ShouldPlay");
        DumpIl(T("HexPower") == null ? null : T("HexPower").GetMethod("TryModifyKeywordsInCombat", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Hex.TryModifyKeywordsInCombat");
        DumpIl(T("Hexed") == null ? null : T("Hexed").GetMethod("AfterCardEnteredCombat", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), "Hexed.AfterCardEnteredCombat");
        if (T("VitalSparkPower") != null) DumpMoveNext(T("VitalSparkPower"), "AfterPowerAmountChanged", "VitalSpark");
        if (T("GalvanicPower") != null) DumpMoveNext(T("GalvanicPower"), "BeforeCombatStart", "Galvanic");
        if (T("HexPower") != null) DumpMoveNext(T("HexPower"), "Afflict", "Hex");

        foreach (var nm in new[] { "CardKeyword", "ValueProp", "CostModifiers", "PlayerChoiceType" })
        {
            var en = allTypes.FirstOrDefault(x => x.IsEnum && x.Name == nm);
            if (en != null) Console.WriteLine("ENUM " + nm + " = " + string.Join(",", Enum.GetNames(en)));
        }
    }
}
