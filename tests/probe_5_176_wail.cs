using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;

public static class ProbeWail
{
    static Type T(string name)
    {
        foreach (var x in typeof(CardModel).Assembly.GetTypes())
            if (x.Name == name) return x;
        return null;
    }
    static string OpName(byte[] il, int i)
    {
        return "";
    }
    static void DumpIl(MethodBase m, string label)
    {
        if (m == null) { Console.WriteLine("NULL " + label); return; }
        Console.WriteLine("=== " + label + " :: " + m);
        try
        {
            byte[] il = m.GetMethodBody().GetILAsByteArray();
            Module mod = m.Module;
            // Decode opcode table via a tiny dynamic method that emits each opcode's size/operand.
            for (int i = 0; i < il.Length; )
            {
                int start = i;
                OpCode op;
                int b = il[i++];
                if (b == 0xFE) { int b2 = il[i++]; op = FindTwo((byte)b2); }
                else op = FindOne((byte)b);
                if (op.Size == 0) { Console.WriteLine("  BAD_OP " + b.ToString("x2") + " @" + start.ToString("x4")); break; }
                object operand = "";
                try
                {
                    switch (op.OperandType)
                    {
                        case OperandType.InlineNone: break;
                        case OperandType.ShortInlineI: operand = ((sbyte)il[i]).ToString(); i += 1; break;
                        case OperandType.ShortInlineVar: operand = il[i].ToString(); i += 1; break;
                        case OperandType.ShortInlineBrTarget: operand = ((sbyte)il[i]).ToString(); i += 1; break;
                        case OperandType.InlineVar: operand = BitConverter.ToUInt16(il, i).ToString(); i += 2; break;
                        case OperandType.InlineI: operand = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                        case OperandType.InlineBrTarget: operand = BitConverter.ToInt32(il, i).ToString(); i += 4; break;
                        case OperandType.InlineField:
                        case OperandType.InlineMethod:
                        case OperandType.InlineType:
                        case OperandType.InlineTok:
                        {
                            int tok = BitConverter.ToInt32(il, i); i += 4;
                            try { var mb = mod.ResolveMember(tok); operand = (mb.DeclaringType != null ? mb.DeclaringType.Name + "." : "") + mb.Name; }
                            catch { operand = "tok:" + tok.ToString("x8"); }
                            break;
                        }
                        case OperandType.InlineString:
                        {
                            int tok = BitConverter.ToInt32(il, i); i += 4;
                            try { operand = "\"" + mod.ResolveString(tok) + "\""; } catch { operand = "str?"; }
                            break;
                        }
                        case OperandType.InlineI8: operand = BitConverter.ToInt64(il, i).ToString(); i += 8; break;
                        case OperandType.InlineR: operand = BitConverter.ToDouble(il, i).ToString(); i += 8; break;
                        case OperandType.InlineSwitch:
                        {
                            int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; operand = "switch(" + n + ")"; break;
                        }
                        default: operand = "?"; break;
                    }
                }
                catch { }
                Console.WriteLine("  IL_" + start.ToString("x4") + " " + op.Name + " " + operand);
            }
        }
        catch (Exception e) { Console.WriteLine("  ERR " + e.Message); }
    }
    static Dictionary<int, OpCode> _one, _two;
    static OpCode FindOne(byte b) { if (_one == null) BuildOp(); OpCode o; return _one.TryGetValue(b, out o) ? o : default(OpCode); }
    static OpCode FindTwo(byte b) { if (_two == null) BuildOp(); OpCode o; return _two.TryGetValue(b, out o) ? o : default(OpCode); }
    static void BuildOp()
    {
        _one = new Dictionary<int, OpCode>(); _two = new Dictionary<int, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            OpCode o = (OpCode)f.GetValue(null);
            if (o.Size == 1) _one[o.Value & 0xFF] = o;
            else if (o.Size == 2) _two[o.Value & 0xFF] = o;
        }
    }

    public static void Main()
    {
        string[] cardNames = { "PiercingWail", "DarkShackles", "PhantomBlades", "InfiniteBlades" };
        foreach (var cn in cardNames)
        {
            Type t = T(cn);
            Console.WriteLine("\n===== CARD " + cn + " type=" + (t == null ? "NULL" : t.FullName));
            if (t == null) continue;
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name);
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  F " + f.FieldType.Name + " " + f.Name);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!m.IsSpecialName) Console.WriteLine("  M " + m);
            var onPlay = t.GetMethod("OnPlay", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            DumpIl(onPlay, cn + ".OnPlay");
            var onUpg = t.GetMethod("OnUpgrade", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            DumpIl(onUpg, cn + ".OnUpgrade");
        }
        // Powers
        foreach (var pn in new[] { "PiercingWailPower", "PhantomBladesPower" })
        {
            Type t = T(pn);
            Console.WriteLine("\n===== POWER " + pn + " type=" + (t == null ? "NULL" : t.FullName));
            if (t == null) continue;
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  P " + p.PropertyType.Name + " " + p.Name);
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                Console.WriteLine("  F " + f.FieldType.Name + " " + f.Name);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (!m.IsSpecialName) Console.WriteLine("  M " + m);
        }
    }
}
