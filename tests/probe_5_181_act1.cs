using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.181 Task 2.1 - READ-ONLY Act 1 probe against sts2.dll.
// Enumerates Overgrowth (22 encounters), Underdocks (20 encounters) and the 9 non-act
// Event/Special encounters, with every monster's HP band, powers and mechanic tags.
// No decompilation: type metadata + property values only.
public static class Probe5181Act1
{
    static Assembly _asm;

    static Type[] StsTypes()
    {
        try { return typeof(AbstractModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            return l.ToArray();
        }
    }

    static object Get(object o, string name)
    {
        if (o == null) return null;
        try
        {
            PropertyInfo p = o.GetType().GetProperty(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (p != null) return p.GetValue(o, null);
            FieldInfo f = o.GetType().GetField(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (f != null) return f.GetValue(o);
        }
        catch { }
        return null;
    }

    static bool BootstrapModelDb(Type dbType, Assembly asm)
    {
        try
        {
            Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
            if (abstractModel == null) return false;
            Type[] all = StsTypes();
            List<Type> subtypes = new List<Type>();
            foreach (Type t in all)
            {
                if (t == null || t.IsAbstract) continue;
                if (!abstractModel.IsAssignableFrom(t)) continue;
                subtypes.Add(t);
            }
            MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
            if (init == null) return false;
            init.Invoke(null, new object[] { subtypes.ToArray() });
            return true;
        }
        catch (Exception ex) { Console.WriteLine("BOOTSTRAP FAIL: " + ex.GetType().Name + " " + ex.Message); return false; }
    }

    static bool ModelDbContains(Type dbType, Type modelType)
    {
        try
        {
            MethodInfo contains = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (contains == null) return false;
            object v = contains.Invoke(null, new object[] { modelType });
            return v is bool && (bool)v;
        }
        catch { return false; }
    }

    static MethodInfo FindStaticOneArgTypeMethod(Type type, string name)
    {
        foreach (MethodInfo mi in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            if (mi.Name != name || mi.IsGenericMethod) continue;
            ParameterInfo[] ps = mi.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == typeof(Type)) return mi;
        }
        return null;
    }

    static readonly string[] EVENT_ENCOUNTERS = new string[] {
        "BattlewornDummyEventV1Encounter", "BattlewornDummyEventV2Encounter", "BattlewornDummyEventV3Encounter",
        "DenseVegetationEventEncounter", "FakeMerchantEventEncounter", "MysteriousKnightEventEncounter",
        "PunchOffEventEncounter", "TheArchitectEventEncounter", "TunnelerNormal"
    };

    static void DumpEncounters(string label, IEnumerable encs, List<string> monsters)
    {
        int count = 0;
        Console.WriteLine("=== " + label + " ENCOUNTERS ===");
        foreach (object e in encs)
        {
            if (e == null) continue;
            count++;
            Type et = e.GetType();
            var roster = new List<string>();
            IEnumerable ms = Get(e, "AllPossibleMonsters") as IEnumerable;
            if (ms != null)
                foreach (object mo in ms)
                {
                    if (mo == null) continue;
                    string mn = mo.GetType().Name;
                    if (!roster.Contains(mn)) roster.Add(mn);
                    if (!monsters.Contains(mn)) monsters.Add(mn);
                }
            object roomType = Get(e, "RoomType");
            Console.WriteLine(et.Name + " | room=" + (roomType != null ? roomType.ToString() : "?")
                + " | " + string.Join(",", roster.ToArray()));
        }
        Console.WriteLine(label + "_ENCOUNTER_COUNT=" + count);
    }

    public static int Main(string[] args)
    {
        _asm = typeof(AbstractModel).Assembly;
        Console.WriteLine("ASSEMBLY=" + _asm.GetName().FullName);
        Type dbType = _asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        if (dbType == null) return 2;
        if (!ModelDbContains(dbType, typeof(AbstractModel))) Console.WriteLine("BOOTSTRAP -> " + BootstrapModelDb(dbType, _asm));
        MethodInfo getByType = FindStaticOneArgTypeMethod(dbType, "Get");
        if (getByType == null) { Console.WriteLine("ModelDb.Get(Type) missing"); return 2; }

        var monsters = new List<string>();
        foreach (string actName in new string[] {
            "MegaCrit.Sts2.Core.Models.Acts.Overgrowth", "MegaCrit.Sts2.Core.Models.Acts.Underdocks" })
        {
            Type actType = _asm.GetType(actName);
            Console.WriteLine("ACT " + actName + " => " + (actType != null ? "FOUND" : "MISSING"));
            if (actType == null) continue;
            if (!ModelDbContains(dbType, actType)) BootstrapModelDb(dbType, _asm);
            object act = getByType.Invoke(null, new object[] { actType });
            MethodInfo gen = actType.GetMethod("GenerateAllEncounters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            IEnumerable encs = gen != null && act != null ? gen.Invoke(act, null) as IEnumerable : null;
            if (encs == null) { Console.WriteLine("GenerateAllEncounters null for " + actName); continue; }
            DumpEncounters(actType.Name, encs, monsters);
        }

        // Event / Special encounters: instantiate the concrete EncounterModel types directly.
        Console.WriteLine("=== EVENT ENCOUNTERS ===");
        int eventCount = 0;
        Type[] allTypes = StsTypes();
        foreach (string en in EVENT_ENCOUNTERS)
        {
            Type et = null;
            foreach (Type t in allTypes) if (t != null && t.Name == en) { et = t; break; }
            if (et == null) { Console.WriteLine(en + " | TYPE MISSING"); continue; }
            object inst = null;
            try { inst = getByType.Invoke(null, new object[] { et }); } catch { }
            if (inst == null) try { inst = Activator.CreateInstance(et, true); } catch { }
            if (inst == null) { Console.WriteLine(en + " | INSTANCE NULL"); continue; }
            eventCount++;
            var roster = new List<string>();
            IEnumerable ms = Get(inst, "AllPossibleMonsters") as IEnumerable;
            if (ms != null)
                foreach (object mo in ms)
                {
                    if (mo == null) continue;
                    string mn = mo.GetType().Name;
                    if (!roster.Contains(mn)) roster.Add(mn);
                    if (!monsters.Contains(mn)) monsters.Add(mn);
                }
            Console.WriteLine(en + " | room=" + Convert.ToString(Get(inst, "RoomType"))
                + " | " + string.Join(",", roster.ToArray()));
        }
        Console.WriteLine("EVENT_ENCOUNTER_COUNT=" + eventCount);
        Console.WriteLine("TOTAL_MONSTER_COUNT=" + monsters.Count);
        monsters.Sort(StringComparer.Ordinal);
        Console.WriteLine("=== ACT1 + EVENT MONSTERS ===");
        foreach (string m in monsters) Console.WriteLine(m);

        Console.WriteLine("=== MONSTER HP / POWERS / TAGS ===");
        foreach (string m in monsters)
        {
            Type mt = null;
            foreach (Type t in allTypes) if (t != null && t.Name == m && typeof(MonsterModel).IsAssignableFrom(t)) { mt = t; break; }
            if (mt == null) { Console.WriteLine(m + " | not a MonsterModel"); continue; }
            object canon = null;
            try { canon = getByType.Invoke(null, new object[] { mt }); } catch { }
            if (canon == null) try { canon = Activator.CreateInstance(mt, true); } catch { }
            string minHp = "?", maxHp = "?";
            try
            {
                minHp = Convert.ToString(Get(canon, "MinHp"));
                maxHp = Convert.ToString(Get(canon, "MaxHp"));
                if (string.IsNullOrEmpty(minHp) || minHp == "?") minHp = Convert.ToString(Get(canon, "MinInitialHp"));
                if (string.IsNullOrEmpty(maxHp) || maxHp == "?") maxHp = Convert.ToString(Get(canon, "MaxInitialHp"));
            }
            catch (Exception ex) { minHp = "get-fail:" + ex.GetType().Name; }
            string powers = "";
            try
            {
                IEnumerable pe = Get(canon, "Powers") as IEnumerable;
                if (pe != null) foreach (object p in pe) powers += (powers.Length > 0 ? "," : "") + (p != null ? p.GetType().Name : p);
            }
            catch { }
            string tags = "";
            try
            {
                IEnumerable te = Get(canon, "Tags") as IEnumerable;
                if (te != null) foreach (object p in te) tags += (tags.Length > 0 ? "," : "") + Convert.ToString(p);
            }
            catch { }
            Console.WriteLine(m + " | hp=" + minHp + "-" + maxHp + " | powers=" + powers + " | tags=" + tags);
        }

        // Key tuning fields on bosses/elites.
        Console.WriteLine("=== MONSTERMODEL MEMBERS ===");
        Type mmType = _asm.GetType("MegaCrit.Sts2.Core.Models.MonsterModel");
        if (mmType != null)
        {
            foreach (PropertyInfo p in mmType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("PROP " + p.PropertyType.Name + " " + p.Name);
            foreach (FieldInfo f in mmType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Console.WriteLine("FIELD " + f.FieldType.Name + " " + f.Name);
        }

        Console.WriteLine("=== KEY MONSTER METHODS ===");
        string[] keyMoves = new string[] { "KinFollower", "KinPriest", "BygoneEffigy", "Byrdonis", "CeremonialBeast",
            "Vantom", "LagavulinMatriarch", "WaterfallGiant", "SoulFysh", "PhrogParasite", "Wriggler",
            "LivingFog", "GasBomb", "FakeMerchantMonster", "MysteriousKnight", "Architect", "BattleFriendV1",
            "CalcifiedCultist", "DampCultist", "GremlinMerc", "FatGremlin", "SneakyGremlin", "AssassinRubyRaider",
            "CrossbowRubyRaider", "TrackerRubyRaider", "AxeRubyRaider", "BruteRubyRaider", "SnappingJaxfruit",
            "SlitheringStrangler", "TerrorEel", "SkulkingColony", "PhantasmalGardener", "Tunneler", "Chomper" };
        foreach (string km in keyMoves)
        {
            Type t = null;
            foreach (Type x in allTypes) if (x != null && x.Name == km) { t = x; break; }
            if (t == null) continue;
            string methods = "";
            try
            {
                foreach (MethodInfo mi in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (methods.Length > 320) break;
                    if (mi.Name.IndexOf('<') == 0) continue;
                    methods += (methods.Length > 0 ? "," : "") + mi.Name;
                }
            }
            catch { }
            Console.WriteLine(km + " | methods=" + methods);
        }

        Console.WriteLine("=== STATIC TUNING FIELDS ===");
        string[] keyTypes = new string[] { "LagavulinMatriarch", "CeremonialBeast", "Vantom", "WaterfallGiant",
            "SoulFysh", "TheKinBoss", "ByrdonisElite", "BygoneEffigyElite", "TerrorEelElite", "SkulkingColonyElite",
            "PhantasmalGardenersElite", "FakeMerchantMonster", "MysteriousKnight", "Architect", "BattlewornDummy",
            "PhrogParasite", "LivingFog", "GasBomb", "RubyRaider", "Cultist" };
        foreach (string kt in keyTypes)
        {
            Type t = null;
            foreach (Type x in allTypes) if (x != null && x.Name.IndexOf(kt, StringComparison.OrdinalIgnoreCase) >= 0 && typeof(MonsterModel).IsAssignableFrom(x)) { t = x; break; }
            if (t == null) { Console.WriteLine(kt + " | type missing"); continue; }
            string fields = "";
            try
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (fields.Length > 300) break;
                    if (f.Name.IndexOf('<') >= 0) continue;
                    object v = f.IsStatic ? f.GetValue(null) : null;
                    fields += (fields.Length > 0 ? "," : "") + f.Name + "=" + (v != null ? Convert.ToString(v) : "?");
                }
            }
            catch { }
            Console.WriteLine(t.Name + " | fields=" + fields);
        }
        return 0;
    }
}
