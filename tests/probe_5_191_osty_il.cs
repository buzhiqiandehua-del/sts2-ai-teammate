using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Models;

// Directive #5.191 - READ-ONLY IL probe of the Osty Summon path in sts2.dll.
// Goal: establish whether Summon adds to BOTH Osty.CurrentHp and Osty.MaxHp so the
// beam search can update SimOstyHp / SimOstyMaxHp in the same simulated turn.
public static class Probe5191OstyIl
{
    static Assembly Asm = typeof(AbstractModel).Assembly;

    static Type Find(string name)
    {
        foreach (Type t in Asm.GetTypes())
            if (t != null && (t.Name == name || t.FullName == name)) return t;
        return null;
    }

    static void Dump(MethodBase m, int max)
    {
        Console.WriteLine("=== " + (m.DeclaringType != null ? m.DeclaringType.FullName : "?") + "." + m.Name + " ===");
        MethodBody mb = null;
        try { mb = m.GetMethodBody(); } catch { }
        if (mb == null) { Console.WriteLine("  (no body)"); return; }
        byte[] il = mb.GetILAsByteArray();
        Module mod = m.Module;
        int i = 0, n = 0;
        while (i < il.Length && n < max)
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
            string arg = "";
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: arg = il[i++].ToString(); break;
                case OperandType.ShortInlineR: arg = BitConverter.ToSingle(il, i).ToString(); i += 4; break;
                case OperandType.InlineI: arg = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                case OperandType.InlineI8: arg = BitConverter.ToInt64(il, i).ToString(); i += 8; break;
                case OperandType.InlineVar: arg = BitConverter.ToInt16(il, i).ToString(); i += 2; break;
                case OperandType.ShortInlineBrTarget: { sbyte sb = (sbyte)il[i++]; arg = "IL_" + (i + sb).ToString("X4"); break; }
                case OperandType.InlineBrTarget: { int d = BitConverter.ToInt32(il, i); i += 4; arg = "IL_" + (i + d).ToString("X4"); break; }
                case OperandType.InlineString:
                    {
                        int tok = BitConverter.ToInt32(il, i); i += 4;
                        try { arg = "\"" + mod.ResolveString(tok) + "\""; } catch { arg = "token:" + tok; }
                        break;
                    }
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    {
                        int tok = BitConverter.ToInt32(il, i); i += 4;
                        try { MemberInfo mem = mod.ResolveMember(tok); arg = (mem.DeclaringType != null ? mem.DeclaringType.Name : "?") + "." + mem.Name; }
                        catch { arg = "token:" + tok; }
                        break;
                    }
                case OperandType.InlineSwitch:
                    {
                        int cnt = BitConverter.ToInt32(il, i); i += 4 + 4 * cnt; arg = "switch(" + cnt + ")"; break;
                    }
                default: i += 4; break;
            }
            Console.WriteLine("  IL_" + i.ToString("X4") + ": " + op.Name + " " + arg);
            n++;
        }
    }

    static void DumpNamed(string typeName, string methodName, int max)
    {
        Type t = Find(typeName);
        if (t == null) { Console.WriteLine("!! type " + typeName + " missing"); return; }
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (m.Name == methodName) Dump(m, max);
    }

    static void DumpTypeMethods(string typeName, int max)
    {
        Type t = Find(typeName);
        if (t == null) { Console.WriteLine("!! type " + typeName + " missing"); return; }
        Console.WriteLine("##### " + t.FullName);
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (m.Name.IndexOf("Summon", StringComparison.OrdinalIgnoreCase) < 0) continue;
            Dump(m, max);
        }
        foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (p.Name.IndexOf("Osty", StringComparison.OrdinalIgnoreCase) >= 0 || p.Name.IndexOf("Hp", StringComparison.OrdinalIgnoreCase) >= 0)
                Console.WriteLine("  prop " + p.PropertyType.Name + " " + p.Name);
    }

    static void DumpNested(string typeName, int max)
    {
        Type t = Find(typeName);
        if (t == null) { Console.WriteLine("!! type " + typeName + " missing"); return; }
        foreach (Type nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            Console.WriteLine("##### nested " + nt.FullName);
            foreach (MethodInfo m in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.Name == "MoveNext") Dump(m, max);
        }
    }

    public static void Main()
    {
        DumpTypeMethods("OstyCmd", 90);
        DumpNested("OstyCmd", 420);
        DumpNamed("CreatureCmd", "GainMaxHp", 80);
        DumpNamed("CreatureCmd", "SetMaxHp", 80);
        {
            Type ct = Find("CreatureCmd");
            foreach (Type nt in ct.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                if (nt.Name.IndexOf("GainMaxHp", StringComparison.OrdinalIgnoreCase) >= 0
                    || nt.Name.IndexOf("SetMaxHp", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Console.WriteLine("##### nested " + nt.FullName);
                    foreach (MethodInfo mm in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        if (mm.Name == "MoveNext") Dump(mm, 130);
                }
        }
        DumpTypeMethods("PlayerCombatState", 90);
        DumpTypeMethods("Osty", 90);
        DumpNested("Bodyguard", 90);
        DumpNested("Invoke", 90);
        DumpNested("ReaperForm", 90);
        Console.WriteLine("=== card OnPlay methods ===");
        foreach (string n in new string[] { "Bodyguard", "Cleanse", "Invoke", "ReaperForm" })
        {
            Type t = Find(n);
            if (t == null) { Console.WriteLine("!! " + n); continue; }
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.Name == "OnPlay" || m.Name.IndexOf("Use", StringComparison.OrdinalIgnoreCase) >= 0) Dump(m, 45);
        }
    }
}
