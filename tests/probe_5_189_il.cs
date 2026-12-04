using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Models;

// Directive #5.189 - READ-ONLY IL dumper. Locates the "bad player choice index" producer and
// dumps the threshold semantics of ASLEEP / PLOW / SHRIEK / SKITTISH / SLOW / ARTIFACT / BECKON.
public static class Probe5189Il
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
            int offset = i;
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
                        int cnt = BitConverter.ToInt32(il, i); i += 4 + 4 * cnt; operandStr = "switch[" + cnt + "]"; break;
                    }
                default: i += 4; operandStr = "?"; break;
            }
            Console.WriteLine(string.Format("  IL_{0:X4}: {1,-12} {2}", offset, op.Name, operandStr));
            n++;
        }
    }

    static MethodBase FindMoveNext(string typeName, string outer)
    {
        foreach (Type x in Types())
        {
            if (x == null || x.DeclaringType == null) continue;
            if (x.DeclaringType.Name != typeName) continue;
            if (x.Name.IndexOf("<" + outer + ">", StringComparison.Ordinal) < 0) continue;
            MethodInfo mv = x.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (mv != null) return mv;
        }
        Console.WriteLine("!! no MoveNext for " + typeName + "." + outer);
        return null;
    }

    static void DumpNamed(string typeName, string methodName)
    {
        Type t = null;
        foreach (Type x in Types()) if (x != null && (x.Name == typeName || x.FullName == typeName)) { t = x; break; }
        if (t == null) { Console.WriteLine("!! missing type " + typeName); return; }
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            if (m.Name != methodName) continue;
            DumpIL(m, 400);
        }
    }

    public static void Main()
    {
        Console.WriteLine("### scanning for 'bad player choice index' ###");
        int hits = 0;
        foreach (Type t in Types())
        {
            if (t == null) continue;
            IEnumerable<MethodBase> ms;
            try { ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
            catch { continue; }
            foreach (MethodInfo m in ms)
            {
                MethodBody mb = null;
                try { mb = m.GetMethodBody(); } catch { }
                if (mb == null) continue;
                byte[] il;
                try { il = mb.GetILAsByteArray(); } catch { continue; }
                for (int i = 0; i + 4 < il.Length; i++)
                {
                    if (il[i] != 0x72) continue;   // ldstr
                    int token = BitConverter.ToInt32(il, i + 1);
                    string s = null;
                    try { s = m.Module.ResolveString(token); } catch { }
                    if (s == null) continue;
                    if (s.IndexOf("bad player choice index", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Console.WriteLine("  HIT " + t.FullName + "." + m.Name + " :: " + s);
                        DumpIL(m, 4000);
                        hits++;
                    }
                }
            }
        }
        Console.WriteLine("### hits=" + hits + " ###");

        DumpIL(FindMoveNext("AsleepPower", "AfterDamageReceived"), 400);
        DumpIL(FindMoveNext("PlowPower", "AfterDamageReceived"), 400);
        DumpIL(FindMoveNext("ShriekPower", "AfterDamageReceived"), 400);
        DumpIL(FindMoveNext("SkittishPower", "AfterAttack"), 400);
        DumpNamed("SlowPower", "ModifyDamageMultiplicative");
        DumpNamed("ArtifactPower", "TryModifyPowerAmountReceived");
        DumpNamed("Beckon", "OnTurnEndInHand");
        DumpNamed("LagavulinMatriarch", "AfterDamageReceived");
        DumpNamed("CeremonialBeast", "PlowMove");
    }
}
