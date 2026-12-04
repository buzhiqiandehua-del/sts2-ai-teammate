using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.182 - READ-ONLY probe: PotionModel catalog + RegentCardPool star costs.
public static class Probe5182Ground
{
    static Assembly _asm;

    static Type[] StsTypes()
    {
        try { return _asm.GetTypes(); }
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
        catch (Exception ex) { Console.WriteLine("  GET " + name + " ERR " + ex.GetType().Name + " " + ex.Message); }
        return null;
    }

    static bool BootstrapModelDb(Type dbType)
    {
        try
        {
            Type abstractModel = _asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
            var subtypes = new List<Type>();
            foreach (Type t in StsTypes())
            {
                if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) continue;
                if (abstractModel.IsAssignableFrom(t)) subtypes.Add(t);
            }
            MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
            if (init == null) return false;
            init.Invoke(null, new object[] { subtypes.ToArray() });
            return true;
        }
        catch (Exception ex) { Console.WriteLine("BOOTSTRAP FAIL: " + ex.GetType().Name + " " + ex.Message); return false; }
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

    public static int Main(string[] args)
    {
        _asm = typeof(AbstractModel).Assembly;
        Console.WriteLine("ASSEMBLY=" + _asm.GetName().FullName);
        Type dbType = _asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        if (dbType == null) { Console.WriteLine("ModelDb MISSING"); return 2; }
        Console.WriteLine("BOOTSTRAP=" + BootstrapModelDb(dbType));
        MethodInfo getByType = FindStaticOneArgTypeMethod(dbType, "Get");

        // ---------- ModelDb.AllPotions ----------
        object allPotions = null;
        foreach (PropertyInfo p in dbType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            if (p.Name == "AllPotions") { try { allPotions = p.GetValue(null, null); } catch (Exception ex) { Console.WriteLine("AllPotions prop err " + ex.Message); } }
        if (allPotions == null)
            foreach (FieldInfo f in dbType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (f.Name == "AllPotions") { try { allPotions = f.GetValue(null); } catch (Exception ex) { Console.WriteLine("AllPotions field err " + ex.Message); } }
        Console.WriteLine("AllPotions=" + (allPotions == null ? "NULL" : allPotions.GetType().FullName));
        // NOTE: AllPotions is a LINQ OrderBy iterator; enumerating it in the offline probe can
        // hit a runtime Unsafe version mismatch. Use ModelDb.Contains(Type) instead.
        MethodInfo containsMethod = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Func<Type, bool> inDbFn = delegate(Type t)
        {
            if (containsMethod == null) return false;
            try { object v = containsMethod.Invoke(null, new object[] { t }); return v is bool && (bool)v; }
            catch { return false; }
        };
        int live = 0;

        // ---------- all PotionModel subtypes (incl. deprecated/mock) ----------
        Type[] allTypes = StsTypes();
        Type potBase = allTypes.FirstOrDefault(t => t != null && t.Name == "PotionModel");
        Console.WriteLine("POTION_BASE=" + (potBase == null ? "NOT FOUND" : potBase.FullName));
        int typeCount = 0;
        foreach (Type t in allTypes)
        {
            if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) continue;
            if (potBase == null || !potBase.IsAssignableFrom(t)) continue;
            typeCount++;
            object pot = null;
            if (getByType != null) try { pot = getByType.Invoke(null, new object[] { t }); } catch { }
            if (pot == null) try { pot = Activator.CreateInstance(t, true); } catch { }
            string dv = "";
            try
            {
                object dvs = Get(pot, "DynamicVars");
                IDictionary dict = dvs as IDictionary;
                if (dict != null)
                {
                    var parts = new List<string>();
                    foreach (DictionaryEntry de in dict)
                    {
                        object bv = Get(de.Value, "BaseValue");
                        parts.Add(de.Key + "=" + (bv != null ? bv.ToString() : "?"));
                    }
                    dv = string.Join(",", parts.ToArray());
                }
            }
            catch (Exception ex) { dv = "ERR:" + ex.Message; }
            bool inDb = inDbFn(t);
            if (inDb) live++;
            Console.WriteLine("POT " + t.Name + " | id=" + Get(pot, "Id") + " | rarity=" + Get(pot, "Rarity")
                + " | usage=" + Get(pot, "Usage") + " | target=" + Get(pot, "TargetType")
                + " | inDb=" + inDb + " | dv=[" + dv + "]");
        }
        Console.WriteLine("POTION_TYPE_COUNT=" + typeCount + " IN_MODELDB=" + live);

        // ---------- RegentCardPool star costs ----------
        Type poolType = _asm.GetType("MegaCrit.Sts2.Core.Models.CardPools.RegentCardPool");
        Console.WriteLine("REGENT_POOL=" + (poolType == null ? "NOT FOUND" : poolType.FullName));
        if (poolType != null)
        {
            foreach (MemberInfo mi in poolType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (mi is PropertyInfo || mi is FieldInfo)
                    Console.WriteLine("  POOLMEMBER " + mi.MemberType + " " + mi.Name);
            }
            object pool = null;
            if (getByType != null) try { pool = getByType.Invoke(null, new object[] { poolType }); } catch (Exception ex) { Console.WriteLine("  pool get err " + ex.Message); }
            if (pool == null) try { pool = Activator.CreateInstance(poolType, true); } catch (Exception ex) { Console.WriteLine("  pool ctor err " + ex.Message); }
            IEnumerable cards = null;
            foreach (string mn in new string[] { "AllCards", "Cards", "AllModels", "Pool", "AllPossibleCards" })
            {
                object v = Get(pool, mn);
                if (v is IEnumerable) { cards = (IEnumerable)v; Console.WriteLine("  POOL_ENUM=" + mn); break; }
            }
            if (cards == null && pool is IEnumerable) { cards = (IEnumerable)pool; Console.WriteLine("  POOL_ENUM=self"); }
            int n = 0;
            if (cards != null)
                foreach (object c in cards)
                {
                    if (c == null) continue;
                    n++;
                    object id = Get(c, "Id");
                    Console.WriteLine("  RCARD " + c.GetType().Name + " | id=" + id
                        + " | star=" + Get(c, "CanonicalStarCost") + " | starX=" + Get(c, "HasStarCostX"));
                }
            Console.WriteLine("REGENT_POOL_COUNT=" + n);
        }

        // ---------- relic ground truth ----------
        foreach (string rn in new string[] { "LunarPastry", "DivineRight", "LunarPastryRelic", "DivineRightRelic" })
        {
            Type rt = allTypes.FirstOrDefault(t => t != null && t.Name == rn);
            Console.WriteLine("RELIC " + rn + " => " + (rt == null ? "MISSING" : rt.FullName));
        }
        return 0;
    }
}
