using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

// Directive #5.181 Task 1 - READ-ONLY reflection/IL probe against sts2.dll.
// No decompilation of DualRoleAdventure.dll / SpireStrategist.dll / CombatSolver.dll.
// Ground truth for: NRelicInventory.AnimateRelic, Dig/Hatch/Cook/RestSiteOption.OnSelect,
// RestSiteSynchronizer.ChooseOption, PlayerRestSite.completionTaskSource.
public static class Probe5181Rest
{
    static Dictionary<short, OpCode> _ops = new Dictionary<short, OpCode>();
    static Assembly _asm;

    static void InitOps()
    {
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var op = (OpCode)f.GetValue(null);
            _ops[op.Value] = op;
        }
    }

    static string Sig(MethodBase m)
    {
        if (m == null) return "null";
        string ret = m is MethodInfo ? ((MethodInfo)m).ReturnType.Name : "void";
        string ps = "";
        foreach (var p in m.GetParameters()) ps += (ps.Length > 0 ? ", " : "") + p.ParameterType.Name + " " + p.Name;
        return ret + " " + m.Name + "(" + ps + ")";
    }

    static void DumpType(string fullName)
    {
        Type t = _asm.GetType(fullName);
        Console.WriteLine("======== " + fullName + " => " + (t != null ? "FOUND" : "MISSING") + " ========");
        if (t == null) return;
        Console.WriteLine("-- fields --");
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  " + (f.IsStatic ? "static " : "") + f.FieldType.Name + " " + f.Name);
        Console.WriteLine("-- methods --");
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("  " + Sig(m));
        Console.WriteLine("-- nested --");
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            Console.WriteLine("  " + n.Name);
    }

    static void DumpIl(MethodBase m)
    {
        if (m == null) { Console.WriteLine("  <method null>"); return; }
        Console.WriteLine("\n---- IL " + (m.DeclaringType != null ? m.DeclaringType.FullName : "?") + "." + m.Name + " ----");
        var body = m.GetMethodBody();
        if (body == null) { Console.WriteLine("  <no body>"); return; }
        byte[] bytes = body.GetILAsByteArray();
        Module mod = m.Module;
        int i = 0;
        while (i < bytes.Length)
        {
            int off = i;
            byte b = bytes[i++];
            short val = b;
            if (b == 0xFE) val = (short)(0xFE00 | bytes[i++]);
            OpCode op;
            if (!_ops.TryGetValue(val, out op)) { Console.WriteLine("  IL_" + off.ToString("X4") + " UNKNOWN " + val.ToString("X")); continue; }
            string operand = "";
            try
            {
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineI: operand = ((sbyte)bytes[i++]).ToString(); break;
                    case OperandType.ShortInlineVar: operand = "V_" + bytes[i++]; break;
                    case OperandType.InlineVar: operand = "V_" + BitConverter.ToUInt16(bytes, i); i += 2; break;
                    case OperandType.InlineI: operand = BitConverter.ToInt32(bytes, i).ToString(); i += 4; break;
                    case OperandType.InlineI8: operand = BitConverter.ToInt64(bytes, i).ToString(); i += 8; break;
                    case OperandType.ShortInlineR: operand = BitConverter.ToSingle(bytes, i).ToString(); i += 4; break;
                    case OperandType.InlineR: operand = BitConverter.ToDouble(bytes, i).ToString(); i += 8; break;
                    case OperandType.ShortInlineBrTarget: operand = "IL_" + (i + (sbyte)bytes[i]).ToString("X4"); i += 1; break;
                    case OperandType.InlineBrTarget: operand = "IL_" + (i + BitConverter.ToInt32(bytes, i)).ToString("X4"); i += 4; break;
                    case OperandType.InlineSwitch:
                        {
                            int n = BitConverter.ToInt32(bytes, i); i += 4;
                            int baseOff = i + n * 4;
                            var tg = new List<string>();
                            for (int c = 0; c < n; c++) { tg.Add("IL_" + (baseOff + BitConverter.ToInt32(bytes, i)).ToString("X4")); i += 4; }
                            operand = "(" + string.Join(",", tg.ToArray()) + ")";
                            break;
                        }
                    case OperandType.InlineString:
                        operand = "\"" + mod.ResolveString(BitConverter.ToInt32(bytes, i)) + "\""; i += 4; break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineTok:
                    case OperandType.InlineType:
                        {
                            var mem = mod.ResolveMember(BitConverter.ToInt32(bytes, i));
                            operand = mem != null ? (mem.DeclaringType != null ? mem.DeclaringType.Name + "." : "") + mem.Name : "?";
                            i += 4;
                            break;
                        }
                    case OperandType.InlineSig: operand = "sig"; i += 4; break;
                    default: operand = "?"; break;
                }
            }
            catch (Exception ex) { operand = "ERR:" + ex.GetType().Name; }
            Console.WriteLine("  IL_" + off.ToString("X4") + ": " + op.Name + " " + operand);
        }
    }

    static void DumpMethodsNamed(string typeName, string methodName)
    {
        Type t = _asm.GetType(typeName);
        if (t == null) { Console.WriteLine("TYPE MISSING: " + typeName); return; }
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (m.Name == methodName) DumpIl(m);
    }

    public static int Main(string[] args)
    {
        InitOps();
        _asm = typeof(MegaCrit.Sts2.Core.Models.AbstractModel).Assembly;
        Console.WriteLine("ASSEMBLY=" + _asm.GetName().FullName);

        // 1) NRelicInventory + holder shape
        DumpType("MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventory");
        DumpType("MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventoryHolder");
        DumpMethodsNamed("MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventory", "AnimateRelic");
        DumpMethodsNamed("MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventory", "Refresh");
        DumpMethodsNamed("MegaCrit.Sts2.Core.Nodes.Relics.NRelicInventory", "Rebuild");

        // 2) Rest-site options
        foreach (string n in new string[] {
            "MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.DigRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.HatchRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.CookRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.LiftRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.CloneRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.KindleRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.RestoreRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.HealRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.SmithRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.MendRestSiteOption",
            "MegaCrit.Sts2.Core.Entities.RestSite.EvolveRestSiteOption"
        }) DumpType(n);

        foreach (string n in new string[] { "DigRestSiteOption", "HatchRestSiteOption", "CookRestSiteOption", "LiftRestSiteOption", "CloneRestSiteOption", "KindleRestSiteOption", "RestoreRestSiteOption" })
            DumpMethodsNamed("MegaCrit.Sts2.Core.Entities.RestSite." + n, "OnSelect");

        foreach (string n in new string[] {
            "MegaCrit.Sts2.Core.Entities.RestSite.DigRestSiteOption+<OnSelect>d__3",
            "MegaCrit.Sts2.Core.Entities.RestSite.HatchRestSiteOption+<OnSelect>d__3",
            "MegaCrit.Sts2.Core.Entities.RestSite.CookRestSiteOption+<OnSelect>d__9",
            "MegaCrit.Sts2.Core.Entities.RestSite.LiftRestSiteOption+<OnSelect>d__5",
            "MegaCrit.Sts2.Core.Entities.RestSite.CloneRestSiteOption+<OnSelect>d__5"
        })
        {
            Type t = _asm.GetType(n);
            if (t == null) Console.WriteLine("STATE MACHINE MISSING: " + n);
            else DumpIl(t.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
        }
        DumpType("MegaCrit.Sts2.Core.Nodes.Relics.NRelic");
        DumpType("MegaCrit.Sts2.Core.Models.Relics.RelicModel");

        // 3) Synchronizer / completion source
        DumpType("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer");
        DumpMethodsNamed("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "ChooseOption");
        DumpMethodsNamed("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer", "AfterAllRestSitesCompleted");
        DumpType("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+PlayerRestSite");
        foreach (string n in new string[] {
            "MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+<ChooseOption>d__31",
            "MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer+<AfterAllRestSitesCompleted>d__33"
        })
        {
            Type t = _asm.GetType(n);
            if (t == null) Console.WriteLine("STATE MACHINE MISSING: " + n);
            else { DumpType(n); DumpIl(t.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)); }
        }

        // 4) Commands used by the options
        foreach (var m in _asm.GetTypes())
        {
            if (m == null || m.FullName == null) continue;
            if (m.FullName == "MegaCrit.Sts2.Core.Commands.RelicCmd")
            {
                Console.WriteLine("======== RelicCmd methods ========");
                foreach (var mi in m.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)) Console.WriteLine("  " + Sig(mi));
            }
        }

        // 5) TaskHelper
        DumpType("MegaCrit.Sts2.Core.Helpers.TaskHelper");

        // 6) RelicCmd.Obtain IL (does it call AnimateRelic / LocalContext?)
        foreach (var m in _asm.GetTypes())
        {
            if (m == null || m.FullName != "MegaCrit.Sts2.Core.Commands.RelicCmd") continue;
            foreach (var mi in m.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
                if (mi.Name == "Obtain") DumpIl(mi);
        }
        return 0;
    }
}
