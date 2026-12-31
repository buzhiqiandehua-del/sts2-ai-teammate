// Directive #5.180 Task 2 - Act 3 (Glory / \u8363\u8000) full combat semantics.
//
// Ground truth (sts2.dll, read-only reflection - tests/probe_5_180_glory.cs,
// tests/probe_5_180_ctor.cs):
//
//   MegaCrit.Sts2.Core.Models.Acts.Glory.GenerateAllEncounters()  -> exactly 18 EncounterModel
//   EncounterModel.AllPossibleMonsters                            -> exactly 27 distinct MonsterModel
//     AeonglassBoss               (Boss)    : Aeonglass                 (512, WitheringPresence+Artifact)
//     QueenBoss                   (Boss)    : Queen (400, ChainsOfBinding),
//                                             TorchHeadAmalgam (199, Minion -> Queen enrages on death)
//     TestSubjectBoss             (Boss)    : TestSubject (100, Adaptable/Enrage/PainfulStabs/Nemesis)
//     KnightsElite                (Elite)   : MagiKnight (82, Dampen), SpectralKnight (93, Hex),
//                                             FlailKnight (101)
//     MechaKnightElite            (Elite)   : MechaKnight (300, Artifact)
//     SoulNexusElite              (Elite)   : SoulNexus (234, Soulbound)
//     AxebotsNormal               (Monster) : Axebot (70, Stock)
//     ConstructMenagerieNormal    (Monster) : PunchConstruct (55, Artifact), CubexConstruct (65, Artifact)
//     DevotedSculptorWeak         (Weak)    : DevotedSculptor (162, Ritual +9 Str/turn)
//     FabricatorNormal            (Monster) : Fabricator (150) + Guardbot (16-20) + Stabbot (18-23) +
//                                             Zapbot (18-23, HighVoltage) + Noisebot (18-23)
//     FrogKnightNormal            (Monster) : FrogKnight (191, Plating 15)
//     GlobeHeadNormal             (Monster) : GlobeHead (148, Galvanic)
//     OwlMagistrateNormal         (Monster) : OwlMagistrate (231, Soar -50% incoming)
//     ScrollsOfBitingWeak/Normal  (Weak/Mon)  : ScrollOfBiting (30-37, PaperCuts)
//     SlimedBerserkerNormal       (Monster) : SlimedBerserker (261)
//     TheLostAndForgottenNormal   (Monster) : TheLost (93, PossessStrength),
//                                             TheForgotten (106, PossessSpeed)
//     TurretOperatorWeak          (Weak)    : LivingShield (55, Rampart), TurretOperator (41)
//
// Every read below is reflection-safe and fail-open: a missing power simply contributes 0, so an
// unknown future patch can never crash the decision loop. The pure maths in GloryMechanics is
// Godot-free and unit-testable offline; Act3GlorySemantics only adds the live Creature reads.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>One Act-3 encounter: room type + the exact monster roster sts2.dll spawns.</summary>
    public sealed class GloryEncounterSpec
    {
        public string Encounter;
        public string RoomType;      // Monster / Elite / Boss
        public bool IsWeak;
        public string[] Monsters;

        public GloryEncounterSpec(string encounter, string roomType, bool isWeak, string[] monsters)
        {
            Encounter = encounter;
            RoomType = roomType;
            IsWeak = isWeak;
            Monsters = monsters ?? new string[0];
        }
    }

    /// <summary>One Act-3 monster: verified HP band + the powers that drive its mechanics.</summary>
    public sealed class GloryMonsterSpec
    {
        public string Name;
        public int MinHp;
        public int MaxHp;
        public string[] Powers;
        public string[] Tags;

        public GloryMonsterSpec(string name, int minHp, int maxHp, string[] powers, string[] tags)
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

    /// <summary>Result of the reflection audit against sts2.dll (18/18 + 27/27 must match).</summary>
    public sealed class GloryAuditResult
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
                return string.IsNullOrEmpty(Error)
                    && LiveEncounterCount == Act3GloryMonsterRegistry.EncounterCount
                    && LiveMonsterCount == Act3GloryMonsterRegistry.MonsterCount
                    && Unclassified.Count == 0 && Missing.Count == 0 && EncounterMismatch.Count == 0;
            }
        }
    }

    /// <summary>
    /// Authoritative Act-3 (Glory) registry: 18 encounters / 27 monsters / every Act-3-only power.
    /// </summary>
    public static class Act3GloryMonsterRegistry
    {
        // ---- mechanic tags (strings keep the spec table readable in the report) ----
        public const string TagQueenEnrage = "queen_enrage";
        public const string TagMinion = "minion";
        public const string TagAdaptable = "adaptable";
        public const string TagNemesis = "nemesis";
        public const string TagEnrage = "enrage";
        public const string TagPainfulStabs = "painful_stabs";
        public const string TagWithering = "withering";
        public const string TagArtifact = "artifact";
        public const string TagPaperCuts = "paper_cuts";
        public const string TagRampart = "rampart";
        public const string TagSoar = "soar";
        public const string TagGalvanic = "galvanic";
        public const string TagRitual = "ritual";
        public const string TagPlating = "plating";
        public const string TagStock = "stock";
        public const string TagPossessStr = "possess_strength";
        public const string TagPossessDex = "possess_dexterity";
        public const string TagDampen = "dampen";
        public const string TagHex = "hex";
        public const string TagHighVoltage = "high_voltage";
        public const string TagChains = "chains_of_binding";
        public const string TagSoulbound = "soulbound";

        private static readonly string[] NONE = new string[0];

        /// <summary>The 18 Glory encounters, exactly as Glory.GenerateAllEncounters() returns them.</summary>
        public static readonly GloryEncounterSpec[] Encounters = new GloryEncounterSpec[]
        {
            new GloryEncounterSpec("AxebotsNormal", "Monster", false, new string[] { "Axebot" }),
            new GloryEncounterSpec("ConstructMenagerieNormal", "Monster", false, new string[] { "PunchConstruct", "CubexConstruct" }),
            new GloryEncounterSpec("DevotedSculptorWeak", "Monster", true, new string[] { "DevotedSculptor" }),
            new GloryEncounterSpec("AeonglassBoss", "Boss", false, new string[] { "Aeonglass" }),
            new GloryEncounterSpec("FabricatorNormal", "Monster", false, new string[] { "Fabricator", "Guardbot", "Noisebot", "Zapbot", "Stabbot" }),
            new GloryEncounterSpec("FrogKnightNormal", "Monster", false, new string[] { "FrogKnight" }),
            new GloryEncounterSpec("GlobeHeadNormal", "Monster", false, new string[] { "GlobeHead" }),
            new GloryEncounterSpec("KnightsElite", "Elite", false, new string[] { "FlailKnight", "SpectralKnight", "MagiKnight" }),
            new GloryEncounterSpec("MechaKnightElite", "Elite", false, new string[] { "MechaKnight" }),
            new GloryEncounterSpec("OwlMagistrateNormal", "Monster", false, new string[] { "OwlMagistrate" }),
            new GloryEncounterSpec("QueenBoss", "Boss", false, new string[] { "Queen", "TorchHeadAmalgam" }),
            new GloryEncounterSpec("ScrollsOfBitingNormal", "Monster", false, new string[] { "ScrollOfBiting" }),
            new GloryEncounterSpec("ScrollsOfBitingWeak", "Monster", true, new string[] { "ScrollOfBiting" }),
            new GloryEncounterSpec("SlimedBerserkerNormal", "Monster", false, new string[] { "SlimedBerserker" }),
            new GloryEncounterSpec("SoulNexusElite", "Elite", false, new string[] { "SoulNexus" }),
            new GloryEncounterSpec("TestSubjectBoss", "Boss", false, new string[] { "TestSubject" }),
            new GloryEncounterSpec("TheLostAndForgottenNormal", "Monster", false, new string[] { "TheLost", "TheForgotten" }),
            new GloryEncounterSpec("TurretOperatorWeak", "Monster", true, new string[] { "LivingShield", "TurretOperator" }),
        };

        /// <summary>The 27 distinct MonsterModel in Glory (HP bands read from the real model ctors).</summary>
        public static readonly GloryMonsterSpec[] Monsters = new GloryMonsterSpec[]
        {
            new GloryMonsterSpec("Aeonglass", 512, 512,
                new string[] { "WitheringPresencePower", "ArtifactPower" },
                new string[] { TagWithering, TagArtifact, "boss" }),
            new GloryMonsterSpec("Axebot", 70, 70,
                new string[] { "StockPower" },
                new string[] { TagStock }),
            new GloryMonsterSpec("CubexConstruct", 65, 65,
                new string[] { "ArtifactPower" },
                new string[] { TagArtifact }),
            new GloryMonsterSpec("DevotedSculptor", 162, 162,
                new string[] { "RitualPower" },
                new string[] { TagRitual, "dps_race" }),
            new GloryMonsterSpec("Fabricator", 150, 150,
                NONE, new string[] { "summoner", "leader" }),
            new GloryMonsterSpec("FlailKnight", 101, 101,
                NONE, new string[] { "knight" }),
            new GloryMonsterSpec("FrogKnight", 191, 191,
                new string[] { "PlatingPower" },
                new string[] { TagPlating }),
            new GloryMonsterSpec("GlobeHead", 148, 148,
                new string[] { "GalvanicPower" },
                new string[] { TagGalvanic }),
            new GloryMonsterSpec("Guardbot", 16, 20,
                NONE, new string[] { TagMinion }),
            new GloryMonsterSpec("LivingShield", 55, 55,
                new string[] { "RampartPower" },
                new string[] { TagRampart, "shield" }),
            new GloryMonsterSpec("MagiKnight", 82, 82,
                new string[] { "DampenPower" },
                new string[] { TagDampen, "knight" }),
            new GloryMonsterSpec("MechaKnight", 300, 300,
                new string[] { "ArtifactPower" },
                new string[] { TagArtifact, "elite" }),
            new GloryMonsterSpec("Noisebot", 18, 23,
                NONE, new string[] { TagMinion, "dazed_source" }),
            new GloryMonsterSpec("OwlMagistrate", 231, 231,
                new string[] { "SoarPower" },
                new string[] { TagSoar }),
            new GloryMonsterSpec("PunchConstruct", 55, 55,
                new string[] { "ArtifactPower" },
                new string[] { TagArtifact }),
            new GloryMonsterSpec("Queen", 400, 400,
                new string[] { "ChainsOfBindingPower" },
                new string[] { TagChains, "boss", "leader" }),
            new GloryMonsterSpec("ScrollOfBiting", 30, 37,
                new string[] { "PaperCutsPower" },
                new string[] { TagPaperCuts }),
            new GloryMonsterSpec("SlimedBerserker", 261, 261,
                NONE, new string[] { "slimed_flood" }),
            new GloryMonsterSpec("SoulNexus", 234, 234,
                new string[] { "SoulboundPower" },
                new string[] { TagSoulbound }),
            new GloryMonsterSpec("SpectralKnight", 93, 93,
                new string[] { "HexPower" },
                new string[] { TagHex, "knight" }),
            new GloryMonsterSpec("Stabbot", 18, 23,
                NONE, new string[] { TagMinion }),
            new GloryMonsterSpec("TestSubject", 100, 100,
                new string[] { "AdaptablePower", "EnragePower", "PainfulStabsPower", "NemesisPower" },
                new string[] { TagAdaptable, TagEnrage, TagPainfulStabs, TagNemesis, "boss", "multi_phase" }),
            new GloryMonsterSpec("TheForgotten", 106, 106,
                new string[] { "PossessSpeedPower" },
                new string[] { TagPossessDex }),
            new GloryMonsterSpec("TheLost", 93, 93,
                new string[] { "PossessStrengthPower" },
                new string[] { TagPossessStr }),
            new GloryMonsterSpec("TorchHeadAmalgam", 199, 199,
                new string[] { "MinionPower" },
                new string[] { TagMinion, TagQueenEnrage }),
            new GloryMonsterSpec("TurretOperator", 41, 41,
                NONE, new string[] { "unload_multi_hit" }),
            new GloryMonsterSpec("Zapbot", 18, 23,
                new string[] { "HighVoltagePower" },
                new string[] { TagMinion, TagHighVoltage }),
        };

        /// <summary>Every Act-3 power the simulation must price (all verified to exist in sts2.dll).</summary>
        public static readonly string[] GloryPowers = new string[]
        {
            "WitheringPresencePower", "ArtifactPower", "StockPower", "HighVoltagePower",
            "DampenPower", "HexPower", "MinionPower", "AdaptablePower", "EnragePower",
            "PainfulStabsPower", "NemesisPower", "RampartPower", "PaperCutsPower",
            "RitualPower", "SoarPower", "GalvanicPower", "PlatingPower",
            "ChainsOfBindingPower", "PossessStrengthPower", "PossessSpeedPower",
            "SoulboundPower", "IntangiblePower"
        };

        public static int EncounterCount { get { return Encounters.Length; } }
        public static int MonsterCount { get { return Monsters.Length; } }

        private static Dictionary<string, GloryMonsterSpec> _byName;

        public static bool TryGetMonster(string name, out GloryMonsterSpec spec)
        {
            spec = null;
            if (string.IsNullOrEmpty(name)) return false;
            if (_byName == null)
            {
                Dictionary<string, GloryMonsterSpec> map = new Dictionary<string, GloryMonsterSpec>(StringComparer.Ordinal);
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

        public static bool IsGloryMonster(Creature c)
        {
            GloryMonsterSpec spec;
            return TryGetMonster(MonsterTypeName(c), out spec);
        }

        public static GloryEncounterSpec FindEncounter(string name)
        {
            for (int i = 0; i < Encounters.Length; i++)
                if (string.Equals(Encounters[i].Encounter, name, StringComparison.Ordinal)) return Encounters[i];
            return null;
        }

        // =========================================================================================
        //  Reflection audit: ModelDb + Glory.GenerateAllEncounters(), zero writes.
        // =========================================================================================

        public static GloryAuditResult Audit()
        {
            GloryAuditResult result = new GloryAuditResult();
            try
            {
                Assembly asm = typeof(EncounterModel).Assembly;
                Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
                Type actType = asm.GetType("MegaCrit.Sts2.Core.Models.Acts.Glory");
                if (dbType == null || actType == null)
                {
                    result.Error = "ModelDb/Glory type missing";
                    return result;
                }

                if (!ModelDbContains(dbType, actType) && !BootstrapModelDb(dbType, asm))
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
                object act = getByType.Invoke(null, new object[] { actType });
                if (act == null)
                {
                    result.Error = "Glory act instance is null";
                    return result;
                }
                MethodInfo genEncounters = actType.GetMethod("GenerateAllEncounters",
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
                    if (FindEncounter(et.Name) == null)
                        result.EncounterMismatch.Add(et.Name + " (encounter not in registry)");

                    IEnumerable ms = null;
                    try
                    {
                        PropertyInfo ap = et.GetProperty("AllPossibleMonsters",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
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
                        GloryMonsterSpec msp;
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

        /// <summary>Unit-test convenience: number of unknown live monsters + both diff lists.</summary>
        public static int FindUnclassifiedGloryMonsters(out string[] unclassified, out string[] missing)
        {
            GloryAuditResult r = Audit();
            unclassified = r.Unclassified.ToArray();
            missing = r.Missing.ToArray();
            LastAudit = r;
            return unclassified.Length;
        }

        public static GloryAuditResult LastAudit;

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
        /// Never called in a live game (ModelDb.Contains(Glory) is already true there).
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
    /// Pure Act-3 combat maths. No Godot, no Creature: every input is a plain number, so each rule is
    /// unit-testable offline and the live scorer shares exactly the same formula.
    /// </summary>
    public static class GloryMechanics
    {
        // ---------------- tuning constants (all documented in REPORT-5.180.md) ----------------
        public const double KnightMagiPriority = 46.0;
        public const double KnightSpectralPriority = 28.0;
        public const double KnightFlailPriority = 14.0;
        public const double QueenDirectBonus = 40.0;
        public const double AmalgamChipPenalty = 38.0;
        public const double AmalgamKillPenalty = 12.0;
        public const double FabricatorFocusBonus = 34.0;
        public const double MinionChipPenalty = 18.0;
        public const double MinionOneShotBonus = 22.0;
        public const double TurretLethalBonus = 40.0;
        public const double TurretChipPenalty = 20.0;
        public const double LivingShieldFocusBonus = 26.0;
        public const double LostFocusBonus = 20.0;
        public const double ForgottenFocusBonus = 18.0;
        public const double WitheringThreshold = 6.0;
        public const double WitheringFillerPenaltyValue = 12.0;
        public const double NemesisWasteFactor = 0.55;
        public const double EnrageSkillPenalty = 7.0;
        public const double EnragePerStackPenalty = 3.5;
        public const double PainfulStabsPerHitPenalty = 8.0;
        public const double PainfulStabsPerStackPenalty = 3.0;
        public const double PaperCutsPerHitPenalty = 45.0;
        public const double ArtifactWastePenalty = 14.0;
        public const double SoarBurstPenaltyFactor = 0.35;
        public const double SoarBurstPenaltyCap = 30.0;
        public const double RitualRaceBonusPerStack = 2.4;
        public const double PlatingStripBonusPerHit = 6.0;
        public const double GalvanicSelfDamagePerStack = 2.0;
        public const int AdaptableFinalPhaseRespawns = 2;

        // ---------------- 2.2(1) KnightsElite kill ladder ----------------
        /// <summary>
        /// Focus-fire bonus of one knight body: MagiKnight (card downgrade + bomb) first, then
        /// SpectralKnight (Hex / SoulFlame), then FlailKnight. 0 for everything else.
        /// </summary>
        public static double KnightFocusBonus(string monsterName)
        {
            if (string.IsNullOrEmpty(monsterName)) return 0.0;
            if (string.Equals(monsterName, "MagiKnight", StringComparison.Ordinal)) return KnightMagiPriority;
            if (string.Equals(monsterName, "SpectralKnight", StringComparison.Ordinal)) return KnightSpectralPriority;
            if (string.Equals(monsterName, "FlailKnight", StringComparison.Ordinal)) return KnightFlailPriority;
            return 0.0;
        }

        /// <summary>TRUE when the KnightsElite roster is on the board (any knight alive).</summary>
        public static bool AnyKnight(string[] livingNames)
        {
            if (livingNames == null) return false;
            for (int i = 0; i < livingNames.Length; i++)
                if (KnightFocusBonus(livingNames[i]) > 0.0) return true;
            return false;
        }

        // ---------------- 2.2(2) QueenBoss: never feed the amalgam ----------------
        /// <summary>
        /// QueenBoss target adjustment. Damaging the Queen directly is always correct; chipping the
        /// Minion-bodied TorchHeadAmalgam without killing it just wastes the turn, and killing it
        /// hands the Queen her enraged state, so only a lethal (or an AoE) is allowed to touch it.
        /// </summary>
        public static double QueenTargetAdjustment(bool queenAlive, string targetName,
            bool lethalThisCard, bool isAoe)
        {
            if (!queenAlive || string.IsNullOrEmpty(targetName)) return 0.0;
            if (string.Equals(targetName, "Queen", StringComparison.Ordinal)) return QueenDirectBonus;
            if (!string.Equals(targetName, "TorchHeadAmalgam", StringComparison.Ordinal)) return 0.0;
            if (isAoe) return 0.0;              // AoE hits it for free, no opportunity cost
            if (lethalThisCard) return -AmalgamKillPenalty;
            return -AmalgamChipPenalty;
        }

        // ---------------- 2.2(2b) ChainsOfBindingPower: ONE Bound card per turn ----------------
        /// <summary>ChainsOfBindingPower allows exactly one Bound-afflicted card per turn.</summary>
        public static bool BoundSlotFree(int boundCardsPlayedThisTurn)
        {
            return boundCardsPlayedThisTurn <= 0;
        }

        /// <summary>Cheap intrinsic value used to rank Bound cards against each other.</summary>
        public static double BoundCardValue(int cost, int damage, int block, bool isAttack, bool isPower)
        {
            double v = damage * 1.0 + block * 0.8;
            if (isAttack) v += 4.0;
            if (isPower) v += 8.0;              // a Power is permanent value
            v += Math.Max(0, cost) * 3.0;       // expensive cards are the ones worth the single slot
            if (damage <= 0 && block <= 0 && !isPower) v -= 6.0;
            return v;
        }

        /// <summary>
        /// Demotion for a Bound card that is NOT the best Bound card in hand. Wasting the single
        /// ChainsOfBinding slot on a Strike/Defend while a Bound Bludgeon sits in hand is a real
        /// tempo loss, so the weaker card must fall below EndTurn.
        /// </summary>
        public static double BoundDemotion(double thisValue, double bestValue, bool slotFree)
        {
            if (!slotFree) return 0.0;          // already unplayable, IsPlayBlocked handles it
            if (bestValue <= thisValue + 0.001) return 0.0;
            return -Math.Min(55.0, 18.0 + (bestValue - thisValue) * 1.2);
        }

        // ---------------- 2.2(3) TestSubjectBoss ----------------
        /// <summary>Damage one hit really deals while NemesisPower / Intangible caps every instance at 1.</summary>
        public static double NemesisCappedDamage(double perHit, int hits, bool intangible)
        {
            if (hits <= 0) return 0.0;
            if (!intangible) return Math.Max(0.0, perHit) * hits;
            return Math.Min(Math.Max(0.0, perHit), 1.0) * hits;
        }

        /// <summary>How much of a big single hit the Nemesis phase simply deletes.</summary>
        public static double NemesisWaste(double perHit, int hits, bool intangible)
        {
            if (!intangible) return 0.0;
            return Math.Max(0.0, Math.Max(0.0, perHit) * Math.Max(1, hits) - NemesisCappedDamage(perHit, hits, true));
        }

        /// <summary>EnragePower: every Skill we play hands the TestSubject `amount` Strength.</summary>
        public static double EnrageSkillCost(int enrageAmount, bool essentialSkill)
        {
            if (enrageAmount <= 0) return 0.0;
            if (essentialSkill) return -2.0;    // a lethal-enabling Skill is still worth it
            return -(EnrageSkillPenalty + enrageAmount * EnragePerStackPenalty);
        }

        /// <summary>PainfulStabsPower: every unblocked hit shuffles a Wound in, so Block matters more.</summary>
        public static double PainfulStabsBlockUrgency(int stabsAmount, int unblockedHits)
        {
            if (stabsAmount <= 0 || unblockedHits <= 0) return 0.0;
            return unblockedHits * (PainfulStabsPerHitPenalty + stabsAmount * PainfulStabsPerStackPenalty);
        }

        /// <summary>
        /// v1.7.0-alpha1 (P1): Monotone Block bonus for preventing PainfulStabs unblocked hits.
        /// Rewards hitsPrevented = max(0, hitsBefore - hitsAfter); when hitsPrevented == 0 but
        /// hitsBefore &gt; 0, awards a gentle partial-progress bonus capped below 1-hit prevention.
        /// </summary>
        public static double PainfulStabsBlockPreventedBonus(
            int stabsAmount, int hitsBefore, int hitsAfter, double effBlock, double perHitDmg)
        {
            if (stabsAmount <= 0 || hitsBefore <= 0 || effBlock <= 0.0) return 0.0;
            int clampedAfter = hitsAfter > 0 ? hitsAfter : 0;
            int hitsPrevented = hitsBefore - clampedAfter;
            if (hitsPrevented > 0)
            {
                double urgency = PainfulStabsBlockUrgency(stabsAmount, hitsPrevented);
                return Math.Min(32.0, urgency * 0.45);
            }
            double oneHitCap = PainfulStabsBlockUrgency(stabsAmount, 1) * 0.40;
            double ratio = (perHitDmg > 0.0) ? Math.Min(1.0, effBlock / perHitDmg) : 0.5;
            double partial = Math.Min(8.0, effBlock * 0.45 * (0.5 + 0.5 * ratio));
            return Math.Min(oneHitCap, partial);
        }

        /// <summary>
        /// AdaptablePower: phase 1/2 deaths are a RespawnMove, NOT the end of the fight. Only after
        /// `Respawns >= 2` (final body, AdaptablePower gone) may a lethal be treated as a clear.
        /// </summary>
        public static bool AdaptablePhaseBlocksClear(int respawns)
        {
            return respawns < AdaptableFinalPhaseRespawns;
        }

        /// <summary>
        /// v1.7.0-alpha1 (P1): Value of killing an AdaptablePower Phase 1/2 body to interrupt
        /// its telegraphed attack and force RespawnMove. Returns 0.0 on the final phase.
        /// </summary>
        public static double AdaptablePhaseInterruptBonus(
            int respawns, double singlePlayerIncomingDmg, int livingPlayers)
        {
            if (!AdaptablePhaseBlocksClear(respawns)) return 0.0;
            if (singlePlayerIncomingDmg <= 0.0) return 6.0;
            double teamPrevented = singlePlayerIncomingDmg * Math.Max(1, livingPlayers);
            return Math.Min(60.0, 10.0 + teamPrevented * 0.35);
        }

        // ---------------- 2.2(4) AeonglassBoss: WitheringPresencePower ----------------
        /// <summary>TRUE when playing one more card hits an exact Wither threshold multiple (6th, 12th, ...).</summary>
        public static bool WitheringCrosses(int cardsPlayedThisTurn, int threshold)
        {
            int th = threshold > 0 ? threshold : (int)WitheringThreshold;
            return cardsPlayedThisTurn >= 0 && ((cardsPlayedThisTurn + 1) % th == 0);
        }

        /// <summary>
        /// v1.7.0-alpha1 (P0): High-value plays exempt from WitheringPresence filler penalty.
        /// </summary>
        public static bool IsWitheringExemptPlay(
            bool isPower, bool isDebuff, bool hasNextTurnPayoff,
            double effDamage, double effBlock, bool lethalThisCard)
        {
            return isPower || isDebuff || hasNextTurnPayoff
                || effDamage >= 10.0 || effBlock >= 8.0 || lethalThisCard;
        }

        /// <summary>Penalty for playing a low-value filler card that only exists to burn the counter.</summary>
        public static double WitheringFillerPenalty(bool crosses, bool decisivePayoff)
        {
            if (!crosses || decisivePayoff) return 0.0;
            return -WitheringFillerPenaltyValue;
        }

        // ---------------- 2.2(4b) ArtifactPower: strip before the real debuff ----------------
        /// <summary>
        /// Debuff cards are eaten by ArtifactPower stacks. A cheap strip first is +value; throwing a
        /// PiercingWail / Vulnerable / Poison into 2 Artifact charges is a pure waste.
        /// </summary>
        public static double ArtifactDebuffWaste(int artifactStacks, double debuffValue, bool isCheapStrip)
        {
            if (artifactStacks <= 0) return 0.0;
            if (isCheapStrip) return 2.0;       // stripping one charge is worth a little
            return -Math.Min(30.0, ArtifactWastePenalty + debuffValue * 0.25);
        }

        // ---------------- 2.2(5) FabricatorNormal ----------------
        /// <summary>
        /// Killing the Fabricator ends the fight (all MinionPower bots die with it). Chip damage into
        /// a non-lethal bot is wasted; a cheap one-shot is a free tempo swing.
        /// </summary>
        public static double FabricatorTargetAdjustment(bool fabricatorAlive, string targetName,
            bool lethalThisCard, bool isAoe)
        {
            if (!fabricatorAlive || string.IsNullOrEmpty(targetName)) return 0.0;
            if (string.Equals(targetName, "Fabricator", StringComparison.Ordinal)) return FabricatorFocusBonus;
            if (isAoe) return 0.0;
            if (lethalThisCard) return MinionOneShotBonus;
            return -MinionChipPenalty;
        }

        // ---------------- 2.2(6) ScrollsOfBiting / PaperCutsPower ----------------
        /// <summary>MaxHP permanently lost to unblocked PaperCuts hits (Chew is 2 hits).</summary>
        public static int PaperCutsMaxHpLoss(int unblockedHits, int amount)
        {
            if (unblockedHits <= 0 || amount <= 0) return 0;
            return unblockedHits * amount;
        }

        /// <summary>Survival penalty of an unblocked hit into a PaperCuts body.</summary>
        public static double PaperCutsPenalty(int unblockedHits, int amount)
        {
            int loss = PaperCutsMaxHpLoss(unblockedHits, amount);
            if (loss <= 0) return 0.0;
            return Math.Min(90.0, loss * PaperCutsPerHitPenalty * 0.45);
        }

        /// <summary>ScrollOfBiting sits at 30-37 HP: a burst kill is always worth it.</summary>
        public static double PaperCutsBurstKillBonus(bool killableThisCard, int targetHp)
        {
            if (!killableThisCard) return 0.0;
            return targetHp <= 37 ? 26.0 : 10.0;
        }

        // ---------------- 2.2(7) TurretOperatorWeak ----------------
        /// <summary>
        /// LivingShield feeds the TurretOperator +Block (RampartPower) every turn and enrages when the
        /// TurretOperator dies. So: burst the TurretOperator only when it is lethal THIS turn,
        /// otherwise take the shield down first instead of leaving a half-HP regenerating turret.
        /// </summary>
        public static double TurretTargetAdjustment(bool shieldAlive, bool turretAlive,
            string targetName, bool lethalThisCard, bool isAoe)
        {
            if (isAoe || string.IsNullOrEmpty(targetName)) return 0.0;
            if (string.Equals(targetName, "TurretOperator", StringComparison.Ordinal))
            {
                if (!turretAlive) return 0.0;
                if (lethalThisCard) return TurretLethalBonus;
                return shieldAlive ? -TurretChipPenalty : 0.0;
            }
            if (string.Equals(targetName, "LivingShield", StringComparison.Ordinal))
                return shieldAlive ? LivingShieldFocusBonus : 0.0;
            return 0.0;
        }

        /// <summary>Value of mitigating a 5-hit Unload turn (3x5) with Weak / PiercingWail.</summary>
        public static double MultiHitMitigationValue(int hits, int perHit)
        {
            if (hits <= 1 || perHit <= 0) return 0.0;
            return Math.Min(34.0, hits * perHit * 0.22);
        }

        // ---------------- 2.2(8) TheLostAndForgottenNormal ----------------
        /// <summary>
        /// TheLost steals Strength, TheForgotten steals Dexterity; both hand the stat back on death.
        /// Focus the one whose stat actually cripples this deck.
        /// </summary>
        public static double PossessTargetAdjustment(bool lostAlive, bool forgottenAlive,
            string targetName, bool attackDeck)
        {
            if (string.Equals(targetName, "TheLost", StringComparison.Ordinal) && lostAlive)
                return attackDeck ? LostFocusBonus : LostFocusBonus * 0.5;
            if (string.Equals(targetName, "TheForgotten", StringComparison.Ordinal) && forgottenAlive)
            {
                if (!lostAlive) return ForgottenFocusBonus + 6.0;   // last one standing
                return attackDeck ? ForgottenFocusBonus * 0.5 : ForgottenFocusBonus;
            }
            return 0.0;
        }

        // ---------------- 2.2(9) remaining normal encounters ----------------
        /// <summary>DevotedSculptor gains +9 Strength per turn: a DPS race, never a stall.</summary>
        public static double RitualRaceBonus(int ritualGain, double damage)
        {
            if (ritualGain <= 0) return 0.0;
            return Math.Min(30.0, ritualGain * RitualRaceBonusPerStack + damage * 0.25);
        }

        /// <summary>OwlMagistrate's SoarPower halves incoming damage: big single hits are half wasted.</summary>
        public static double SoarBurstPenalty(bool soarActive, double perHit, int hits, int cost)
        {
            if (!soarActive) return 0.0;
            double raw = Math.Max(0.0, perHit) * Math.Max(1, hits);
            if (cost <= 0) return 0.0;          // cheap chip still strips the flight
            return -Math.Min(SoarBurstPenaltyCap, raw * SoarBurstPenaltyFactor);
        }

        /// <summary>GlobeHead's GalvanicPower makes every Power card cost us self-damage.</summary>
        public static int GalvanicSelfDamage(int stacks, bool isPowerCard)
        {
            if (!isPowerCard || stacks <= 0) return 0;
            return (int)Math.Ceiling(stacks * GalvanicSelfDamagePerStack);
        }

        /// <summary>
        /// Axebot's StockPower respawns a fresh body: finishing ONE cleanly burns the stacks, while
        /// spreading damage across bodies just feeds the BootUp buffers.
        /// </summary>
        public static double StockFinishBonus(bool hasStock, bool killableThisCard, int remainingHp)
        {
            if (!hasStock) return 0.0;
            if (killableThisCard) return 24.0;
            return remainingHp <= 25 ? 10.0 : -6.0;
        }

        /// <summary>
        /// sts2.dll PlatingPower decays by Players.Count at side turn start (not on hit),
        /// so multi-hit attacks do NOT strip Plating.
        /// </summary>
        public static double PlatingStripBonus(int hits, int plating)
        {
            return 0.0;
        }

        /// <summary>SlimedBerserker VomitIchor floods the deck with 10 Slimed: race it down.</summary>
        public static double SlimedFloodUrgency(int slimedAdded)
        {
            if (slimedAdded <= 0) return 0.0;
            return Math.Min(28.0, slimedAdded * 2.2);
        }
    }

    /// <summary>
    /// Live Act-3 scoring: reflection-safe Creature/Power reads feeding the pure GloryMechanics maths.
    /// </summary>
    public static class Act3GlorySemantics
    {
        // =========================================================================================
        //  Target priority (used by every (card,target) pair, so it drives P1 and P2 target choice)
        // =========================================================================================

        /// <summary>Act-3 focus-fire bonus of `target`, 0 when the board is not an Act-3 board.</summary>
        public static double ScoreTargetPriority(MegaCrit.Sts2.Core.Combat.CombatState cs,
            Creature target, CardModel card, double effDamage)
        {
            if (target == null) return 0.0;
            try
            {
                string tgt = Act3GloryMonsterRegistry.MonsterTypeName(target);
                if (string.IsNullOrEmpty(tgt)) return 0.0;

                bool isAoe = false;
                try
                {
                    isAoe = card != null
                        && card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies;
                }
                catch { }

                bool lethal = false;
                try
                {
                    lethal = card != null && card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack
                        && effDamage >= SafeHp(target) + SafeBlock(target, null);
                }
                catch { }

                List<string> living = LivingEnemyNames(cs);
                bool queenAlive = living.Contains("Queen");
                bool fabricatorAlive = living.Contains("Fabricator");
                bool shieldAlive = living.Contains("LivingShield");
                bool turretAlive = living.Contains("TurretOperator");
                bool lostAlive = living.Contains("TheLost");
                bool forgottenAlive = living.Contains("TheForgotten");
                bool attackDeck = IsAttackDeck(cs);

                double adj = 0.0;

                // 2.2(1) KnightsElite ladder — only while the knight roster is on the board.
                if (GloryMechanics.AnyKnight(living.ToArray()))
                    adj += GloryMechanics.KnightFocusBonus(tgt);

                // 2.2(2) QueenBoss.
                adj += GloryMechanics.QueenTargetAdjustment(queenAlive, tgt, lethal, isAoe);

                // 2.2(5) FabricatorNormal.
                adj += GloryMechanics.FabricatorTargetAdjustment(fabricatorAlive, tgt, lethal, isAoe);

                // 2.2(7) TurretOperatorWeak.
                adj += GloryMechanics.TurretTargetAdjustment(shieldAlive, turretAlive, tgt, lethal, isAoe);

                // 2.2(8) TheLostAndForgottenNormal.
                adj += GloryMechanics.PossessTargetAdjustment(lostAlive, forgottenAlive, tgt, attackDeck);

                // 2.2(9) Axebot: finish one body cleanly.
                if (string.Equals(tgt, "Axebot", StringComparison.Ordinal))
                {
                    bool hasStock = HasPower(target, "STOCK_POWER", "StockPower");
                    adj += GloryMechanics.StockFinishBonus(hasStock, lethal, SafeHp(target));
                }

                // 2.2(9) DevotedSculptor: +9 Strength per turn is a DPS race, not a stall.
                if (string.Equals(tgt, "DevotedSculptor", StringComparison.Ordinal))
                    adj += 12.0;

                // 2.2(9) ScrollOfBiting: 30-37 HP, burst it dead.
                if (string.Equals(tgt, "ScrollOfBiting", StringComparison.Ordinal))
                    adj += GloryMechanics.PaperCutsBurstKillBonus(lethal, SafeHp(target));

                return adj;
            }
            catch { return 0.0; }
        }

        // =========================================================================================
        //  Card score adjustment (called once, right before ScoreCombatCardPlay returns)
        // =========================================================================================

        /// <summary>
        /// Act-3 target/card score delta. Positive = better play, negative = worse.
        /// </summary>
        public static double ScorePlayAdjustment(
            MegaCrit.Sts2.Core.Combat.CombatState cs, Player actor, CardModel card, Creature target,
            LearnedValueStore.SimCombatOverlay sim, double score,
            double effDamage, double effBlock, int hits, int cost, string idUpper)
        {
            try
            {
                if (card == null) return 0.0;
                bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                bool isSkill = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill;
                bool isPower = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power;
                if (hits <= 0) hits = 1;
                if (target == null && !isSkill && !isPower) return 0.0;

                double adj = 0.0;
                int cardsPlayed = sim != null ? Math.Max(0, sim.SimCardsPlayedThisTurn) : 0;
                int boundPlayed = 0;
                try { if (sim != null) boundPlayed = Math.Max(0, sim.SimBoundCardsPlayedThisTurn); }
                catch { }

                // ---- 2.2(1)(2)(5)(7)(8)(9): focus-fire / leader logic on the chosen target ----
                adj += ScoreTargetPriority(cs, target, card, effDamage);

                // ---- 2.2(3) NemesisPower / IntangiblePower: heavy single hits are deleted ----
                bool intangible = HasPower(target, "NEMESIS_POWER", "NemesisPower")
                    || HasPower(target, "INTANGIBLE_POWER", "IntangiblePower");
                if (intangible && isAttack && effDamage > 0.0)
                {
                    double perHit = effDamage / Math.Max(1, hits);
                    double waste = GloryMechanics.NemesisWaste(perHit, hits, true);
                    if (waste > 0.0) adj -= Math.Min(38.0, waste * GloryMechanics.NemesisWasteFactor);
                    // Cheap multi-hits are the correct answer to an intangible phase.
                    if (cost <= 1 && hits >= 2) adj += 7.0;
                }

                // ---- 2.2(3) EnragePower: every non-essential Skill feeds the boss Strength ----
                // Board-level: a Skill usually carries no target, but the Enrage tax applies wherever
                // the EnragePower lives, so read the whole enemy list.
                // v1.6.2 PR-A4: In 2P+ AI co-op, Enrage is already accounted for by
                // ComputeEnrageSkillPenalty4PPure + ComputeEnrage4PTerminalPenaltyPure; skip
                // GloryMechanics.EnrageSkillCost to eliminate triple-stacking (1P unchanged).
                bool isMpCoopEnrage = !ObserverMode.IsObserverOnlyActive()
                    && cs != null && cs.Players != null && cs.Players.Count >= 2;
                int enrage = HighestPowerOnBoard(cs, "ENRAGE_POWER", "EnragePower");
                if (enrage <= 0) enrage = SafePower(target, "ENRAGE_POWER", "EnragePower");
                if (!isMpCoopEnrage && enrage > 0 && isSkill && effDamage <= 0.0)
                {
                    bool essential = effBlock > 0.0 && BlockIsLethalPrevention(cs, actor, sim, effBlock);
                    adj += GloryMechanics.EnrageSkillCost(enrage, essential);
                }

                // ---- 2.2(3) PainfulStabsPower: scan all living enemies (self-target Block has target == null) ----
                if (effBlock > 0.0 && cs != null && cs.Enemies != null)
                {
                    double stabsBonusTotal = 0.0;
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature e = cs.Enemies[ei];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        int stabs = SafePower(e, "PAINFUL_STABS_POWER", "PainfulStabsPower");
                        if (stabs <= 0) continue;
                        double inc = SafeIncoming(cs, e, actor);
                        if (inc <= 0.0) continue;
                        int hitsBefore = UnblockedHitsAfterThisCard(cs, actor, sim, e, 0.0, 1);
                        int hitsAfter = UnblockedHitsAfterThisCard(cs, actor, sim, e, effBlock, 1);
                        int atkHits = Math.Max(1, CountAttackHits(e));
                        double perHitDmg = inc / atkHits;
                        stabsBonusTotal += GloryMechanics.PainfulStabsBlockPreventedBonus(
                            stabs, hitsBefore, hitsAfter, effBlock, perHitDmg);
                    }
                    if (stabsBonusTotal > 0.0) adj += Math.Min(32.0, stabsBonusTotal);
                }

                // ---- 2.2(4) WitheringPresencePower: do not burn the 6th card on pure 0-cost filler ----
                int withering = HighestPowerOnBoard(cs, "WITHERING_PRESENCE_POWER", "WitheringPresencePower");
                if (withering > 0)
                {
                    bool crosses = GloryMechanics.WitheringCrosses(cardsPlayed, (int)GloryMechanics.WitheringThreshold);
                    bool hasNextTurnPayoff = false;
                    try
                    {
                        LearnedValueStore.NextTurnPayoff ntp = LearnedValueStore.GetNextTurnPayoff(card);
                        hasNextTurnPayoff = (ntp != null && ntp.Any);
                    }
                    catch { }
                    bool lethalCard = isAttack && effDamage > 0.0 && KillableThisCard(target, effDamage);
                    bool isDebuff = IsDebuffCard(idUpper) || LearnedValueStore.IsDebuffCard(card);
                    bool decisive = GloryMechanics.IsWitheringExemptPlay(
                        isPower, isDebuff, hasNextTurnPayoff, effDamage, effBlock, lethalCard);
                    double pen = GloryMechanics.WitheringFillerPenalty(crosses, decisive);
                    if (pen < 0.0 && cost <= 0 && effDamage < 8.0 && effBlock < 8.0) adj += pen;
                }

                // ---- 2.2(4b) ArtifactPower: strip cheap, never dump a real debuff into charges ----
                int artifact = SafePower(target, "ARTIFACT_POWER", "ArtifactPower");
                if (artifact > 0 && IsDebuffCard(idUpper))
                {
                    bool cheapStrip = cost <= 0;
                    adj += GloryMechanics.ArtifactDebuffWaste(artifact, 20.0, cheapStrip);
                }

                // ---- 2.2(6) PaperCutsPower: unblocked hits permanently cost MaxHP ----
                int paperCuts = SafePower(target, "PAPER_CUTS_POWER", "PaperCutsPower");
                if (paperCuts > 0)
                {
                    int unblocked = UnblockedHitsAfterThisCard(cs, actor, sim, target, effBlock, hits);
                    if (unblocked > 0)
                        adj -= GloryMechanics.PaperCutsPenalty(unblocked, paperCuts);
                    if (isAttack && KillableThisCard(target, effDamage))
                        adj += 14.0;
                }

                // ---- 2.2(7) TurretOperator's multi-hit Unload: mitigate every instance ----
                if (target != null && IsMitigationCard(idUpper))
                {
                    int tHits = CountAttackHits(target);
                    int tDmg = Math.Max(1, (int)Math.Round(SafeIncoming(cs, target, actor)));
                    double mit = GloryMechanics.MultiHitMitigationValue(tHits, tDmg / Math.Max(1, tHits));
                    if (mit > 0.0) adj += mit;
                }

                // ---- 2.2(9) OwlMagistrate SoarPower: hold the burst attack ----
                bool soar = HasPower(target, "SOAR_POWER", "SoarPower");
                if (soar && isAttack)
                {
                    double perHit = effDamage / Math.Max(1, hits);
                    adj += GloryMechanics.SoarBurstPenalty(true, perHit, hits, cost);
                }

                // ---- 2.2(9) FrogKnight PlatingPower: decays by Players.Count per turn, not by hits ----

                // ---- 2.2(9) DevotedSculptor RitualPower: DPS race ----
                int ritual = SafePower(target, "RITUAL_POWER", "RitualPower");
                if (ritual > 0 && isAttack && effDamage > 0.0)
                    adj += GloryMechanics.RitualRaceBonus(ritual, effDamage);

                // ---- 2.2(9) GlobeHead GalvanicPower: a Power card can be suicide at low HP ----
                // Board-level: the Galvanic tax is paid whenever WE play a Power, regardless of which
                // body the card was aimed at.
                int galvanic = HighestPowerOnBoard(cs, "GALVANIC_POWER", "GalvanicPower");
                if (galvanic <= 0) galvanic = SafePower(target, "GALVANIC_POWER", "GalvanicPower");
                if (galvanic > 0 && isPower)
                {
                    int selfDmg = GloryMechanics.GalvanicSelfDamage(galvanic, true);
                    int actorHp = SafeActorHp(actor);
                    if (selfDmg > 0)
                    {
                        if (actorHp <= selfDmg) return -950.0;      // hard "do not play"
                        adj -= Math.Min(24.0, selfDmg * 2.0);
                    }
                }

                // ---- 2.2(2b) ChainsOfBindingPower: never waste the single Bound slot ----
                if (IsBoundCard(card) && GloryMechanics.BoundSlotFree(boundPlayed))
                {
                    double mine = CardProxyValue(card, effDamage, effBlock);
                    double best = BestBoundCardValue(actor, card, effDamage, effBlock);
                    adj += GloryMechanics.BoundDemotion(mine, best, true);
                }

                return adj;
            }
            catch { return 0.0; }
        }

        // =========================================================================================
        //  Sim bookkeeping
        // =========================================================================================

        /// <summary>
        /// Keeps the simulated turn's card counters honest for the Act-3 rules that depend on them
        /// (Withering 6-card boundary, ChainsOfBinding single-slot, Adaptable phase deaths).
        /// </summary>
        public static void ApplyCardPlayToSim(
            LearnedValueStore.SimCombatOverlay next, Player actor, CardModel card, Creature target,
            int hits, bool allEnemies, MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            try
            {
                if (next == null || card == null) return;
                if (IsBoundCard(card)) next.SimBoundCardsPlayedThisTurn++;
            }
            catch { }
        }

        // =========================================================================================
        //  Reflection-safe readers
        // =========================================================================================

        private static int SafePower(Creature c, string entry, string type)
        {
            try { return LearnedValueStore.GetPowerAmountExact(c, entry, type); }
            catch { return 0; }
        }

        private static bool HasPower(Creature c, string entry, string type)
        {
            try { return c != null && LearnedValueStore.HasPowerExact(c, entry, type); }
            catch { return false; }
        }

        private static int SafeHp(Creature c)
        {
            try { return c != null ? Math.Max(0, c.CurrentHp) : 0; }
            catch { return 0; }
        }

        private static int SafeActorHp(Player actor)
        {
            try { return actor != null && actor.Creature != null ? Math.Max(0, actor.Creature.CurrentHp) : 0; }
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

        private static double SafeIncoming(MegaCrit.Sts2.Core.Combat.CombatState cs, Creature e, Player actor)
        {
            try { return LearnedValueStore.GetEnemyIntentIncoming(cs, e, actor); }
            catch { return 0.0; }
        }

        private static bool KillableThisCard(Creature target, double effDamage)
        {
            if (target == null || effDamage <= 0.0) return false;
            return effDamage >= SafeHp(target) + Math.Max(0, SafeBlockRaw(target));
        }

        private static int SafeBlockRaw(Creature c)
        {
            try { return c != null ? Math.Max(0, c.Block) : 0; }
            catch { return 0; }
        }

        private static List<string> LivingEnemyNames(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            List<string> names = new List<string>();
            try
            {
                if (cs == null || cs.Enemies == null) return names;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    string n = Act3GloryMonsterRegistry.MonsterTypeName(e);
                    if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
                }
            }
            catch { }
            return names;
        }

        private static int HighestPowerOnBoard(MegaCrit.Sts2.Core.Combat.CombatState cs,
            string entry, string type)
        {
            int best = 0;
            try
            {
                if (cs == null || cs.Enemies == null) return 0;
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int a = SafePower(e, entry, type);
                    if (a > best) best = a;
                }
            }
            catch { }
            return best;
        }

        private static bool IsAttackDeck(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            try
            {
                if (cs == null || cs.Players == null || cs.Players.Count == 0) return true;
                Player p = cs.Players[0];
                if (p == null || p.Deck == null || p.Deck.Cards == null) return true;
                int atk = 0, skill = 0;
                for (int i = 0; i < p.Deck.Cards.Count; i++)
                {
                    CardModel c = p.Deck.Cards[i];
                    if (c == null) continue;
                    if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) atk++;
                    else if (c.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Skill) skill++;
                }
                return atk >= skill;
            }
            catch { return true; }
        }

        /// <summary>Unblocked hits this card would still deal after the actor's current Block.</summary>
        private static int UnblockedHitsAfterThisCard(MegaCrit.Sts2.Core.Combat.CombatState cs,
            Player actor, LearnedValueStore.SimCombatOverlay sim, Creature target,
            double effBlock, int hits)
        {
            try
            {
                double incoming = SafeIncoming(cs, target, actor);
                if (incoming <= 0.0) return 0;
                double block = 0.0;
                if (actor != null && actor.Creature != null) block += Math.Max(0, actor.Creature.Block);
                if (sim != null) block += Math.Max(0, sim.SimActorBlock);
                block += Math.Max(0.0, effBlock);
                double shortfall = Math.Max(0.0, incoming - block);
                if (shortfall <= 0.0) return 0;
                int tHits = Math.Max(1, CountAttackHits(target));
                if (tHits <= 1) return 1;
                double perHit = incoming / tHits;
                if (perHit <= 0.0) return 0;
                return Math.Min(tHits, (int)Math.Ceiling(shortfall / perHit));
            }
            catch { return 0; }
        }

        private static bool BlockIsLethalPrevention(MegaCrit.Sts2.Core.Combat.CombatState cs,
            Player actor, LearnedValueStore.SimCombatOverlay sim, double effBlock)
        {
            try
            {
                int hp = SafeActorHp(actor);
                if (hp <= 0) return false;
                double incoming = 0.0;
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        incoming += SafeIncoming(cs, e, actor);
                    }
                }
                double block = 0.0;
                if (actor != null && actor.Creature != null) block += Math.Max(0, actor.Creature.Block);
                if (sim != null) block += Math.Max(0, sim.SimActorBlock);
                return incoming - (block + effBlock) <= 0.0 && incoming > block;
            }
            catch { return false; }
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
                return hits > 0 ? hits : 1;
            }
            catch { return 1; }
        }

        private static bool IsDebuffCard(string idUpper)
        {
            if (string.IsNullOrEmpty(idUpper)) return false;
            return idUpper.Contains("WAIL") || idUpper.Contains("VULNERABLE") || idUpper.Contains("WEAK")
                || idUpper.Contains("POISON") || idUpper.Contains("DISARM") || idUpper.Contains("SHACKLE")
                || idUpper.Contains("MALAISE") || idUpper.Contains("TERROR") || idUpper.Contains("CURSE_OF");
        }

        private static bool IsMitigationCard(string idUpper)
        {
            if (string.IsNullOrEmpty(idUpper)) return false;
            return idUpper.Contains("WAIL") || idUpper.Contains("WEAK") || idUpper.Contains("DISARM")
                || idUpper.Contains("SHACKLE") || idUpper.Contains("MALAISE") || idUpper.Contains("IMPERVIOUS");
        }

        private static bool IsBoundCard(CardModel card)
        {
            try
            {
                if (card == null) return false;
                AfflictionProfile ap = AfflictionSemanticRegistry.Get(card);
                return ap != null && ap.Kind == AfflictionKind.Bound;
            }
            catch { return false; }
        }

        private static double CardProxyValue(CardModel card, double effDamage, double effBlock)
        {
            try
            {
                if (card == null) return 0.0;
                int costValue = 0;
                try { costValue = MetaScalingCardPolicy.CardCost(card); } catch { }
                bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
                bool isPower = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power;
                return GloryMechanics.BoundCardValue(costValue, (int)Math.Round(effDamage),
                    (int)Math.Round(effBlock), isAttack, isPower);
            }
            catch { return 0.0; }
        }

        /// <summary>Best proxy value among the OTHER Bound cards still in hand.</summary>
        private static double BestBoundCardValue(Player actor, CardModel self,
            double selfDamage, double selfBlock)
        {
            double best = CardProxyValue(self, selfDamage, selfBlock);
            try
            {
                if (actor == null || actor.PlayerCombatState == null
                    || actor.PlayerCombatState.Hand == null
                    || actor.PlayerCombatState.Hand.Cards == null) return best;
                var hand = actor.PlayerCombatState.Hand.Cards;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null || object.ReferenceEquals(c, self)) continue;
                    if (!IsBoundCard(c)) continue;
                    double v = CardProxyValue(c, PrintedDamage(c), PrintedBlock(c));
                    if (v > best) best = v;
                }
            }
            catch { }
            return best;
        }

        private static double PrintedDamage(CardModel card)
        {
            try
            {
                if (card == null || card.DynamicVars == null || !card.DynamicVars.ContainsKey("Damage")) return 0.0;
                return Math.Max(0.0, (double)card.DynamicVars["Damage"].BaseValue);
            }
            catch { return 0.0; }
        }

        private static double PrintedBlock(CardModel card)
        {
            try
            {
                if (card == null || card.DynamicVars == null || !card.DynamicVars.ContainsKey("Block")) return 0.0;
                return Math.Max(0.0, (double)card.DynamicVars["Block"].BaseValue);
            }
            catch { return 0.0; }
        }
    }
}
