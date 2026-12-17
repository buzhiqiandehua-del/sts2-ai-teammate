// Directive #5.177 Task 2 - Act 2 (Hive / 巢穴) full combat semantics.
//
// Ground truth (all from sts2.dll, read-only reflection - probes src/probe_5_177a..h.cs):
//
//   MegaCrit.Sts2.Core.Models.Acts.Hive.GenerateAllEncounters()  -> exactly 20 EncounterModel
//   EncounterModel.AllPossibleMonsters                           -> exactly 26 distinct MonsterModel
//     BowlbugsNormal        : BowlbugEgg, BowlbugSilk, BowlbugNectar, BowlbugRock
//     BowlbugsWeak          : BowlbugEgg, BowlbugNectar, BowlbugRock
//     ChompersNormal        : Chomper                     (HP 60-64)
//     DecimillipedeElite    : DecimillipedeSegmentFront/Middle/Back (40-46 each, ReattachPower)
//     EntomancerElite       : Entomancer                  (145)
//     ExoskeletonsNormal    : Exoskeleton                 (24-28)
//     ExoskeletonsWeak      : Exoskeleton
//     HunterKillerNormal    : HunterKiller                (121)
//     KaiserCrabBoss        : Crusher (209), Rocket (199)  <- the two arms, NOT a body named KaiserCrab
//     InfestedPrismsElite   : InfestedPrism               (161, VitalSparkPower)
//     KnowledgeDemonBoss    : KnowledgeDemon              (379)
//     LouseProgenitorNormal : LouseProgenitor             (134-136, CurlUpPower)
//     MytesNormal           : Myte                        (61-67, InfestedPower)
//     OvicopterNormal       : Ovicopter (124-130), ToughEgg (14-18, HatchPower)
//     SlumberingBeetleNormal: BowlbugRock, SlumberingBeetle (86, SlumberPower), BowlbugSilk
//     SpinyToadNormal       : SpinyToad                   (116-119)
//     TheInsatiableBoss     : TheInsatiable               (321)
//     TheObscuraNormal      : TheObscura (123), Parafright (21, IllusionPower+MinionPower)
//     ThievingHopperWeak    : ThievingHopper              (79, FlutterPower+SwipePower+EscapeArtistPower)
//     TunnelerWeak          : Tunneler                    (87, BurrowedPower)
//
//   Power hook surface verified from the power types' own IL (probe_5_177g):
//     HardToKillPower.ModifyDamageCap            -> per-instance cap = Amount (no stack strip)
//     FlutterPower.ModifyDamageMultiplicative    -> *Amount/100 (50), AfterDamageReceived -1 per
//                                                   unblocked hit, then StunnedMove() at 0
//     BurrowedPower.ShouldClearBlock             -> false (block persists across turns);
//                                                   AfterBlockBroken -> stun
//     CurlUpPower.AfterDamageReceived            -> first powered hit grants Amount block
//     ImbalancedPower.AfterDamageGiven           -> fully-blocked attack => stun
//     TenderPower.AfterCardPlayed                -> -1 Str / -1 Dex per card, reset at side end
//     PersonalHivePower.AfterDamageReceived      -> Amount Dazed per unblocked hit into owner
//     VitalSparkPower.BeforeCombatStart/...      -> Skills get Tainted affliction
//     SurroundedPower.ModifyDamageMultiplicative -> 1.5 while facing away from a BackAttack arm
//     IllusionPower / MinionPower                -> Parafright revives while TheObscura lives
//     ReattachPower.ShouldOwnerDeathTriggerFatal -> false until ALL segments die
//     HatchPower.AfterSideTurnEnd                -> egg countdown
//     SlumberPower.AfterDamageReceived           -> wakes after N HP loss
//
// This file is Godot-free: everything in HiveMechanics is pure math (unit-testable offline) and
// the live helpers only read Creature/Power/Sim state through reflection-safe accessors.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>One Act-2 encounter: room type + the exact monster roster sts2.dll spawns.</summary>
    public sealed class HiveEncounterSpec
    {
        public string Encounter;
        public string RoomType;      // Monster / Elite / Boss
        public bool IsWeak;
        public string[] Monsters;

        public HiveEncounterSpec(string encounter, string roomType, bool isWeak, string[] monsters)
        {
            Encounter = encounter;
            RoomType = roomType;
            IsWeak = isWeak;
            Monsters = monsters;
        }
    }

    /// <summary>One Act-2 monster: verified HP band + the mechanics that must be simulated.</summary>
    public sealed class HiveMonsterSpec
    {
        public string Name;
        public int MinHp;
        public int MaxHp;
        public string[] Powers;      // powers applied on spawn / by its own moves
        public string[] Tags;        // mechanic families used by the scorer

        public HiveMonsterSpec(string name, int minHp, int maxHp, string[] powers, string[] tags)
        {
            Name = name;
            MinHp = minHp;
            MaxHp = maxHp;
            Powers = powers ?? new string[0];
            Tags = tags ?? new string[0];
        }

        public bool HasTag(string tag)
        {
            if (Tags == null || tag == null) return false;
            for (int i = 0; i < Tags.Length; i++)
                if (string.Equals(Tags[i], tag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    /// <summary>Result of the reflection audit against sts2.dll (26/26 must match).</summary>
    public sealed class HiveAuditResult
    {
        public int LiveEncounterCount;
        public int LiveMonsterCount;
        public readonly List<string> Unclassified = new List<string>();
        public readonly List<string> Missing = new List<string>();
        public readonly List<string> EncounterMismatch = new List<string>();
        public string Error = "";

        public bool Ok
        {
            get
            {
                return string.IsNullOrEmpty(Error) && LiveEncounterCount == Act2HiveMonsterRegistry.EncounterCount
                    && LiveMonsterCount == Act2HiveMonsterRegistry.MonsterCount
                    && Unclassified.Count == 0 && Missing.Count == 0 && EncounterMismatch.Count == 0;
            }
        }
    }

    /// <summary>
    /// Authoritative Act-2 (Hive) registry: 20 encounters / 26 monsters / every Act-2-only power.
    /// </summary>
    public static class Act2HiveMonsterRegistry
    {
        // ---- mechanic tags (kept as strings so a spec table stays readable in the report) ----
        public const string TagHardToKill = "hard_to_kill";
        public const string TagFlutter = "flutter";
        public const string TagBurrowed = "burrowed";
        public const string TagCurlUp = "curl_up";
        public const string TagImbalanced = "imbalanced";
        public const string TagTender = "tender";
        public const string TagPersonalHive = "personal_hive";
        public const string TagVitalSpark = "vital_spark";
        public const string TagSurrounded = "surrounded";
        public const string TagIllusion = "illusion";
        public const string TagMinion = "minion";
        public const string TagReattach = "reattach";
        public const string TagHatch = "hatch";
        public const string TagSlumber = "slumber";
        public const string TagSwipe = "swipe";
        public const string TagEscapeArtist = "escape_artist";
        public const string TagThorns = "thorns";
        public const string TagInfested = "infested";
        public const string TagArtifact = "artifact";
        public const string TagPlating = "plating";

        private static readonly string[] NONE = new string[0];

        /// <summary>The 20 Hive encounters, exactly as Hive.GenerateAllEncounters() returns them.</summary>
        public static readonly HiveEncounterSpec[] Encounters = new HiveEncounterSpec[]
        {
            new HiveEncounterSpec("BowlbugsNormal", "Monster", false, new string[] { "BowlbugEgg", "BowlbugSilk", "BowlbugNectar", "BowlbugRock" }),
            new HiveEncounterSpec("BowlbugsWeak", "Monster", true, new string[] { "BowlbugEgg", "BowlbugNectar", "BowlbugRock" }),
            new HiveEncounterSpec("ChompersNormal", "Monster", false, new string[] { "Chomper" }),
            new HiveEncounterSpec("DecimillipedeElite", "Elite", false, new string[] { "DecimillipedeSegmentFront", "DecimillipedeSegmentMiddle", "DecimillipedeSegmentBack" }),
            new HiveEncounterSpec("EntomancerElite", "Elite", false, new string[] { "Entomancer" }),
            new HiveEncounterSpec("ExoskeletonsNormal", "Monster", false, new string[] { "Exoskeleton" }),
            new HiveEncounterSpec("ExoskeletonsWeak", "Monster", true, new string[] { "Exoskeleton" }),
            new HiveEncounterSpec("HunterKillerNormal", "Monster", false, new string[] { "HunterKiller" }),
            new HiveEncounterSpec("KaiserCrabBoss", "Boss", false, new string[] { "Crusher", "Rocket" }),
            new HiveEncounterSpec("InfestedPrismsElite", "Elite", false, new string[] { "InfestedPrism" }),
            new HiveEncounterSpec("KnowledgeDemonBoss", "Boss", false, new string[] { "KnowledgeDemon" }),
            new HiveEncounterSpec("LouseProgenitorNormal", "Monster", false, new string[] { "LouseProgenitor" }),
            new HiveEncounterSpec("MytesNormal", "Monster", false, new string[] { "Myte" }),
            new HiveEncounterSpec("OvicopterNormal", "Monster", false, new string[] { "Ovicopter", "ToughEgg" }),
            new HiveEncounterSpec("SlumberingBeetleNormal", "Monster", false, new string[] { "BowlbugRock", "SlumberingBeetle", "BowlbugSilk" }),
            new HiveEncounterSpec("SpinyToadNormal", "Monster", false, new string[] { "SpinyToad" }),
            new HiveEncounterSpec("TheInsatiableBoss", "Boss", false, new string[] { "TheInsatiable" }),
            new HiveEncounterSpec("TheObscuraNormal", "Monster", false, new string[] { "TheObscura", "Parafright" }),
            new HiveEncounterSpec("ThievingHopperWeak", "Monster", true, new string[] { "ThievingHopper" }),
            new HiveEncounterSpec("TunnelerWeak", "Monster", true, new string[] { "Tunneler" }),
        };

        /// <summary>The 26 distinct MonsterModel in Hive (HP bands read from the monster ctors).</summary>
        public static readonly HiveMonsterSpec[] Monsters = new HiveMonsterSpec[]
        {
            new HiveMonsterSpec("BowlbugEgg", 21, 22, NONE, new string[] { } ),
            new HiveMonsterSpec("BowlbugNectar", 35, 38, NONE, new string[] { TagImbalanced }),
            new HiveMonsterSpec("BowlbugRock", 45, 48, NONE, new string[] { TagImbalanced }),
            new HiveMonsterSpec("BowlbugSilk", 40, 43, NONE, new string[] { TagImbalanced }),
            new HiveMonsterSpec("Chomper", 60, 64, new string[] { "ArtifactPower" }, new string[] { TagArtifact }),
            new HiveMonsterSpec("Crusher", 209, 209, new string[] { "SurroundedPower", "BackAttackLeftPower", "BackAttackRightPower", "CrabRagePower" }, new string[] { TagSurrounded }),
            new HiveMonsterSpec("Rocket", 199, 199, new string[] { "SurroundedPower", "BackAttackLeftPower", "BackAttackRightPower", "CrabRagePower" }, new string[] { TagSurrounded }),
            new HiveMonsterSpec("DecimillipedeSegmentFront", 40, 46, new string[] { "ReattachPower" }, new string[] { TagReattach }),
            new HiveMonsterSpec("DecimillipedeSegmentMiddle", 40, 46, new string[] { "ReattachPower" }, new string[] { TagReattach }),
            new HiveMonsterSpec("DecimillipedeSegmentBack", 40, 46, new string[] { "ReattachPower" }, new string[] { TagReattach }),
            new HiveMonsterSpec("Entomancer", 145, 145, new string[] { "PersonalHivePower" }, new string[] { TagPersonalHive, "summoner" }),
            new HiveMonsterSpec("Exoskeleton", 24, 28, new string[] { "HardToKillPower" }, new string[] { TagHardToKill }),
            new HiveMonsterSpec("HunterKiller", 121, 121, new string[] { "TenderPower" }, new string[] { TagTender }),
            new HiveMonsterSpec("InfestedPrism", 161, 161, new string[] { "VitalSparkPower" }, new string[] { TagVitalSpark }),
            new HiveMonsterSpec("KnowledgeDemon", 379, 379, NONE, new string[] { } ),
            new HiveMonsterSpec("LouseProgenitor", 134, 136, new string[] { "CurlUpPower" }, new string[] { TagCurlUp }),
            new HiveMonsterSpec("Myte", 61, 67, new string[] { "InfestedPower" }, new string[] { TagInfested }),
            new HiveMonsterSpec("Ovicopter", 124, 130, new string[] { "MinionPower" }, new string[] { TagMinion, TagHatch }),
            new HiveMonsterSpec("Parafright", 21, 21, new string[] { "IllusionPower", "MinionPower" }, new string[] { TagIllusion, TagMinion }),
            new HiveMonsterSpec("SlumberingBeetle", 86, 86, new string[] { "SlumberPower" }, new string[] { TagSlumber }),
            new HiveMonsterSpec("SpinyToad", 116, 119, new string[] { "ThornsPower", "TemporaryThornsPower" }, new string[] { TagThorns }),
            new HiveMonsterSpec("TheInsatiable", 321, 321, NONE, new string[] { } ),
            new HiveMonsterSpec("TheObscura", 123, 123, NONE, new string[] { } ),
            new HiveMonsterSpec("ThievingHopper", 79, 79, new string[] { "FlutterPower", "SwipePower", "EscapeArtistPower" }, new string[] { TagFlutter, TagSwipe, TagEscapeArtist }),
            new HiveMonsterSpec("ToughEgg", 14, 18, new string[] { "HatchPower" }, new string[] { TagHatch }),
            new HiveMonsterSpec("Tunneler", 87, 87, new string[] { "BurrowedPower" }, new string[] { TagBurrowed }),
        };

        /// <summary>Every Act-2-specific power the simulation must price (verified to exist in sts2.dll).</summary>
        public static readonly string[] HivePowers = new string[]
        {
            "HardToKillPower", "FlutterPower", "BurrowedPower", "CurlUpPower", "ImbalancedPower",
            "TenderPower", "PersonalHivePower", "VitalSparkPower", "SurroundedPower",
            "BackAttackLeftPower", "BackAttackRightPower", "IllusionPower", "MinionPower",
            "ReattachPower", "HatchPower", "SlumberPower", "SwipePower", "EscapeArtistPower",
            "TaintedPower", "InfestedPower", "CrabRagePower", "ThornsPower", "TemporaryThornsPower",
            "ArtifactPower", "PlatingPower"
        };

        public static int EncounterCount { get { return Encounters.Length; } }
        public static int MonsterCount { get { return Monsters.Length; } }

        private static Dictionary<string, HiveMonsterSpec> _byName;

        public static bool TryGetMonster(string name, out HiveMonsterSpec spec)
        {
            spec = null;
            if (string.IsNullOrEmpty(name)) return false;
            if (_byName == null)
            {
                Dictionary<string, HiveMonsterSpec> map = new Dictionary<string, HiveMonsterSpec>(StringComparer.Ordinal);
                for (int i = 0; i < Monsters.Length; i++) map[Monsters[i].Name] = Monsters[i];
                _byName = map;
            }
            return _byName.TryGetValue(name, out spec);
        }

        /// <summary>CLR type name of the monster behind a Creature ("" when not a monster).</summary>
        public static string MonsterTypeName(Creature c)
        {
            try
            {
                if (c == null || c.Monster == null) return "";
                return c.Monster.GetType().Name;
            }
            catch { return ""; }
        }

        public static bool IsHiveMonster(Creature c)
        {
            HiveMonsterSpec spec;
            return TryGetMonster(MonsterTypeName(c), out spec);
        }

        public static HiveEncounterSpec FindEncounter(string name)
        {
            for (int i = 0; i < Encounters.Length; i++)
                if (string.Equals(Encounters[i].Encounter, name, StringComparison.Ordinal)) return Encounters[i];
            return null;
        }

        // =========================================================================================
        //  Reflection audit: ModelDb + Hive.GenerateAllEncounters(), zero writes.
        // =========================================================================================

        /// <summary>
        /// Enumerates the REAL 20 Hive encounters / 26 monsters from sts2.dll and reports anything
        /// missing from the registry (or stale in it). Bootstraps ModelDb only when the process has
        /// not initialised it yet (offline unit tests); a live game is already initialised and the
        /// bootstrap is skipped.
        /// </summary>
        public static HiveAuditResult Audit()
        {
            HiveAuditResult result = new HiveAuditResult();
            try
            {
                Assembly asm = typeof(EncounterModel).Assembly;
                Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
                Type hiveType = asm.GetType("MegaCrit.Sts2.Core.Models.Acts.Hive");
                if (dbType == null || hiveType == null)
                {
                    result.Error = "ModelDb/Hive type missing";
                    return result;
                }

                if (!ModelDbContains(dbType, hiveType) && !BootstrapModelDb(dbType, asm))
                {
                    result.Error = "ModelDb could not be initialised offline";
                    return result;
                }

                MethodInfo getByType = FindStaticOneArgTypeMethod(dbType, "Get");
                if (getByType == null)
                {
                    result.Error = "ModelDb.Get(Type) not found";
                    return result;
                }
                object act = getByType.Invoke(null, new object[] { hiveType });
                if (act == null)
                {
                    result.Error = "Hive act instance is null";
                    return result;
                }
                MethodInfo genEncounters = hiveType.GetMethod("GenerateAllEncounters",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                IEnumerable encs = genEncounters != null ? genEncounters.Invoke(act, null) as IEnumerable : null;
                if (encs == null)
                {
                    result.Error = "GenerateAllEncounters returned null";
                    return result;
                }

                HashSet<string> liveMonsters = new HashSet<string>(StringComparer.Ordinal);
                HashSet<string> liveEncounters = new HashSet<string>(StringComparer.Ordinal);
                foreach (object e in encs)
                {
                    if (e == null) continue;
                    Type et = e.GetType();
                    liveEncounters.Add(et.Name);
                    result.LiveEncounterCount++;
                    HiveEncounterSpec spec = FindEncounter(et.Name);
                    if (spec == null)
                    {
                        result.EncounterMismatch.Add(et.Name + " (encounter not in registry)");
                    }
                    IEnumerable ms = null;
                    try
                    {
                        PropertyInfo ap = et.GetProperty("AllPossibleMonsters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ap != null) ms = ap.GetValue(e, null) as IEnumerable;
                    }
                    catch { }
                    if (ms == null) continue;
                    foreach (object mo in ms)
                    {
                        if (mo == null) continue;
                        string mn = mo.GetType().Name;
                        if (!liveMonsters.Add(mn)) continue;
                        result.LiveMonsterCount++;
                        HiveMonsterSpec msp;
                        if (!TryGetMonster(mn, out msp)) result.Unclassified.Add(mn);
                    }
                }
                for (int i = 0; i < Monsters.Length; i++)
                    if (!liveMonsters.Contains(Monsters[i].Name)) result.Missing.Add(Monsters[i].Name);
                for (int i = 0; i < Encounters.Length; i++)
                    if (!liveEncounters.Contains(Encounters[i].Encounter))
                        result.EncounterMismatch.Add(Encounters[i].Encounter + " (registry entry not generated)");
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                result.Error = inner.GetType().Name + ": " + inner.Message;
            }
            return result;
        }

        /// <summary>
        /// Convenience wrapper for the unit test: returns the number of unclassified live monsters and
        /// outputs both diff lists (empty arrays when the audit itself failed).
        /// </summary>
        public static int FindUnclassifiedHiveMonsters(out string[] unclassified, out string[] missing)
        {
            HiveAuditResult r = Audit();
            unclassified = r.Unclassified.ToArray();
            missing = r.Missing.ToArray();
            LastAudit = r;
            return unclassified.Length;
        }

        public static HiveAuditResult LastAudit;

        private static bool ModelDbContains(Type dbType, Type modelType)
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

        /// <summary>
        /// Offline bootstrap: ModelDb.Init(Type[]) with every concrete AbstractModel in sts2.dll.
        /// ReflectionHelper cannot run before ModManager, so the subtype list is built by hand.
        /// Never called in a live game (ModelDb.Contains(Hive) is already true there).
        /// </summary>
        private static bool BootstrapModelDb(Type dbType, Assembly asm)
        {
            try
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                if (abstractModel == null) return false;
                Type[] all;
                try { all = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { all = ex.Types; }
                List<Type> subtypes = new List<Type>();
                for (int i = 0; i < all.Length; i++)
                {
                    Type t = all[i];
                    if (t == null || t.IsAbstract) continue;
                    if (!abstractModel.IsAssignableFrom(t)) continue;
                    subtypes.Add(t);
                }
                MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init == null) return false;
                init.Invoke(null, new object[] { subtypes.ToArray() });
                return true;
            }
            catch { return false; }
        }

        private static MethodInfo FindStaticOneArgTypeMethod(Type type, string name)
        {
            try
            {
                MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo mi = methods[i];
                    if (mi.Name != name || mi.IsGenericMethod) continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Type)) return mi;
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// Pure Act-2 combat math. No Godot, no Creature - every input is a plain number, so each rule is
    /// unit-testable offline and the live scorer can share exactly the same formula.
    /// </summary>
    public static class HiveMechanics
    {
        public const double FlutterDamageFactor = 0.5;
        public const double BackAttackFactor = 1.5;
        public const double DazedScoreCost = 3.0;      // one Dazed in the draw pile is worth -3 score
        public const int ImbalancedStunDamageValue = 1; // placeholder marker (kept for tests)

        // ---------------- 2.1 HardToKillPower (Exoskeleton): per-hit cap ----------------
        /// <summary>Damage one hit really deals after `ModifyDamageCap`, i.e. min(perHit, cap).</summary>
        public static double CapPerHit(double perHit, int hardToKillCap)
        {
            if (hardToKillCap <= 0) return Math.Max(0.0, perHit);
            return Math.Min(Math.Max(0.0, perHit), (double)hardToKillCap);
        }

        /// <summary>Total damage of `hits` separate instances after the per-instance cap.</summary>
        public static double EstimateHardToKilledDamage(double perHit, int hits, int hardToKillCap)
        {
            if (hits <= 0) return 0.0;
            return CapPerHit(perHit, hardToKillCap) * hits;
        }

        /// <summary>Damage a card throws away against a cap body (used as a hard waste penalty).</summary>
        public static double HardToKillOverflow(double perHit, int hits, int hardToKillCap)
        {
            if (hardToKillCap <= 0) return 0.0;
            return Math.Max(0.0, perHit - hardToKillCap) * Math.Max(0, hits);
        }

        // ---------------- 2.2 FlutterPower (ThievingHopper) ----------------
        /// <summary>
        /// Damage of `hits` hits while `flutterRemaining` stacks are up. Every hit is halved while a
        /// stack remains and consumes one; the hit that consumes the last stack still counts as
        /// reduced (sts2 applies the multiplier first, then decrements in AfterDamageReceived).
        /// `stunned` is true when this card is the one that took the stacks to zero.
        /// </summary>
        public static double EstimateFlutterDamage(double perHit, int hits, int flutterRemaining, out int stripped, out bool stunned)
        {
            stripped = 0;
            stunned = false;
            if (hits <= 0) return 0.0;
            if (flutterRemaining <= 0) return Math.Max(0.0, perHit) * hits;
            int rem = flutterRemaining;
            double total = 0.0;
            for (int h = 0; h < hits; h++)
            {
                bool reduced = rem > 0;
                total += reduced ? Math.Max(0.0, perHit) * FlutterDamageFactor : Math.Max(0.0, perHit);
                if (reduced) { rem--; stripped++; }
            }
            stunned = rem == 0 && stripped > 0;
            return total;
        }

        /// <summary>How many cheap hits are still needed to break the flutter (0 = already broken).</summary>
        public static int FlutterHitsNeeded(int flutterRemaining)
        {
            return Math.Max(0, flutterRemaining);
        }

        // ---------------- 2.3 BurrowedPower (Tunneler) ----------------
        /// <summary>TRUE when this turn's total damage can wipe the burrowed body's whole block.</summary>
        public static bool CanBreakBurrow(double totalAvailableDamage, int block)
        {
            return block > 0 && totalAvailableDamage >= (double)block;
        }

        /// <summary>
        /// Priority multiplier for attacks into a burrowed body: breaking the block stuns it (its
        /// whole intent is cancelled), so the play is worth a large bonus; a hopeless poke is not.
        /// </summary>
        public static double BurrowPriorityFactor(double cardDamage, int block, double restOfTurnDamage)
        {
            if (block <= 0) return 1.0;
            bool breaksNow = cardDamage >= (double)block;
            bool breaksThisTurn = cardDamage + restOfTurnDamage >= (double)block;
            if (breaksNow) return 1.35;
            if (breaksThisTurn) return 1.10;
            if (cardDamage < block * 0.5) return 0.75;
            return 1.0;
        }

        // ---------------- 2.4 CurlUpPower (LouseProgenitor) ----------------
        /// <summary>Block a curl-up body gains after our first damage instance (0 when already used).</summary>
        public static int CurlUpBlock(int amount, bool alreadyTriggered)
        {
            return alreadyTriggered ? 0 : Math.Max(0, amount);
        }

        // ---------------- 2.5 ImbalancedPower (BowlbugRock) ----------------
        /// <summary>
        /// Value of fully blocking this body's telegraphed attack: it is stunned instead of swinging
        /// again next turn, so the saved damage is this turn's attack PLUS the skipped one.
        /// </summary>
        public static double ImbalancedStunValue(double telegraphedAttackDamage, double blockShortfall)
        {
            if (telegraphedAttackDamage <= 0.0) return 0.0;
            if (blockShortfall > 0.0) return 0.0;          // not a full block => no stun
            return telegraphedAttackDamage * 2.0;
        }

        // ---------------- 2.6 TenderPower (HunterKiller) ----------------
        /// <summary>Strength after playing `cardsPlayed` cards under TenderPower (-1 per card).</summary>
        public static int TenderStrengthAfter(int baseStrength, int tenderAmount, int cardsPlayed)
        {
            if (tenderAmount <= 0) return baseStrength;
            return baseStrength - tenderAmount * Math.Max(0, cardsPlayed);
        }

        /// <summary>Dexterity after playing `cardsPlayed` cards under TenderPower (-1 per card).</summary>
        public static int TenderDexterityAfter(int baseDexterity, int tenderAmount, int cardsPlayed)
        {
            if (tenderAmount <= 0) return baseDexterity;
            return baseDexterity - tenderAmount * Math.Max(0, cardsPlayed);
        }

        /// <summary>
        /// Ordering pressure on a Tender turn: big attacks / big block must be played FIRST, low-value
        /// cantrips last. Returns a score delta; positive = "play this earlier".
        /// </summary>
        public static double TenderOrderingAdjustment(double damage, double block, int cardsPlayed, bool zeroCostCantrip)
        {
            double highValue = Math.Max(damage, block);
            if (highValue >= 16.0) return 8.0;
            if (highValue >= 10.0) return 4.0;
            if (zeroCostCantrip && cardsPlayed > 0) return -10.0;
            if (highValue < 6.0 && cardsPlayed > 0) return -6.0;
            return 0.0;
        }

        // ---------------- 2.7 PersonalHivePower (Entomancer) ----------------
        /// <summary>Dazed cards shuffled into the draw pile by `hits` unblocked hits.</summary>
        public static int PersonalHiveDazed(int hits, int amount)
        {
            if (hits <= 0 || amount <= 0) return 0;
            return hits * amount;
        }

        /// <summary>
        /// Effective value of a damage card against a PersonalHive body: raw damage minus the Dazed
        /// pollution it buys. A single 18 beats 4x5 because the multi-hit pays 4 Dazed.
        /// </summary>
        public static double ScorePersonalHiveChoice(int damage, int hits, int hiveAmount)
        {
            return (double)damage - (double)PersonalHiveDazed(hits, hiveAmount) * DazedScoreCost;
        }

        // ---------------- 2.8 VitalSparkPower (InfestedPrism) ----------------
        /// <summary>Extra damage we eat for playing `skillsPlayed` Skills while Tainted by the prism.</summary>
        public static int VitalSparkTaintedDamage(int skillsPlayed, int taintedAmount, int prismHits)
        {
            if (skillsPlayed <= 0 || taintedAmount <= 0) return 0;
            return skillsPlayed * taintedAmount * Math.Max(1, prismHits);
        }

        // ---------------- 2.9 SurroundedPower + BackAttack (KaiserCrab) ----------------
        /// <summary>Incoming damage multiplier for an arm that is currently behind us (+50%).</summary>
        public static double BackAttackIncomingFactor(bool backAttacked)
        {
            return backAttacked ? BackAttackFactor : 1.0;
        }

        /// <summary>
        /// Value of turning to face the arm that is about to hit hard: the flip removes the 1.5x on
        /// that arm's telegraphed attack, so the saving is exactly half of it.
        /// </summary>
        public static double SurroundedFlipSaving(double telegraphedAttackDamage, bool currentlyBackAttacked)
        {
            if (!currentlyBackAttacked || telegraphedAttackDamage <= 0.0) return 0.0;
            return telegraphedAttackDamage * (BackAttackFactor - 1.0);
        }

        // ---------------- 2.10 IllusionPower + MinionPower (TheObscura) ----------------
        /// <summary>
        /// Focus multiplier: the reviving add is worth almost nothing while the leader lives, and the
        /// leader is worth extra. A kill this turn on the add is allowed (it skips a hit) but cheap.
        /// </summary>
        public static double IllusionFocusFactor(bool isRevivingAdd, bool leaderAlive, bool killableThisTurn)
        {
            if (!isRevivingAdd) return 1.2;
            if (!leaderAlive) return 1.0;                 // mother dead => the add stops reviving
            return killableThisTurn ? 0.85 : 0.25;
        }

        // ---------------- 2.11 ReattachPower (Decimillipede) ----------------
        /// <summary>
        /// Focus multiplier for a segment: once one brother is down the fight must be closed out
        /// before the reattach, so live segments become top priority; while all three stand, AoE and
        /// even HP spreading are fine.
        /// </summary>
        public static double ReattachFocusFactor(int aliveSegments, int deadSegments, bool isAoe)
        {
            if (aliveSegments <= 0) return 1.0;
            if (deadSegments > 0) return 1.6;
            if (isAoe) return 1.15;
            return 0.95;
        }

        // ---------------- 2.12 HatchPower (Ovicopter + ToughEgg) ----------------
        /// <summary>
        /// Egg priority: an egg that hatches next turn and dies to this card is a must-kill; a healthy
        /// egg while the mother is alive is a distraction (kill the mother instead).
        /// </summary>
        public static double HatchEggPriority(int turnsToHatch, bool killableThisCard, bool motherAlive, bool motherLethalSoon)
        {
            if (motherLethalSoon) return 0.0;
            if (turnsToHatch <= 1 && killableThisCard) return 1.5;
            if (killableThisCard && turnsToHatch <= 2) return 1.15;
            if (motherAlive) return 0.6;
            return 1.0;
        }

        // ---------------- 2.13 SlumberPower (SlumberingBeetle) ----------------
        /// <summary>
        /// TRUE when poking the sleeping beetle is a net loss: another awake body is on the board and
        /// this card would only wake the beetle without killing it.
        /// </summary>
        public static bool ShouldNotWakeSlumberingBeetle(bool otherAwakeEnemyPresent, double damage, double targetHp, bool hasUtility)
        {
            if (!otherAwakeEnemyPresent) return false;
            if (hasUtility) return false;
            return damage < targetHp;
        }

        // ---------------- 2.14 Thorns / SpinyToad ----------------
        /// <summary>HP this multi-hit card costs us in Thorns reflect (per hit instance).</summary>
        public static double ThornsSelfDamage(int hits, int thornsAmount)
        {
            if (hits <= 0 || thornsAmount <= 0) return 0.0;
            return (double)hits * thornsAmount;
        }
    }

    /// <summary>
    /// Live Act-2 wiring: reads real Creature/Power/Sim state and turns it into score deltas and
    /// search-tree state transitions. Every entry point is fail-safe (never throws).
    /// </summary>
    public static class Act2HiveSemantics
    {
        // =========================================================================================
        //  Sim-state helpers
        // =========================================================================================

        /// <summary>Flutter stacks still up on `target` inside the simulated sequence.</summary>
        public static int FlutterRemaining(Creature target, LearnedValueStore.SimCombatOverlay sim)
        {
            if (target == null) return 0;
            int live = 0;
            try { live = LearnedValueStore.GetPowerAmountExact(target, "FLUTTER_POWER", "FlutterPower"); }
            catch { return 0; }
            if (live <= 0) return 0;
            if (sim == null) return live;
            try
            {
                int tracked;
                if (sim.SimFlutterRemaining.TryGetValue(target, out tracked)) return Math.Max(0, Math.Min(live, tracked));
                int consumed;
                if (sim.SimFlutterConsumed.TryGetValue(target, out consumed)) return Math.Max(0, live - consumed);
            }
            catch { }
            return live;
        }

        /// <summary>TRUE when the simulated sequence already stunned this enemy (intent cancelled).</summary>
        public static bool IsSimStunned(Creature enemy, LearnedValueStore.SimCombatOverlay sim)
        {
            if (enemy == null || sim == null) return false;
            try { return sim.SimStunnedEnemies.Contains(enemy) || sim.SimEnemyStunned.Contains(enemy); }
            catch { return false; }
        }

        /// <summary>Incoming damage multiplier for an enemy arm that is behind the player (+50%).</summary>
        public static double GetBackAttackMultiplier(Creature enemy)
        {
            if (enemy == null) return 1.0;
            try
            {
                bool back = LearnedValueStore.HasPowerExact(enemy, "BACK_ATTACK_LEFT_POWER", "BackAttackLeftPower")
                    || LearnedValueStore.HasPowerExact(enemy, "BACK_ATTACK_RIGHT_POWER", "BackAttackRightPower");
                return HiveMechanics.BackAttackIncomingFactor(back);
            }
            catch { return 1.0; }
        }

        /// <summary>
        /// Resolves KaiserCrab Surrounded flip state for one enemy:
        /// when SimSurroundedFlipped is true, the arm that originally had BackAttackLeft/RightPower
        /// is now in front (ignoreBackAttack=true), while the other living arm is now behind us
        /// (forceBackAttack=true) if two or more enemies remain alive.
        /// </summary>
        public static void ResolveSimBackAttackFlags(
            MegaCrit.Sts2.Core.Combat.CombatState cs,
            Player actor,
            Creature enemy,
            LearnedValueStore.SimCombatOverlay sim,
            out bool ignoreBackAttack,
            out bool forceBackAttack)
        {
            ignoreBackAttack = false;
            forceBackAttack = false;
            if (sim == null || !sim.SimSurroundedFlipped || enemy == null) return;
            if (GetBackAttackMultiplier(enemy) > 1.0)
            {
                ignoreBackAttack = true;
                return;
            }
            try
            {
                bool otherHasBackPower = false;
                int aliveAfterSim = 0;
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int extra = 0;
                        if (sim.SimExtraDamage != null) sim.SimExtraDamage.TryGetValue(e, out extra);
                        int remHp = e.CurrentHp + Math.Max(0, e.Block) - extra;
                        if (remHp <= 0) continue;
                        aliveAfterSim++;
                        if (!object.ReferenceEquals(e, enemy) && GetBackAttackMultiplier(e) > 1.0)
                        {
                            otherHasBackPower = true;
                        }
                    }
                }
                bool actorSurrounded = actor != null && actor.Creature != null
                    && LearnedValueStore.HasPowerExact(actor.Creature, "SURROUNDED_POWER", "SurroundedPower");
                if (otherHasBackPower || (actorSurrounded && aliveAfterSim >= 2))
                {
                    forceBackAttack = true;
                }
            }
            catch { }
        }

        private static bool IsTenderTurn(Player actor)
        {
            try
            {
                return actor != null && actor.Creature != null
                    && LearnedValueStore.HasPowerExact(actor.Creature, "TENDER_POWER", "TenderPower");
            }
            catch { return false; }
        }

        private static int TenderAmount(Player actor)
        {
            try
            {
                return actor != null && actor.Creature != null
                    ? LearnedValueStore.GetPowerAmountExact(actor.Creature, "TENDER_POWER", "TenderPower") : 0;
            }
            catch { return 0; }
        }

        // =========================================================================================
        //  Score adjustment (called once, right before ScoreCombatCardPlay returns)
        // =========================================================================================

        /// <summary>
        /// Act-2 target/card score delta. Positive = better play, negative = worse. `hits` is the hit
        /// count of this card, `cost` its energy cost, `idUpper` its upper-cased model id.
        /// </summary>
        public static double ScorePlayAdjustment(
            MegaCrit.Sts2.Core.Combat.CombatState cs, Player actor, CardModel card, Creature target,
            LearnedValueStore.SimCombatOverlay sim, double score,
            double effDamage, double effBlock, int hits, int cost, string idUpper)
        {
            try
            {
                if (card == null || target == null) return 0.0;
                bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                if (hits <= 0) hits = 1;
                double adj = 0.0;
                double incoming = 0.0;
                try { incoming = LearnedValueStore.GetEnemyIntentIncoming(cs, target, actor); }
                catch { incoming = 0.0; }
                if (IsSimStunned(target, sim)) incoming = 0.0;

                // ---- 2.1 HardToKillPower: never pour a 30-damage nuke into a 9 cap ----
                int hardCap = SafePower(target, "HARD_TO_KILL_POWER", "HardToKillPower");
                if (hardCap > 0 && isAttack && effDamage > 0.0)
                {
                    double perHit = effDamage / Math.Max(1, hits);
                    double waste = HiveMechanics.HardToKillOverflow(perHit, hits, hardCap);
                    if (waste > 0.0) adj -= Math.Min(34.0, waste * 0.45) + 0.5 * cost;
                    else if (hits >= 2 && cost <= 1) adj += 6.0;
                    else if (hits >= 2) adj += 3.0;
                }

                // ---- 2.2 FlutterPower: break the flutter with cheap multi-hits, then burst ----
                int flutter = FlutterRemaining(target, sim);
                if (flutter > 0 && isAttack && effDamage > 0.0)
                {
                    int stripped; bool stuns;
                    double flutterDmg = HiveMechanics.EstimateFlutterDamage(effDamage / Math.Max(1, hits), hits, flutter, out stripped, out stuns);
                    if (stuns)
                    {
                        // Stun cancels this enemy's whole telegraph: worth real damage prevented.
                        adj += Math.Min(40.0, 12.0 + incoming * 0.8);
                    }
                    else if (stripped >= flutter)
                    {
                        adj += 10.0;
                    }
                    else if (cost >= 2)
                    {
                        // Half of an expensive card is wasted on the flutter pelt.
                        adj -= Math.Min(16.0, (effDamage - flutterDmg) * 0.35);
                    }
                    else if (cost == 0)
                    {
                        adj += 4.0;   // free Shiv / 0-cost poke is exactly the right tool
                    }
                }

                // ---- 2.3 BurrowedPower: break the block to stun, never waste a one-shot burst ----
                if (LearnedValueStore.HasPowerExact(target, "BURROWED_POWER", "BurrowedPower"))
                {
                    int burrowBlock = SafeBlock(target, sim);
                    if (burrowBlock > 0)
                    {
                        // "This turn's total available damage" = this card + every Affordable attack
                        // still in hand, which is exactly what EstimatePlayableAttackDamage returns.
                        double restOfTurn = 0.0;
                        try { restOfTurn = LearnedValueStore.EstimatePlayableAttackDamage(actor, target, sim); }
                        catch { restOfTurn = 0.0; }
                        restOfTurn = Math.Max(0.0, restOfTurn - effDamage);
                        bool breaks = HiveMechanics.CanBreakBurrow(effDamage, burrowBlock);
                        bool breaksThisTurn = HiveMechanics.CanBreakBurrow(effDamage + restOfTurn, burrowBlock);
                        if (breaks)
                            adj += Math.Min(32.0, 10.0 + incoming * 0.6);
                        else if (breaksThisTurn)
                            adj += 8.0;     // this card is a necessary step toward the stun
                        else if (cost >= 2 && effDamage < burrowBlock * 0.5)
                            adj -= 14.0;    // a big card that cannot even dent the shell
                        else if (isAttack && effDamage > 0.0)
                            adj += 2.0;     // cheap chip toward the break is fine
                    }
                }

                // ---- 2.5 ImbalancedPower: a full block stuns the stone bowlbug ----
                if (LearnedValueStore.HasPowerExact(target, "IMBALANCED_POWER", "ImbalancedPower") && effBlock > 0.0)
                {
                    double actorBlockNow = 0.0;
                    try
                    {
                        if (actor != null && actor.Creature != null) actorBlockNow += Math.Max(0, actor.Creature.Block);
                        if (sim != null) actorBlockNow += Math.Max(0, sim.SimActorBlock);
                    }
                    catch { }
                    double shortfall = Math.Max(0.0, incoming - (actorBlockNow + effBlock));
                    double stunValue = HiveMechanics.ImbalancedStunValue(incoming, shortfall);
                    if (stunValue > 0.0) adj += Math.Min(22.0, stunValue * 0.25);
                }

                // ---- 2.6 TenderPower: big cards first, cantrips last ----
                if (IsTenderTurn(actor))
                {
                    int plays = sim != null ? Math.Max(0, sim.SimCardsPlayedThisTurn) : 0;
                    adj += HiveMechanics.TenderOrderingAdjustment(effDamage, effBlock, plays, cost == 0);
                }

                // ---- 2.7 PersonalHivePower: Dazed pollution is a real cost ----
                int hiveAmt = SafePower(target, "PERSONAL_HIVE_POWER", "PersonalHivePower");
                if (hiveAmt > 0 && isAttack && effDamage > 0.0)
                {
                    int tgtHp = SafeHp(target);
                    bool lethal = effDamage >= tgtHp + SafeBlock(target, sim);
                    double hiveValue = HiveMechanics.ScorePersonalHiveChoice((int)Math.Round(effDamage), hits, hiveAmt);
                    if (!lethal) adj += (hiveValue - effDamage) * 1.1;
                }

                // ---- 2.8 VitalSparkPower: Skills cost HP while Tainted by the prism ----
                int vitalSpark = SafePower(target, "VITAL_SPARK_POWER", "VitalSparkPower");
                if (vitalSpark > 0 && !isAttack)
                {
                    // The prism's own Whirlwind-style multi-hit move is what cashes the Tainted tax:
                    // every Tainted Skill we play costs `amount x prismHits` extra HP that turn.
                    int prismHits = CountAttackHits(target);
                    int taintedTax = HiveMechanics.VitalSparkTaintedDamage(1, vitalSpark, prismHits);
                    adj -= Math.Min(24.0, 4.0 + taintedTax * 0.8);
                }

                // ---- 2.9 Surrounded / BackAttack: turn to face the hard-hitting arm ----
                if (LearnedValueStore.HasPowerExact(target, "BACK_ATTACK_LEFT_POWER", "BackAttackLeftPower")
                    || LearnedValueStore.HasPowerExact(target, "BACK_ATTACK_RIGHT_POWER", "BackAttackRightPower"))
                {
                    if (incoming > 0.0)
                    {
                        double flipBonus = Math.Min(30.0, incoming * 0.55);
                        // CrabRagePower: an arm that already ate its partner gives itself +99 Block, so
                        // flipping is worthless if the card would just splash into that wall.
                        int rageBlock = 0;
                        try { if (sim != null && sim.SimCrabRageBlock.TryGetValue(target, out rageBlock)) { } }
                        catch { }
                        if (rageBlock >= 50) flipBonus *= 0.35;
                        adj += flipBonus;
                    }
                }

                // ---- 2.10 Illusion / Minion: kill the mother, not the puppet ----
                if (LearnedValueStore.HasPowerExact(target, "ILLUSION_POWER", "IllusionPower"))
                {
                    bool killable = effDamage >= SafeHp(target) + SafeBlock(target, sim);
                    adj += killable ? -2.0 : -24.0;
                }
                if (string.Equals(Act2HiveMonsterRegistry.MonsterTypeName(target), "TheObscura", StringComparison.Ordinal))
                {
                    adj += 12.0;   // the leader is the real fight
                }
                if (string.Equals(Act2HiveMonsterRegistry.MonsterTypeName(target), "Parafright", StringComparison.Ordinal))
                {
                    bool killable = effDamage >= SafeHp(target) + SafeBlock(target, sim);
                    if (!killable) adj -= 26.0;
                }

                // ---- 2.11 Reattach: close out the remaining segments before they revive ----
                if (LearnedValueStore.HasPowerExact(target, "REATTACH_POWER", "ReattachPower"))
                {
                    int aliveSegs = 0, deadSegs = 0;
                    CountSegments(cs, out aliveSegs, out deadSegs);
                    double factor = HiveMechanics.ReattachFocusFactor(aliveSegs, deadSegs, IsAoeCard(card));
                    if (deadSegs > 0 && aliveSegs > 0)
                        adj += Math.Max(0.0, (factor - 1.0) * 60.0);   // ~+36: finish the fight
                    else if (aliveSegs >= 3 && IsAoeCard(card))
                        adj += 6.0;
                }

                // ---- 2.12 Hatch: an egg that hatches next turn must die now ----
                int hatchTurns = SafePower(target, "HATCH_POWER", "HatchPower");
                if (hatchTurns > 0)
                {
                    bool killable = effDamage >= SafeHp(target) + SafeBlock(target, sim);
                    double eggFactor = HiveMechanics.HatchEggPriority(hatchTurns, killable, MotherAlive(cs), false);
                    if (eggFactor >= 1.5) adj += 22.0;
                    else if (eggFactor >= 1.15) adj += 8.0;
                    else if (eggFactor <= 0.6) adj -= 10.0;
                }

                // ---- 2.13 Slumber: do not wake the beetle while the bowlbugs are awake ----
                if (LearnedValueStore.HasPowerExact(target, "SLUMBER_POWER", "SlumberPower"))
                {
                    bool otherAwake = HasOtherAwakeEnemy(cs, target);
                    bool utility = effBlock > 0.0 || !isAttack || AppliesDebuffUtility(idUpper);
                    if (HiveMechanics.ShouldNotWakeSlumberingBeetle(otherAwake, effDamage, SafeHp(target), utility))
                        adj -= 20.0;
                }

                // ---- 2.14 SpinyToad: multi-hit into thorns is self-harm ----
                int thorns = 0;
                try { thorns = LearnedValueStore.GetThornsAmount(target); } catch { }
                if (thorns > 0 && hits >= 2 && isAttack)
                {
                    double selfDmg = HiveMechanics.ThornsSelfDamage(hits, thorns);
                    adj -= Math.Min(28.0, selfDmg * 0.8);
                }

                // ---- Myte: Infested pollution -> kill it early ----
                if (SafePower(target, "INFESTED_POWER", "InfestedPower") > 0) adj += 8.0;

                return adj;
            }
            catch { return 0.0; }
        }

        // =========================================================================================
        //  Search-tree state transition (called after every simulated card play)
        // =========================================================================================

        /// <summary>
        /// Applies the Act-2 per-card reactions to the simulated overlay: TenderPower drains our
        /// Str/Dex, FlutterPower stacks tick down (stun at zero), Burrowed block breaks stun, CurlUp
        /// block lands, PersonalHive Dazed is counted, Surrounded facing may flip, Slumber may wake.
        /// </summary>
        public static void ApplyCardPlayToSim(
            LearnedValueStore.SimCombatOverlay next, Player actor, CardModel card, Creature target,
            int hits, bool allEnemies, MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            try
            {
                if (next == null || card == null) return;
                bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                if (hits <= 0) hits = 1;

                // --- TenderPower: every card played this turn costs 1 Str / 1 Dex ---
                int tender = TenderAmount(actor);
                if (tender > 0)
                {
                    next.SimTenderPlays++;
                    next.SimStrengthDelta -= tender;
                    next.SimDexterityDelta -= tender;
                }

                // --- per-enemy reactions ---
                if (allEnemies && cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                        ApplyPerEnemy(next, card, cs.Enemies[i], hits, isAttack);
                }
                else if (target != null)
                {
                    ApplyPerEnemy(next, card, target, hits, isAttack);
                }

                // --- SurroundedPower: a card aimed at the back-attack arm turns us to face it ---
                if (target != null && isAttack
                    && (LearnedValueStore.HasPowerExact(target, "BACK_ATTACK_LEFT_POWER", "BackAttackLeftPower")
                        || LearnedValueStore.HasPowerExact(target, "BACK_ATTACK_RIGHT_POWER", "BackAttackRightPower")))
                {
                    next.SimSurroundedFlipped = true;
                }
            }
            catch { }
        }

        private static void ApplyPerEnemy(LearnedValueStore.SimCombatOverlay next, CardModel card, Creature en, int hits, bool isAttack)
        {
            if (en == null || !en.IsAlive || en.CurrentHp <= 0) return;

            // FlutterPower stack bookkeeping (unblocked hits only; the existing consumed counter is
            // authoritative because it already accounts for block absorption).
            int liveFlutter = 0;
            try { liveFlutter = LearnedValueStore.GetPowerAmountExact(en, "FLUTTER_POWER", "FlutterPower"); } catch { }
            if (liveFlutter > 0)
            {
                int consumed = 0;
                try { next.SimFlutterConsumed.TryGetValue(en, out consumed); } catch { }
                int remaining = Math.Max(0, liveFlutter - consumed);
                next.SimFlutterRemaining[en] = remaining;
                if (remaining == 0 && consumed > 0)
                {
                    next.SimStunnedEnemies.Add(en);
                    next.SimEnemyStunned.Add(en);
                }
            }

            // BurrowedPower: a broken block stuns the tunneler for the rest of this turn.
            try
            {
                if (next.SimEnemyBlockBroken.Contains(en)
                    && LearnedValueStore.HasPowerExact(en, "BURROWED_POWER", "BurrowedPower"))
                {
                    next.SimBurrowedBroken.Add(en);
                    next.SimStunnedEnemies.Add(en);
                    next.SimEnemyStunned.Add(en);
                }
            }
            catch { }

            // PersonalHivePower: Dazed per unblocked hit.
            if (isAttack)
            {
                int hiveAmt = SafePower(en, "PERSONAL_HIVE_POWER", "PersonalHivePower");
                if (hiveAmt > 0)
                {
                    int prev = 0;
                    try { next.SimPersonalHiveHits.TryGetValue(en, out prev); } catch { }
                    next.SimPersonalHiveHits[en] = prev + hits;
                    next.SimHiveDazedAdded += HiveMechanics.PersonalHiveDazed(hits, hiveAmt);
                }
            }

            // SlumberPower: damage wakes the beetle.
            try
            {
                if (isAttack && LearnedValueStore.HasPowerExact(en, "SLUMBER_POWER", "SlumberPower"))
                    next.SimSlumberWoke.Add(en);
            }
            catch { }
        }

        // =========================================================================================
        //  Small reflection-safe readers / board queries
        // =========================================================================================

        private static int SafePower(Creature c, string entry, string type)
        {
            try { return LearnedValueStore.GetPowerAmountExact(c, entry, type); }
            catch { return 0; }
        }

        private static int SafeHp(Creature c)
        {
            try { return c != null ? Math.Max(0, c.CurrentHp) : 0; }
            catch { return 0; }
        }

        private static int SafeBlock(Creature c, LearnedValueStore.SimCombatOverlay sim)
        {
            try
            {
                int b = c != null ? Math.Max(0, c.Block) : 0;
                if (sim != null && c != null)
                {
                    int added;
                    if (sim.SimEnemyAddedBlock.TryGetValue(c, out added)) b += Math.Max(0, added);
                    int dealt;
                    if (sim.SimExtraDamage.TryGetValue(c, out dealt)) b = Math.Max(0, b - dealt);
                }
                return b;
            }
            catch { return 0; }
        }

        private static bool IsAoeCard(CardModel card)
        {
            try
            {
                return card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
            }
            catch { return false; }
        }

        private static bool AppliesDebuffUtility(string idUpper)
        {
            if (string.IsNullOrEmpty(idUpper)) return false;
            return idUpper.Contains("POISON") || idUpper.Contains("WEAK") || idUpper.Contains("VULNERABLE")
                || idUpper.Contains("DRAW") || idUpper.Contains("STRENGTH") || idUpper.Contains("DOOM");
        }

        private static void CountSegments(MegaCrit.Sts2.Core.Combat.CombatState cs, out int alive, out int dead)
        {
            alive = 0;
            dead = 0;
            if (cs == null || cs.Enemies == null) return;
            int present = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null) continue;
                string n = Act2HiveMonsterRegistry.MonsterTypeName(e);
                if (n.IndexOf("DecimillipedeSegment", StringComparison.Ordinal) < 0) continue;
                present++;
                if (e.IsAlive && e.CurrentHp > 0) alive++; else dead++;
            }
            // A segment that already finished its reattach cycle can be removed from the enemy list
            // entirely, so "fewer than three bodies present" also means a segment is down.
            if (present < 3) dead += 3 - present;
        }

        /// <summary>Hit count of an enemy's telegraphed attack this turn (1 when it is not attacking).</summary>
        private static int CountAttackHits(Creature enemy)
        {
            try
            {
                if (enemy == null || enemy.Monster == null || enemy.Monster.NextMove == null
                    || enemy.Monster.NextMove.Intents == null) return 1;
                int hits = 0;
                foreach (var intent in enemy.Monster.NextMove.Intents)
                {
                    var atk = intent as MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent;
                    if (atk == null) continue;
                    hits += Math.Max(1, atk.Repeats);
                }
                return Math.Max(1, hits);
            }
            catch { return 1; }
        }

        private static bool MotherAlive(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                if (string.Equals(Act2HiveMonsterRegistry.MonsterTypeName(e), "Ovicopter", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool HasOtherAwakeEnemy(MegaCrit.Sts2.Core.Combat.CombatState cs, Creature except)
        {
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || object.ReferenceEquals(e, except)) continue;
                if (!e.IsAlive || e.CurrentHp <= 0) continue;
                if (LearnedValueStore.HasPowerExact(e, "SLUMBER_POWER", "SlumberPower")) continue;
                if (LearnedValueStore.HasPowerExact(e, "ASLEEP_POWER", "AsleepPower")) continue;
                return true;
            }
            return false;
        }
    }
}
