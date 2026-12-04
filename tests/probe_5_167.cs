using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public static class Probe5167
{
    public static int Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[] { @"F:\dev\AiTeammate\mod", @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64" };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };

        Console.WriteLine("=== CardKeyword enum ===");
        foreach (var v in Enum.GetValues(typeof(CardKeyword)))
            Console.WriteLine("  " + v + " = " + Convert.ToInt32(v));

        Console.WriteLine("=== ColorlessCardPool type ===");
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        var pool = types.FirstOrDefault(t => t.Name == "ColorlessCardPool");
        Console.WriteLine("  pool: " + (pool == null ? "NOT FOUND" : pool.FullName));
        if (pool != null)
        {
            var m = pool.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                .FirstOrDefault(x => x.Name.Contains("GenerateAll") || x.Name.Contains("AllCards"));
            Console.WriteLine("  gen method: " + (m == null ? "NOT FOUND" : m.Name));
        }

        string[] names = new string[] {
            "Production", "SeeingRed", "Bloodletting", "Turbo", "Concentrate",
            "TheGambit", "PanicButton", "DarkShackles", "Prolong", "Restlessness", "Impatience",
            "Purity", "Scrawl", "Alchemize", "Anointed", "SecretTechnique", "SecretWeapon", "BeatDown",
            "Catastrophe", "TheBomb", "Mimic", "Intercept", "ThinkingAhead",
            "MindBlast", "GoldAxe", "Rend", "MyShinies", "GangUp", "Omnislice", "Fisticuffs",
            "Volley", "HandOfGreed", "Equilibrium", "Salvo", "Shockwave", "Fasten",
            "BelieveInYou", "Coordinate", "Knockdown", "TagTeam", "Lift", "Rally", "HuddleUp", "TheBall", "BeaconOfHope",
            "MasterOfStrategy", "Apotheosis", "Finesse", "FlashOfSteel", "Prowess", "Discovery",
            "Entropy", "Mayhem", "Calamity", "Dazed", "Clumsy", "Void", "Wound", "Burn", "PoorSleep", "Folly", "AscendersBane"
        };
        Console.WriteLine("=== Card metadata ===");
        foreach (var name in names)
        {
            Type t = types.FirstOrDefault(x => x.Name == name && typeof(CardModel).IsAssignableFrom(x));
            if (t == null) { Console.WriteLine("  " + name + " => TYPE NOT FOUND"); continue; }
            CardModel c;
            try { c = (CardModel)Activator.CreateInstance(t, true); }
            catch { c = (CardModel)FormatterServices.GetUninitializedObject(t); }
            string id = c.Id != null ? c.Id.Entry : "?";
            string kw = "";
            try { kw = c.Keywords == null ? "null" : string.Join(",", c.Keywords.Select(k => k.ToString()).ToArray()); } catch (Exception e) { kw = "ERR:" + e.Message; }
            string dv = "";
            try { dv = c.DynamicVars == null ? "null" : string.Join(",", c.DynamicVars.Keys.ToArray()); } catch { }
            int cost = -1;
            try { cost = c.EnergyCost == null ? -1 : c.EnergyCost.GetWithModifiers(CostModifiers.All); } catch { }
            Console.WriteLine("  " + name + " => id=" + id + " type=" + c.Type + " tt=" + c.TargetType + " cost=" + cost + " kw=[" + kw + "] dv={" + dv + "}");
        }
        return 0;
    }
}
