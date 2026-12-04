using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

// Directive #5.180 helper: what does a Glory MonsterModel ctor need, and can we read its HP band
// without a live combat? Read-only metadata only.
public static class Probe5180Ctor
{
    public static int Main(string[] args)
    {
        Type[] all;
        try { all = typeof(AbstractModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            var l = new List<Type>();
            foreach (var t in ex.Types) if (t != null) l.Add(t);
            all = l.ToArray();
        }
        string[] names = new string[]
        {
            "Aeonglass","Axebot","CubexConstruct","DevotedSculptor","Fabricator","FlailKnight","FrogKnight",
            "GlobeHead","Guardbot","LivingShield","MagiKnight","MechaKnight","Noisebot","OwlMagistrate",
            "PunchConstruct","Queen","ScrollOfBiting","SlimedBerserker","SoulNexus","SpectralKnight",
            "Stabbot","TestSubject","TheForgotten","TheLost","TorchHeadAmalgam","TurretOperator","Zapbot"
        };
        foreach (string n in names)
        {
            Type t = null;
            for (int i = 0; i < all.Length; i++)
                if (all[i] != null && all[i].Name == n && typeof(MonsterModel).IsAssignableFrom(all[i])) { t = all[i]; break; }
            if (t == null) { Console.WriteLine(n + " | MISSING"); continue; }
            Console.WriteLine("=== " + n + " (" + t.FullName + ")");
            ConstructorInfo[] ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < ctors.Length; i++)
            {
                var ps = ctors[i].GetParameters();
                var sb = new List<string>();
                for (int j = 0; j < ps.Length; j++) sb.Add(ps[j].ParameterType.Name + " " + ps[j].Name);
                Console.WriteLine("   ctor(" + string.Join(", ", sb.ToArray()) + ")");
            }
            try
            {
                object inst = Activator.CreateInstance(t, true);
                Console.WriteLine("   CTOR OK  MinInitialHp=" + Convert.ToString(t.GetProperty("MinInitialHp", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).GetValue(inst, null))
                    + " MaxInitialHp=" + Convert.ToString(t.GetProperty("MaxInitialHp", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).GetValue(inst, null)));
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                Console.WriteLine("   CTOR FAIL " + inner.GetType().Name + ": " + inner.Message);
                try
                {
                    object raw = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
                    Console.WriteLine("   RAW MinInitialHp=" + Convert.ToString(t.GetProperty("MinInitialHp", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).GetValue(raw, null))
                        + " MaxInitialHp=" + Convert.ToString(t.GetProperty("MaxInitialHp", BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance).GetValue(raw, null)));
                }
                catch (Exception ex2) { Console.WriteLine("   RAW FAIL " + ex2.GetType().Name); }
            }
            // instance HP props
            foreach (string pn in new string[] { "MinHp", "MaxHp", "MinInitialHp", "MaxInitialHp", "Hp", "MaxHealth" })
            {
                PropertyInfo p = t.GetProperty(pn, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null) Console.WriteLine("   prop " + pn + " : " + p.PropertyType.Name);
            }
            // static / const-ish fields holding numbers
            FieldInfo[] fs = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            for (int i = 0; i < fs.Length; i++)
            {
                if (fs[i].FieldType != typeof(int)) continue;
                object v = null;
                try { v = fs[i].GetValue(null); } catch { }
                Console.WriteLine("   static int " + fs[i].Name + " = " + (v != null ? v.ToString() : "?"));
            }
            // int literals in the instance ctor IL are noisy; instead report any private int field defaults
            FieldInfo[] instFields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            for (int i = 0; i < instFields.Length; i++)
                if (instFields[i].FieldType == typeof(int)) Console.WriteLine("   field int " + instFields[i].Name);
        }
        return 0;
    }
}
