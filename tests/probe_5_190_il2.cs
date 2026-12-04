using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Models;

// Directive #5.190 - second READ-ONLY IL pass:
//   * ExtraDamageVar.FromOsty / CalculatedDamageVar.FromOsty -> what "Osty" is as a scalar
//   * Unleash / Protector / Squeeze nested lambdas -> the real damage formula
//   * PlayerCombatState.GetPet -> how the Osty pet is resolved
//   * DoomPower.GetDoomedCreatures lambda + DoomKill -> exact lethal predicate
public static class Probe5190Il2
{
    static Assembly _asm = typeof(AbstractModel).Assembly;

    static Type[] Types()
    {
        try { return _asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            return l.ToArray();
        }
    }

    static Type Find(string name)
    {
        foreach (Type t in Types()) if (t != null && (t.Name == name || t.FullName == name)) return t;
        return null;
    }

    static void DumpIL(MethodBase m, int maxLines)
    {
        Console.WriteLine("=== " + m.DeclaringType.FullName + "." + m.Name + " ===");
        MethodBody mb = null;
        try { mb = m.GetMethodBody(); } catch { }
        if (mb == null) { Console.WriteLine("  (no body)"); return; }
        byte[] il = mb.GetILAsByteArray();
        Module mod = m.Module;
        int i = 0, n = 0;
        while (i < il.Length && n < maxLines)
        {
            byte b = il[i++];
            OpCode op = OpCodes.Nop;
            if (b == 0xFE)
            {
                byte b2 = il[i++];
                foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    OpCode oc = (OpCode)f.GetValue(null);
                    if (oc.Size == 2 && (ushort)oc.Value == (ushort)((0xFE << 8) | b2)) { op = oc; break; }
                }
            }
            else
            {
                foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    OpCode oc = (OpCode)f.GetValue(null);
                    if (oc.Size == 1 && (byte)oc.Value == b) { op = oc; break; }
                }
            }
            string operandStr = "";
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: operandStr = il[i++].ToString(); break;
                case OperandType.ShortInlineR: operandStr = BitConverter.ToSingle(il, i).ToString(); i += 4; break;
                case OperandType.InlineI: operandStr = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                case OperandType.InlineI8: operandStr = BitConverter.ToInt64(il, i).ToString(); i += 8; break;
                case OperandType.InlineVar: operandStr = BitConverter.ToInt16(il, i).ToString(); i += 2; break;
                case OperandType.ShortInlineBrTarget: { sbyte sb = (sbyte)il[i++]; operandStr = "IL_" + (i + sb).ToString("X4"); break; }
                case OperandType.InlineBrTarget: { int delta = BitConverter.ToInt32(il, i); i += 4; operandStr = "IL_" + (i + delta).ToString("X4"); break; }
                case OperandType.InlineString:
                    {
                        int tokenStr = BitConverter.ToInt32(il, i); i += 4;
                        try { operandStr = "\"" + mod.ResolveString(tokenStr) + "\""; } catch { operandStr = "token:" + tokenStr; }
                        break;
                    }
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    {
                        int token = BitConverter.ToInt32(il, i); i += 4;
                        try { MemberInfo mem = mod.ResolveMember(token); operandStr = mem.DeclaringType.Name + "." + mem.Name; }
                        catch { operandStr = "token:" + token; }
                        break;
                    }
                case OperandType.InlineSwitch:
                    {
                        int cnt = BitConverter.ToInt32(il, i); i += 4 + 4 * cnt;
                        operandStr = "switch(" + cnt + ")";
                        break;
                    }
                default: i += 4; break;
            }
            Console.WriteLine("  IL_" + (i).ToString("X4") + ": " + op.Name + " " + operandStr);
            n++;
        }
    }

    static void DumpNamed(string typeName, string methodName, int maxLines)
    {
        Type t = Find(typeName);
        if (t == null) { Console.WriteLine("!! type " + typeName + " missing"); return; }
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (m.Name != methodName) continue;
            DumpIL(m, maxLines);
        }
    }

    static void DumpNested(string typeName, int maxLines)
    {
        Type t = Find(typeName);
        if (t == null) { Console.WriteLine("!! type " + typeName + " missing"); return; }
        foreach (Type nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            Console.WriteLine("##### nested " + nt.FullName);
            foreach (MethodInfo m in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                DumpIL(m, maxLines);
        }
    }

    public static void Main()
    {
        DumpNamed("ExtraDamageVar", "FromOsty", 40);
        DumpNamed("CalculatedDamageVar", "FromOsty", 40);
        DumpNested("Unleash", 40);
        DumpNested("Protector", 40);
        DumpNested("Squeeze", 40);
        DumpNested("Rattle", 40);
        DumpNested("SoulStorm", 40);
        DumpNested("BoneShards", 40);
        DumpNamed("DoomPower", "IsOwnerDoomed", 40);
        DumpNamed("DoomPower", "ShouldDoomTrigger", 40);
        DumpNamed("Osty", "CheckMissingWithAnim", 40);
        DumpNamed("PlayerCombatState", "GetPet", 40);
        DumpNamed("DoomPower", "GetDoomedCreatures", 40);
        DumpNested("DoomPower", 80);

        Console.WriteLine("=== types with Osty in the name ===");
        foreach (Type t in Types())
            if (t != null && t.Name.IndexOf("Osty", StringComparison.OrdinalIgnoreCase) >= 0)
                Console.WriteLine("  " + t.FullName + " : base=" + (t.BaseType != null ? t.BaseType.Name : "-"));
    }
}
