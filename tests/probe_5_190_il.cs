using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Models;

// Directive #5.190 - READ-ONLY IL dumper used to answer three questions about the
// NECROBINDER simulation gaps:
//   1. what `CalculationBase + ExtraDamage x N` really scales off on UNLEASH / PROTECTOR /
//      SQUEEZE / SOUL_STORM / RATTLE (the sim currently only treats `OstyDamage` as Osty-based)
//   2. how `Player.IsOstyAlive` / `Player.Osty` are computed (does Osty exist at combat start?)
//   3. what DoomPower actually kills on (current HP vs current HP + block)
// No writes, no decompiler, no other mod assemblies.
public static class Probe5190Il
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

    static void DumpTypeMethods(string name, int maxLines)
    {
        Type t = Find(name);
        if (t == null) { Console.WriteLine("!! type " + name + " missing"); return; }
        Console.WriteLine("##### " + t.FullName + " (base " + (t.BaseType != null ? t.BaseType.Name : "-") + ")");
        foreach (ConstructorInfo c in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            DumpIL(c, maxLines);
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName && !m.Name.StartsWith("get_", StringComparison.Ordinal)) continue;
            DumpIL(m, maxLines);
        }
    }

    public static void Main()
    {
        foreach (string n in new string[] { "Unleash", "Protector", "Squeeze", "SoulStorm", "Rattle", "Fetch" })
        {
            DumpTypeMethods(n, 60);
            Console.WriteLine();
        }
        foreach (string n in new string[] { "IsOstyAlive", "Osty" })
        {
            Type player = Find("Player");
            if (player == null) break;
            PropertyInfo p = player.GetProperty(n, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p == null) { Console.WriteLine("!! Player." + n + " missing"); continue; }
            Console.WriteLine("##### Player." + n + " type=" + p.PropertyType.Name);
            if (p.GetMethod != null) DumpIL(p.GetMethod, 60);
        }
        Type dp = Find("DoomPower");
        if (dp != null)
        {
            Console.WriteLine("##### DoomPower");
            foreach (MethodInfo m in dp.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                DumpIL(m, 60);
        }
    }
}
