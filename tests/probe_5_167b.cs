using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public static class Probe5167b
{
    public static int Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string n = new AssemblyName(a.Name).Name + ".dll";
            foreach (string d in new string[] { @"F:\dev\AiTeammate\mod", @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" })
            {
                string p = Path.Combine(d, n);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        var ps = typeof(MegaCrit.Sts2.Core.Entities.Players.Player).GetProperty("PotionSlots");
        Console.WriteLine("PotionSlots prop=" + (ps==null?"null":ps.PropertyType.ToString() + " generic=" + ps.PropertyType.IsGenericType + " canwrite=" + ps.CanWrite));
        foreach (var f in typeof(MegaCrit.Sts2.Core.Entities.Players.Player).GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance))
            if (f.Name.ToLower().Contains("potion")) Console.WriteLine("  field " + f.Name + " : " + f.FieldType);
        var prop = typeof(CardModel).GetProperty("Keywords");
        Console.WriteLine("Keywords prop type=" + (prop == null ? "null" : prop.PropertyType.ToString()) + " canwrite=" + (prop != null && prop.CanWrite));
        foreach (var f in typeof(CardModel).GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance))
            if (f.Name.ToLower().Contains("keyword")) Console.WriteLine("  field " + f.Name + " : " + f.FieldType);

        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        Console.WriteLine("=== ColorlessCardPool.GenerateAllCards ===");
        try
        {
            var poolT = types.FirstOrDefault(t => t.Name == "ColorlessCardPool");
            var gen = poolT.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance)
                .FirstOrDefault(m => m.Name.Contains("GenerateAll"));
            object poolInst = FormatterServices.GetUninitializedObject(poolT);
            object res = gen.Invoke(poolInst, new object[0]);
            var seq = res as System.Collections.IEnumerable;
            var ids = new List<string>();
            if (seq != null) foreach (var o in seq)
            {
                var cm = o as CardModel;
                if (cm != null && cm.Id != null) ids.Add(cm.Id.Entry);
            }
            Console.WriteLine("  count=" + ids.Count);
            Console.WriteLine("  " + string.Join(",", ids.ToArray()));
        }
        catch (Exception e) { Console.WriteLine("  gen error: " + e.Message); }
        Console.WriteLine("=== Useful Ethereal / Retain cards ===");
        int shown = 0;
        foreach (var t in types)
        {
            if (t == null || !typeof(CardModel).IsAssignableFrom(t) || t.IsAbstract) continue;
            CardModel c;
            try { c = (CardModel)Activator.CreateInstance(t, true); }
            catch { continue; }
            try
            {
                var kws = c.Keywords;
                if (kws == null) continue;
                bool eth = kws.Contains(CardKeyword.Ethereal);
                bool ret = kws.Contains(CardKeyword.Retain);
                if (!eth && !ret) continue;
                if (c.Type == CardType.Curse || c.Type == CardType.Status) continue;
                Console.WriteLine("  " + t.Name + " id=" + (c.Id!=null?c.Id.Entry:"?") + " type=" + c.Type + " eth=" + eth + " ret=" + ret);
                shown++;
                if (shown > 40) break;
            }
            catch { }
        }
        return 0;
    }
}
