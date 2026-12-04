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

    static T[] Sorted<T>(T[] arr) where T : MemberInfo
    {
        Array.Sort(arr, delegate(T a, T b) { return string.CompareOrdinal(a.Name, b.Name); });
        return arr;
    }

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
        Console.WriteLine("CardModel = " + (cardBase != null ? cardBase.FullName : "NOT FOUND"));

        // --- CardType enum ---
        Type cardTypeEnum = asm.GetTypes().FirstOrDefault(t => t.Name == "CardType" && t.IsEnum);
        Console.WriteLine("--- CardType ---");
        foreach (object v in Enum.GetValues(cardTypeEnum))
            Console.WriteLine("  " + v + " = " + Convert.ToInt32(v));

        // --- CardKeyword enum ---
        Type kwEnum = asm.GetTypes().FirstOrDefault(t => t.Name == "CardKeyword" && t.IsEnum);
        Console.WriteLine("--- CardKeyword ---");
        foreach (object v in Enum.GetValues(kwEnum))
            Console.WriteLine("  " + v + " = " + Convert.ToInt32(v));

        // --- CardReward fields ---
        Type cardReward = asm.GetTypes().FirstOrDefault(t => t.Name == "CardReward" && t.IsClass);
        Console.WriteLine("--- CardReward ---");
        Console.WriteLine("CardReward = " + (cardReward != null ? cardReward.FullName : "NOT FOUND"));
        if (cardReward != null)
        {
            foreach (var f in Sorted(cardReward.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(f => !f.Name.Contains("<")).ToArray()))
                Console.WriteLine("  FIELD " + f.FieldType.Name + " " + f.Name);
            foreach (var p in Sorted(cardReward.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToArray()))
                Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name);
            foreach (var m in Sorted(cardReward.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName).ToArray()))
                Console.WriteLine("  METHOD " + m.ReturnType.Name + " " + m.Name + "(" + m.GetParameters().Length + ")");
        }

        // --- CardCreationResult ---
        Type ccr = asm.GetType("MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult");
        Console.WriteLine("--- CardCreationResult ---");
        Console.WriteLine("CCR = " + (ccr != null ? ccr.FullName : "NOT FOUND"));
        if (ccr != null)
        {
            foreach (var c in ccr.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Console.WriteLine("  CTOR(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name).ToArray()) + ")");
            foreach (var p in Sorted(ccr.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToArray()))
                Console.WriteLine("  PROP " + p.PropertyType.Name + " " + p.Name);
        }

        // --- Instantiate every concrete card and report Status / Curse ---
        var subs = new List<Type>();
        foreach (var t in asm.GetTypes())
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (cardBase == null || !cardBase.IsAssignableFrom(t)) continue;
            subs.Add(t);
        }
        subs.Sort(delegate(Type a, Type b) { return string.CompareOrdinal(a.Name, b.Name); });
        Console.WriteLine("TOTAL_CARD_CLASSES=" + subs.Count);

        int inst = 0, failed = 0;
        var rows = new List<string>();
        var statusRows = new List<string>();
        var curseRows = new List<string>();
        foreach (Type t in subs)
        {
            object card = null;
            try { card = Activator.CreateInstance(t, true); }
            catch
            {
                try { card = FormatterServices.GetUninitializedObject(t); } catch { }
            }
            if (card == null) { failed++; continue; }
            inst++;

            object typeVal = GetProp(card, "Type");
            object idVal = GetProp(card, "Id");
            string entry = "?";
            if (idVal != null)
            {
                object e = GetProp(idVal, "Entry");
                if (e != null) entry = e.ToString();
            }
            string typeName = typeVal != null ? typeVal.ToString() : "?";

            if (typeName == "Status" || typeName == "Curse" || typeName == "Quest")
            {
                var sb = new System.Text.StringBuilder();
                sb.Append(typeName).Append("\t").Append(t.Name).Append("\t").Append(entry);

                // keywords
                var kws = new List<string>();
                object kwObj = GetProp(card, "Keywords");
                if (kwObj is System.Collections.IEnumerable)
                {
                    foreach (object k in (System.Collections.IEnumerable)kwObj) if (k != null) kws.Add(k.ToString());
                }
                sb.Append("\tKW=").Append(string.Join("|", kws.ToArray()));

                // cost
                object cost = GetProp(card, "EnergyCost");
                string costStr = "?";
                if (cost != null)
                {
                    object canon = GetProp(cost, "Canonical");
                    object costsX = GetProp(cost, "CostsX");
                    costStr = (canon != null ? canon.ToString() : "?") + (costsX is bool && (bool)costsX ? "/X" : "");
                }
                sb.Append("\tCOST=").Append(costStr);

                // dynamic vars
                try
                {
                    object dv = GetProp(card, "DynamicVars");
                    if (dv is System.Collections.IEnumerable)
                    {
                        var parts = new List<string>();
                        foreach (object d in (System.Collections.IEnumerable)dv)
                        {
                            if (d == null) continue;
                            object key = GetProp(d, "Key") ?? GetProp(d, "Name");
                            object val = GetProp(d, "Value") ?? GetProp(d, "BaseValue");
                            parts.Add((key != null ? key.ToString() : "?") + "=" + (val != null ? val.ToString() : "?"));
                        }
                        sb.Append("\tDV=").Append(string.Join("|", parts.ToArray()));
                    }
                }
                catch { }

                try
                {
                    object cv = GetProp(card, "CanonicalVars");
                    if (cv is System.Collections.IEnumerable)
                    {
                        var parts = new List<string>();
                        foreach (object d in (System.Collections.IEnumerable)cv)
                        {
                            if (d == null) continue;
                            object key = GetProp(d, "Key") ?? GetProp(d, "Name");
                            object val = GetProp(d, "Value") ?? GetProp(d, "BaseValue");
                            parts.Add((key != null ? key.ToString() : "?") + "=" + (val != null ? val.ToString() : "?"));
                        }
                        sb.Append("\tCV=").Append(string.Join("|", parts.ToArray()));
                    }
                }
                catch { }

                // targeting
                object tgt = GetProp(card, "TargetType") ?? GetProp(card, "Target");
                if (tgt != null) sb.Append("\tTARGET=").Append(tgt.ToString());

                // rarity / pool
                object rarity = GetProp(card, "Rarity");
                if (rarity != null) sb.Append("\tRARITY=").Append(rarity.ToString());

                if (typeName == "Status") statusRows.Add(sb.ToString());
                else if (typeName == "Curse") curseRows.Add(sb.ToString());
                else rows.Add(sb.ToString());
            }
        }

        Console.WriteLine("INSTANTIATED=" + inst + " FAILED=" + failed);
        Console.WriteLine("STATUS_COUNT=" + statusRows.Count);
        Console.WriteLine("--- STATUSES ---");
        foreach (string s in statusRows) Console.WriteLine(s);
        Console.WriteLine("CURSE_COUNT=" + curseRows.Count);
        Console.WriteLine("--- CURSES ---");
        foreach (string s in curseRows) Console.WriteLine(s);
        Console.WriteLine("QUEST_COUNT=" + rows.Count);
        foreach (string s in rows) Console.WriteLine(s);
    }
}
