// Directive #5.181 Task 2 - Act 1 (Overgrowth / Underdocks) + Event encounter combat semantics.
//
// Ground truth (sts2.dll, read-only reflection - tests/probe_5_181_act1.cs):
//   Overgrowth.GenerateAllEncounters()  -> exactly 22 EncounterModel / 29 distinct MonsterModel
//   Underdocks.GenerateAllEncounters()  -> exactly 20 EncounterModel / 22 distinct MonsterModel
//   9 non-deprecated Event/Special encounters -> BattlewornDummyEventV1/V2/V3, DenseVegetation,
//        FakeMerchant, MysteriousKnight, PunchOff, TheArchitect, TunnelerNormal.
//   Unique monsters across all three groups = 59 (Wriggler + PunchConstruct are shared).
//
// Key moves read from the real model methods (no decompilation of forbidden assemblies):
//   TheKinBoss      : KinFollower (QuickSlash/PowerDance/Boomerang), KinPriest (Ritual, OrbOfFrailty,
//                     OrbOfWeakness, Beam, AllFollowerDeathResponse) - priest scales, kill it first.
//   GremlinMercNormal: GremlinMerc (Gimme xN, DoubleSmash, Steal), FatGremlin (Flee), SneakyGremlin
//                     (Tackle) - the two 10-17 HP gremlins must die before they flee / chip.
//   CultistsNormal  : both cultists cast Incantation (Ritual-style Strength gain) -> DPS race.
//   PhrogParasiteElite: PhrogParasite (Lash x4, Infect 3), Wriggler (StartStunned, Bite) - parasite first.
//   RubyRaidersNormal: 5 raiders - Assassin (Killshot) / Crossbow (Fire+Reload) / Tracker (Hounds xN)
//                     / Axe (Swing+Block) / Brute (Roar) - focus order from threat, AoE across 5.
//   LivingFogNormal : LivingFog (Bloat, SuperGasBlast) + GasBomb (7 HP, Explode) - kill the bomb.
//   LagavulinMatriarch: Sleep / Wake / Shell / Disembowel(DebuffAmount) - setup while asleep, burst awake.
//   CeremonialBeast : Plow / Stun / second phase / StunnedByPlowRemoval - burst inside the stun window.
//   Vantom          : InkBlot / InkyLance x2 / Dismember(3 wounds) / Prepare(Str) - punish Prepare.
//   WaterfallGiant  : SiphonHeal / Pressurize / escalating PressureGun + SteamEruption - DPS race.
//   SoulFysh        : Invisible/Fade vs Beckon/Gaze/Scream - hold burst while invisible.
//   Event bosses    : FakeMerchant (SpewCoins 2x8, ThrowRelic, Enrage), Architect (9999 HP - survive),
//                     BattlewornDummy V1/V2/V3 (75/150/300 HP - damage-per-turn race).
//
// Every read is reflection-safe and fail-open; the pure maths in Act1Mechanics is Godot-free.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>One Act-1 / Event encounter: group + room type + exact monster roster.</summary>
    public sealed class Act1EncounterSpec
    {
        public string Encounter;
        public string Group;        // "Overgrowth" / "Underdocks" / "Event"
        public string RoomType;     // Monster / Elite / Boss
        public bool IsWeak;
        public string[] Monsters;

        public Act1EncounterSpec(string encounter, string group, string roomType, bool isWeak, string[] monsters)
        {
            Encounter = encounter;
            Group = group;
            RoomType = roomType;
            IsWeak = isWeak;
            Monsters = monsters ?? new string[0];
        }
    }

    /// <summary>One Act-1 monster: HP band read from the real canonical model + mechanic tags.</summary>
    public sealed class Act1MonsterSpec
    {
        public string Name;
        public int MinHp;
        public int MaxHp;
        public string[] Tags;

        public Act1MonsterSpec(string name, int minHp, int maxHp, string[] tags)
        {
            Name = name;
            MinHp = minHp;
            MaxHp = maxHp;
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

    public sealed class Act1AuditResult
    {
        public int OvergrowthEncounters, OvergrowthMonsters;
        public int UnderdocksEncounters, UnderdocksMonsters;
        public int EventEncounters, EventMonsters;
        public readonly List<string> Unclassified = new List<string>();
        public readonly List<string> Missing = new List<string>();
        public readonly List<string> EncounterMismatch = new List<string>();
        public string Error = "";

        public int LiveEncounterCount { get { return OvergrowthEncounters + UnderdocksEncounters + EventEncounters; } }
        public int LiveMonsterCount { get { return MonstersUnion.Count; } }
        public readonly HashSet<string> MonstersUnion = new HashSet<string>(StringComparer.Ordinal);

        public bool Ok
        {
            get
            {
                return string.IsNullOrEmpty(Error)
                    && OvergrowthEncounters == Act1EncounterRegistry.OvergrowthEncounterCount
                    && OvergrowthMonsters == Act1EncounterRegistry.OvergrowthMonsterCount
                    && UnderdocksEncounters == Act1EncounterRegistry.UnderdocksEncounterCount
                    && UnderdocksMonsters == Act1EncounterRegistry.UnderdocksMonsterCount
                    && EventEncounters == Act1EncounterRegistry.EventEncounterCount
                    && Unclassified.Count == 0 && Missing.Count == 0 && EncounterMismatch.Count == 0;
            }
        }
    }

    /// <summary>
    /// Authoritative Act-1 registry: 22 + 20 + 9 = 51 encounters, 59 distinct monsters.
    /// </summary>
    public static class Act1EncounterRegistry
    {
        public const int OvergrowthEncounterCount = 22;
        public const int OvergrowthMonsterCount = 29;
        public const int UnderdocksEncounterCount = 20;
        public const int UnderdocksMonsterCount = 22;
        public const int EventEncounterCount = 9;
        public const string GroupOvergrowth = "Overgrowth";
        public const string GroupUnderdocks = "Underdocks";
        public const string GroupEvent = "Event";

        public static readonly Act1EncounterSpec[] Encounters = new Act1EncounterSpec[]
        {
            // ---- Overgrowth (22 / 29) -------------------------------------------------------
            new Act1EncounterSpec("BygoneEffigyElite", GroupOvergrowth, "Elite", false, new string[] { "BygoneEffigy" }),
            new Act1EncounterSpec("ByrdonisElite", GroupOvergrowth, "Elite", false, new string[] { "Byrdonis" }),
            new Act1EncounterSpec("CeremonialBeastBoss", GroupOvergrowth, "Boss", false, new string[] { "CeremonialBeast" }),
            new Act1EncounterSpec("CubexConstructNormal", GroupOvergrowth, "Monster", false, new string[] { "CubexConstruct" }),
            new Act1EncounterSpec("FlyconidNormal", GroupOvergrowth, "Monster", false, new string[] { "Flyconid", "LeafSlimeM", "TwigSlimeM" }),
            new Act1EncounterSpec("FogmogNormal", GroupOvergrowth, "Monster", false, new string[] { "Fogmog", "EyeWithTeeth" }),
            new Act1EncounterSpec("FuzzyWurmCrawlerWeak", GroupOvergrowth, "Monster", true, new string[] { "FuzzyWurmCrawler" }),
            new Act1EncounterSpec("InkletsNormal", GroupOvergrowth, "Monster", false, new string[] { "Inklet" }),
            new Act1EncounterSpec("MawlerNormal", GroupOvergrowth, "Monster", false, new string[] { "Mawler" }),
            new Act1EncounterSpec("NibbitsNormal", GroupOvergrowth, "Monster", false, new string[] { "Nibbit" }),
            new Act1EncounterSpec("NibbitsWeak", GroupOvergrowth, "Monster", true, new string[] { "Nibbit" }),
            new Act1EncounterSpec("OvergrowthCrawlers", GroupOvergrowth, "Monster", false, new string[] { "ShrinkerBeetle", "FuzzyWurmCrawler" }),
            new Act1EncounterSpec("PhrogParasiteElite", GroupOvergrowth, "Elite", false, new string[] { "PhrogParasite", "Wriggler" }),
            new Act1EncounterSpec("RubyRaidersNormal", GroupOvergrowth, "Monster", false, new string[] {
                "AxeRubyRaider", "AssassinRubyRaider", "BruteRubyRaider", "CrossbowRubyRaider", "TrackerRubyRaider" }),
            new Act1EncounterSpec("ShrinkerBeetleWeak", GroupOvergrowth, "Monster", true, new string[] { "ShrinkerBeetle" }),
            new Act1EncounterSpec("SlimesNormal", GroupOvergrowth, "Monster", false, new string[] { "LeafSlimeS", "TwigSlimeS", "TwigSlimeM", "LeafSlimeM" }),
            new Act1EncounterSpec("SlimesWeak", GroupOvergrowth, "Monster", true, new string[] { "LeafSlimeS", "TwigSlimeS", "LeafSlimeM", "TwigSlimeM" }),
            new Act1EncounterSpec("SlitheringStranglerNormal", GroupOvergrowth, "Monster", false, new string[] {
                "LeafSlimeS", "TwigSlimeS", "LeafSlimeM", "TwigSlimeM", "SnappingJaxfruit", "SlitheringStrangler" }),
            new Act1EncounterSpec("SnappingJaxfruitNormal", GroupOvergrowth, "Monster", false, new string[] { "SnappingJaxfruit", "Flyconid" }),
            new Act1EncounterSpec("TheKinBoss", GroupOvergrowth, "Boss", false, new string[] { "KinFollower", "KinPriest" }),
            new Act1EncounterSpec("VantomBoss", GroupOvergrowth, "Boss", false, new string[] { "Vantom" }),
            new Act1EncounterSpec("VineShamblerNormal", GroupOvergrowth, "Monster", false, new string[] { "VineShambler" }),

            // ---- Underdocks (20 / 22) -------------------------------------------------------
            new Act1EncounterSpec("CorpseSlugsNormal", GroupUnderdocks, "Monster", false, new string[] { "CorpseSlug" }),
            new Act1EncounterSpec("CorpseSlugsWeak", GroupUnderdocks, "Monster", true, new string[] { "CorpseSlug" }),
            new Act1EncounterSpec("CultistsNormal", GroupUnderdocks, "Monster", false, new string[] { "CalcifiedCultist", "DampCultist" }),
            new Act1EncounterSpec("FossilStalkerNormal", GroupUnderdocks, "Monster", false, new string[] { "FossilStalker" }),
            new Act1EncounterSpec("GremlinMercNormal", GroupUnderdocks, "Monster", false, new string[] { "GremlinMerc", "FatGremlin", "SneakyGremlin" }),
            new Act1EncounterSpec("HauntedShipNormal", GroupUnderdocks, "Monster", false, new string[] { "HauntedShip" }),
            new Act1EncounterSpec("LagavulinMatriarchBoss", GroupUnderdocks, "Boss", false, new string[] { "LagavulinMatriarch" }),
            new Act1EncounterSpec("LivingFogNormal", GroupUnderdocks, "Monster", false, new string[] { "LivingFog", "GasBomb" }),
            new Act1EncounterSpec("PhantasmalGardenersElite", GroupUnderdocks, "Elite", false, new string[] { "PhantasmalGardener" }),
            new Act1EncounterSpec("PunchConstructNormal", GroupUnderdocks, "Monster", false, new string[] { "PunchConstruct" }),
            new Act1EncounterSpec("SeapunkNormal", GroupUnderdocks, "Monster", false, new string[] { "Seapunk", "CalcifiedCultist" }),
            new Act1EncounterSpec("SeapunkWeak", GroupUnderdocks, "Monster", true, new string[] { "Seapunk" }),
            new Act1EncounterSpec("SewerClamNormal", GroupUnderdocks, "Monster", false, new string[] { "SewerClam" }),
            new Act1EncounterSpec("SkulkingColonyElite", GroupUnderdocks, "Elite", false, new string[] { "SkulkingColony" }),
            new Act1EncounterSpec("SludgeSpinnerWeak", GroupUnderdocks, "Monster", true, new string[] { "SludgeSpinner" }),
            new Act1EncounterSpec("SoulFyshBoss", GroupUnderdocks, "Boss", false, new string[] { "SoulFysh" }),
            new Act1EncounterSpec("TerrorEelElite", GroupUnderdocks, "Elite", false, new string[] { "TerrorEel" }),
            new Act1EncounterSpec("ToadpolesWeak", GroupUnderdocks, "Monster", true, new string[] { "Toadpole" }),
            new Act1EncounterSpec("TwoTailedRatsNormal", GroupUnderdocks, "Monster", false, new string[] { "TwoTailedRat" }),
            new Act1EncounterSpec("WaterfallGiantBoss", GroupUnderdocks, "Boss", false, new string[] { "WaterfallGiant" }),

            // ---- Event / Special (9) --------------------------------------------------------
            new Act1EncounterSpec("BattlewornDummyEventV1Encounter", GroupEvent, "Monster", false, new string[] { "BattleFriendV1" }),
            new Act1EncounterSpec("BattlewornDummyEventV2Encounter", GroupEvent, "Monster", false, new string[] { "BattleFriendV2" }),
            new Act1EncounterSpec("BattlewornDummyEventV3Encounter", GroupEvent, "Monster", false, new string[] { "BattleFriendV3" }),
            new Act1EncounterSpec("DenseVegetationEventEncounter", GroupEvent, "Monster", false, new string[] { "Wriggler" }),
            new Act1EncounterSpec("FakeMerchantEventEncounter", GroupEvent, "Monster", false, new string[] { "FakeMerchantMonster" }),
            new Act1EncounterSpec("MysteriousKnightEventEncounter", GroupEvent, "Monster", false, new string[] { "MysteriousKnight" }),
            new Act1EncounterSpec("PunchOffEventEncounter", GroupEvent, "Monster", false, new string[] { "PunchConstruct" }),
            new Act1EncounterSpec("TheArchitectEventEncounter", GroupEvent, "Monster", false, new string[] { "Architect" }),
            new Act1EncounterSpec("TunnelerNormal", GroupEvent, "Monster", false, new string[] { "Tunneler", "Chomper" }),
        };

        public static readonly Act1MonsterSpec[] Monsters = new Act1MonsterSpec[]
        {
            new Act1MonsterSpec("Architect", 9999, 9999, new string[] { "event_boss", "survival_race" }),
            new Act1MonsterSpec("AssassinRubyRaider", 18, 23, new string[] { "raider", "killshot" }),
            new Act1MonsterSpec("AxeRubyRaider", 20, 22, new string[] { "raider", "block" }),
            new Act1MonsterSpec("BattleFriendV1", 75, 75, new string[] { "event_dummy", "damage_race" }),
            new Act1MonsterSpec("BattleFriendV2", 150, 150, new string[] { "event_dummy", "damage_race" }),
            new Act1MonsterSpec("BattleFriendV3", 300, 300, new string[] { "event_dummy", "damage_race" }),
            new Act1MonsterSpec("BruteRubyRaider", 30, 33, new string[] { "raider", "buff" }),
            new Act1MonsterSpec("BygoneEffigy", 127, 127, new string[] { "elite", "sleep", "wake" }),
            new Act1MonsterSpec("Byrdonis", 81, 84, new string[] { "elite", "multi_attack" }),
            new Act1MonsterSpec("CalcifiedCultist", 38, 41, new string[] { "ritual", "dps_race" }),
            new Act1MonsterSpec("CeremonialBeast", 252, 252, new string[] { "boss", "plow", "stun_window", "second_phase", "ritual" }),
            new Act1MonsterSpec("Chomper", 60, 64, new string[] { "minion", "screech" }),
            new Act1MonsterSpec("CorpseSlug", 25, 27, new string[] { "slime" }),
            new Act1MonsterSpec("CrossbowRubyRaider", 18, 21, new string[] { "raider", "reload_window" }),
            new Act1MonsterSpec("CubexConstruct", 65, 65, new string[] { "construct", "artifact" }),
            new Act1MonsterSpec("DampCultist", 51, 53, new string[] { "ritual", "dps_race" }),
            new Act1MonsterSpec("EyeWithTeeth", 6, 6, new string[] { "minion", "fragile" }),
            new Act1MonsterSpec("FakeMerchantMonster", 165, 165, new string[] { "event_boss", "enrage", "multi_hit", "relic_throw" }),
            new Act1MonsterSpec("FatGremlin", 13, 17, new string[] { "minion", "flee" }),
            new Act1MonsterSpec("Flyconid", 47, 49, new string[] { "flying", "minion" }),
            new Act1MonsterSpec("Fogmog", 74, 74, new string[] { "debuff" }),
            new Act1MonsterSpec("FossilStalker", 51, 53, new string[] { "stalker" }),
            new Act1MonsterSpec("FuzzyWurmCrawler", 55, 57, new string[] { "crawler" }),
            new Act1MonsterSpec("GasBomb", 7, 7, new string[] { "bomb", "explode", "must_kill" }),
            new Act1MonsterSpec("GremlinMerc", 47, 49, new string[] { "leader", "steal", "multi_hit" }),
            new Act1MonsterSpec("HauntedShip", 63, 63, new string[] { "haunt" }),
            new Act1MonsterSpec("Inklet", 11, 17, new string[] { "swarm", "fragile" }),
            new Act1MonsterSpec("KinFollower", 58, 59, new string[] { "kin", "minion", "dance_buff" }),
            new Act1MonsterSpec("KinPriest", 190, 190, new string[] { "kin", "leader", "ritual", "debuff" }),
            new Act1MonsterSpec("LagavulinMatriarch", 222, 222, new string[] { "boss", "sleep", "shell", "debuff_window" }),
            new Act1MonsterSpec("LeafSlimeM", 32, 35, new string[] { "slime", "medium" }),
            new Act1MonsterSpec("LeafSlimeS", 11, 15, new string[] { "slime", "small" }),
            new Act1MonsterSpec("LivingFog", 80, 80, new string[] { "summoner", "bloat", "gas" }),
            new Act1MonsterSpec("Mawler", 72, 72, new string[] { "brute" }),
            new Act1MonsterSpec("MysteriousKnight", 101, 101, new string[] { "event_boss" }),
            new Act1MonsterSpec("Nibbit", 42, 46, new string[] { "swarm" }),
            new Act1MonsterSpec("PhantasmalGardener", 26, 31, new string[] { "elite", "enlarge", "skittish" }),
            new Act1MonsterSpec("PhrogParasite", 61, 64, new string[] { "elite", "infect", "multi_hit" }),
            new Act1MonsterSpec("PunchConstruct", 55, 55, new string[] { "construct", "artifact" }),
            new Act1MonsterSpec("Seapunk", 44, 46, new string[] { "punk", "ritual" }),
            new Act1MonsterSpec("SewerClam", 56, 56, new string[] { "clam", "block" }),
            new Act1MonsterSpec("ShrinkerBeetle", 38, 40, new string[] { "beetle", "shrink" }),
            new Act1MonsterSpec("SkulkingColony", 75, 75, new string[] { "elite", "inertia", "multi_hit" }),
            new Act1MonsterSpec("SlitheringStrangler", 53, 55, new string[] { "constrict", "leader" }),
            new Act1MonsterSpec("SludgeSpinner", 37, 39, new string[] { "spinner" }),
            new Act1MonsterSpec("SnappingJaxfruit", 31, 33, new string[] { "energy_orb", "debuff" }),
            new Act1MonsterSpec("SneakyGremlin", 10, 14, new string[] { "minion", "fragile", "tackle" }),
            new Act1MonsterSpec("SoulFysh", 211, 211, new string[] { "boss", "invisible", "intangible" }),
            new Act1MonsterSpec("TerrorEel", 140, 140, new string[] { "elite", "terror", "multi_hit", "stun" }),
            new Act1MonsterSpec("Toadpole", 21, 25, new string[] { "swarm" }),
            new Act1MonsterSpec("TrackerRubyRaider", 21, 25, new string[] { "raider", "hounds", "multi_hit" }),
            new Act1MonsterSpec("Tunneler", 87, 87, new string[] { "burrow", "stun", "block" }),
            new Act1MonsterSpec("TwigSlimeM", 26, 28, new string[] { "slime", "medium" }),
            new Act1MonsterSpec("TwigSlimeS", 7, 11, new string[] { "slime", "small" }),
            new Act1MonsterSpec("TwoTailedRat", 17, 21, new string[] { "swarm" }),
            new Act1MonsterSpec("Vantom", 173, 173, new string[] { "boss", "slippery", "wounds", "strength" }),
            new Act1MonsterSpec("VineShambler", 61, 61, new string[] { "vine" }),
            new Act1MonsterSpec("WaterfallGiant", 240, 240, new string[] { "boss", "ramp", "drain", "dps_race" }),
            new Act1MonsterSpec("Wriggler", 17, 21, new string[] { "spawned", "stunned", "minion" }),
        };

        public static int EncounterCount { get { return Encounters.Length; } }
        public static int MonsterCount { get { return Monsters.Length; } }

        public static Act1EncounterSpec FindEncounter(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            for (int i = 0; i < Encounters.Length; i++)
                if (string.Equals(Encounters[i].Encounter, name, StringComparison.Ordinal)) return Encounters[i];
            return null;
        }

        public static bool TryGetMonster(string name, out Act1MonsterSpec spec)
        {
            spec = null;
            if (string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < Monsters.Length; i++)
                if (string.Equals(Monsters[i].Name, name, StringComparison.Ordinal)) { spec = Monsters[i]; return true; }
            return false;
        }

        public static string MonsterTypeName(Creature c)
        {
            try
            {
                if (c == null || c.Monster == null) return null;
                return c.Monster.GetType().Name;
            }
            catch { return null; }
        }

        // =====================================================================================
        //  Reflection audit (ModelDb + both act generators + 9 direct event encounter types).
        // =====================================================================================
        public static Act1AuditResult Audit()
        {
            Act1AuditResult result = new Act1AuditResult();
            try
            {
                Assembly asm = typeof(EncounterModel).Assembly;
                Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
                if (dbType == null) { result.Error = "ModelDb type missing"; return result; }
                MethodInfo getByType = FindStaticOneArgTypeMethod(dbType, "Get");
                if (getByType == null) { result.Error = "ModelDb.Get(Type) not found"; return result; }
                if (!ModelDbContains(dbType, typeof(AbstractModel))) BootstrapModelDb(dbType, asm);

                // -- the two acts --
                string[] acts = new string[] {
                    "MegaCrit.Sts2.Core.Models.Acts.Overgrowth",
                    "MegaCrit.Sts2.Core.Models.Acts.Underdocks"
                };
                for (int a = 0; a < acts.Length; a++)
                {
                    Type actType = asm.GetType(acts[a]);
                    if (actType == null) { result.Error = acts[a] + " type missing"; return result; }
                    if (!ModelDbContains(dbType, actType)) BootstrapModelDb(dbType, asm);
                    object act = getByType.Invoke(null, new object[] { actType });
                    MethodInfo gen = actType.GetMethod("GenerateAllEncounters",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    IEnumerable encs = gen != null && act != null ? gen.Invoke(act, null) as IEnumerable : null;
                    if (encs == null) { result.Error = acts[a] + ".GenerateAllEncounters null"; return result; }
                    HashSet<string> groupMonsters = new HashSet<string>(StringComparer.Ordinal);
                    int groupCount = 0;
                    foreach (object e in encs)
                    {
                        if (e == null) continue;
                        groupCount++;
                        Type et = e.GetType();
                        if (FindEncounter(et.Name) == null) result.EncounterMismatch.Add(et.Name + " (not in registry)");
                        IEnumerable ms = GetValue(e, "AllPossibleMonsters") as IEnumerable;
                        if (ms == null) continue;
                        foreach (object mo in ms)
                        {
                            if (mo == null) continue;
                            string mn = mo.GetType().Name;
                            if (groupMonsters.Add(mn))
                            {
                                result.MonstersUnion.Add(mn);
                                Act1MonsterSpec msp;
                                if (!TryGetMonster(mn, out msp)) result.Unclassified.Add(mn);
                            }
                        }
                    }
                    if (a == 0) { result.OvergrowthEncounters = groupCount; result.OvergrowthMonsters = groupMonsters.Count; }
                    else { result.UnderdocksEncounters = groupCount; result.UnderdocksMonsters = groupMonsters.Count; }
                }

                // -- the 9 event / special encounters --
                HashSet<string> eventMonsters = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < Encounters.Length; i++)
                {
                    Act1EncounterSpec spec = Encounters[i];
                    if (spec.Group != GroupEvent) continue;
                    object inst = null;
                    Type et = FindTypeByName(asm, spec.Encounter);
                    if (et != null)
                    {
                        try { inst = getByType.Invoke(null, new object[] { et }); } catch { }
                        if (inst == null) try { inst = Activator.CreateInstance(et, true); } catch { }
                    }
                    if (inst == null) { result.EncounterMismatch.Add(spec.Encounter + " (event type/instance missing)"); continue; }
                    result.EventEncounters++;
                    IEnumerable ms = GetValue(inst, "AllPossibleMonsters") as IEnumerable;
                    if (ms == null) continue;
                    foreach (object mo in ms)
                    {
                        if (mo == null) continue;
                        string mn = mo.GetType().Name;
                        if (eventMonsters.Add(mn))
                        {
                            result.MonstersUnion.Add(mn);
                            Act1MonsterSpec msp;
                            if (!TryGetMonster(mn, out msp)) result.Unclassified.Add(mn);
                        }
                    }
                }
                result.EventMonsters = eventMonsters.Count;

                for (int i = 0; i < Monsters.Length; i++)
                    if (!result.MonstersUnion.Contains(Monsters[i].Name)) result.Missing.Add(Monsters[i].Name);
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                result.Error = inner.GetType().Name + ": " + inner.Message;
            }
            return result;
        }

        public static Act1AuditResult LastAudit;

        public static int FindUnclassifiedAct1Monsters(out string[] unclassified, out string[] missing)
        {
            Act1AuditResult r = Audit();
            unclassified = r.Unclassified.ToArray();
            missing = r.Missing.ToArray();
            LastAudit = r;
            return unclassified.Length;
        }

        private static object GetValue(object o, string name)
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

        private static Type FindTypeByName(Assembly asm, string name)
        {
            Type[] all = asm.GetTypes();
            for (int i = 0; i < all.Length; i++) if (all[i] != null && all[i].Name == name) return all[i];
            return null;
        }

        private static bool ModelDbContains(Type dbType, Type modelType)
        {
            try
            {
                MethodInfo m = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (m == null) return false;
                object v = m.Invoke(null, new object[] { modelType });
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static void BootstrapModelDb(Type dbType, Assembly asm)
        {
            try
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                List<Type> subtypes = new List<Type>();
                foreach (Type t in asm.GetTypes())
                {
                    if (t == null || t.IsAbstract || abstractModel == null) continue;
                    if (abstractModel.IsAssignableFrom(t)) subtypes.Add(t);
                }
                MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init != null) init.Invoke(null, new object[] { subtypes.ToArray() });
            }
            catch { }
        }

        private static MethodInfo FindStaticOneArgTypeMethod(Type type, string name)
        {
            foreach (MethodInfo mi in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (mi.Name != name || mi.IsGenericMethod) continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Type)) return mi;
            }
            return null;
        }
    }

    // =========================================================================================
    //  Pure maths - Godot-free, unit-testable.
    // =========================================================================================
    public static class Act1Mechanics
    {
        public const string KinPriest = "KinPriest";
        public const string KinFollower = "KinFollower";
        public const string AssassinRaider = "AssassinRubyRaider";
        public const string CrossbowRaider = "CrossbowRubyRaider";
        public const string TrackerRaider = "TrackerRubyRaider";
        public const string AxeRaider = "AxeRubyRaider";
        public const string BruteRaider = "BruteRubyRaider";
        public const string GasBomb = "GasBomb";
        public const string LivingFog = "LivingFog";
        public const string SlitheringStrangler = "SlitheringStrangler";
        public const string SnappingJaxfruit = "SnappingJaxfruit";
        public const string PhrogParasite = "PhrogParasite";
        public const string Wriggler = "Wriggler";
        public const string GremlinMerc = "GremlinMerc";
        public const string FatGremlin = "FatGremlin";
        public const string SneakyGremlin = "SneakyGremlin";
        public const string CalcifiedCultist = "CalcifiedCultist";
        public const string DampCultist = "DampCultist";

        // -- TheKin (#5.189) --
        // Directive order is explicit: first KinFollower (wounded / highest Strength first),
        // then the second follower, and the priest LAST. The old #5.181 ladder went priest-first;
        // #5.189 supersedes it and the live scorer now follows the directive.
        public static double KinFocusBonus(string target, int followersAlive, bool priestAlive,
            double targetHpRatio, int targetStrength, bool aoe, bool lethal)
        {
            if (aoe) return 6.0;
            if (target == KinFollower)
            {
                double bonus = followersAlive >= 2 ? 26.0 : 20.0;
                if (targetHpRatio <= 0.35) bonus += 10.0;            // secure the wounded one
                if (targetStrength > 0) bonus += Math.Min(8.0, targetStrength * 1.5);
                if (lethal) bonus += 12.0;
                return bonus;
            }
            if (target == KinPriest)
            {
                if (!priestAlive) return 0.0;
                // Priest is the last target: switching to it while a follower lives is a mistake.
                return followersAlive > 0 ? -8.0 : 18.0;
            }
            return 0.0;
        }

        // -- FlyconidNormal (#5.189): commit to one body, never split light hits --
        public static double FlyconidFocusBonus(string target, bool isFocused, bool lethal, bool aoe)
        {
            if (aoe) return 5.0;
            if (target != "Flyconid" && target != "LeafSlimeM" && target != "TwigSlimeM"
                && target != "LeafSlimeS" && target != "TwigSlimeS") return 0.0;
            double bonus = isFocused ? 9.0 : -5.0;
            if (lethal) bonus += 14.0;
            if (target == "Flyconid") bonus += 3.0;                  // spore debuffer is the threat
            return bonus;
        }

        // -- CultistsNormal (#5.189): race + leftmost focus --
        public static double CultistFocusBonus(string target, bool isLeftmost, int ritualStacks,
            bool aoe, bool lethal)
        {
            double bonus = Math.Min(30.0, 2.4 * Math.Max(0, ritualStacks) + 2.0);
            if (aoe) bonus += 10.0;
            if (lethal) bonus += 22.0;
            if (isLeftmost) bonus += 14.0;                            // kill the front one first
            else if (!aoe) bonus -= 8.0;
            return bonus;
        }

        // -- GremlinMerc --
        public static double GremlinFocusBonus(string target)
        {
            if (target == SneakyGremlin) return 30.0;
            if (target == FatGremlin) return 26.0;
            if (target == GremlinMerc) return 8.0;
            return 0.0;
        }

        // -- Cultists (Ritual / Incantation scaling) --
        public static double CultistRitualBonus(int incantationStacks, bool aoe, bool lethal)
        {
            double bonus = Math.Min(30.0, 2.4 * Math.Max(0, incantationStacks) + 0.25 * 8.0);
            if (aoe) bonus += 10.0;
            if (lethal) bonus += 22.0;
            return bonus;
        }

        // -- PhrogParasite --
        public static double PhrogFocusBonus(string target, bool parasiteAlive, bool wrigglerStunned, bool lethal)
        {
            if (target == PhrogParasite && parasiteAlive) return 32.0;
            if (target == Wriggler)
            {
                if (lethal) return 24.0;
                return wrigglerStunned ? -14.0 : 4.0;   // don't wake a stunned wriggler early
            }
            return 0.0;
        }

        // -- RubyRaiders --
        public static double RaiderFocusBonus(string target, bool crossbowReloaded, bool lethal)
        {
            double bonus = 0.0;
            if (target == AssassinRaider) bonus = 36.0;
            else if (target == CrossbowRaider) bonus = crossbowReloaded ? 30.0 : 18.0;
            else if (target == TrackerRaider) bonus = 24.0;
            else if (target == BruteRaider) bonus = 20.0;
            else if (target == AxeRaider) bonus = 14.0;
            if (lethal) bonus += 10.0;
            return bonus;
        }

        // -- LivingFog / GasBomb --
        public static double GasBombUrgency(bool bombAlive, bool aoe, bool lethal)
        {
            if (!bombAlive) return 0.0;
            double bonus = 38.0;                     // 7 HP bomb, explodes for a big hit
            if (lethal) bonus += 20.0;
            if (aoe) bonus += 12.0;
            return bonus;
        }

        public static double StranglerFocusBonus(bool leaderAlive)
        {
            return leaderAlive ? 24.0 : 0.0;
        }

        public static double JaxfruitFocusBonus(bool orbActive)
        {
            return orbActive ? 22.0 : 10.0;
        }

        // -- Boss / elite windows --
        public static double LagavulinPhaseBonus(bool awake, bool shellAwake, bool isPowerOrSkill, bool isAttack,
            int debuffStacks)
        {
            if (!awake && isPowerOrSkill) return 20.0;              // free setup while sleeping
            if (!awake && isAttack && shellAwake) return -12.0;     // chip into the shell is wasted
            if (awake && isAttack) return 12.0;
            if (debuffStacks > 0 && isPowerOrSkill) return Math.Min(18.0, 4.0 * debuffStacks);
            return 0.0;
        }

        public static double CeremonialStunBonus(bool stunned, bool secondPhase, bool bigAttack)
        {
            double bonus = 0.0;
            if (stunned && bigAttack) bonus += 34.0;
            if (secondPhase && bigAttack) bonus += 10.0;
            return bonus;
        }

        public static double VantomSlipperyPenalty(bool slippery, bool multiHit, int woundsInDeck)
        {
            double penalty = 0.0;
            if (slippery && !multiHit) penalty -= 18.0;
            if (slippery && multiHit) penalty += 8.0;
            if (woundsInDeck > 0) penalty -= Math.Min(14.0, 2.5 * woundsInDeck);
            return penalty;
        }

        public static double WaterfallRampBonus(int pressureStacks, bool lethalWindow, bool bigAttack)
        {
            double bonus = Math.Min(36.0, 2.8 * Math.Max(0, pressureStacks) + 6.0);
            if (lethalWindow && bigAttack) bonus += 16.0;
            return bonus;
        }

        public static double SoulFyshInvisibleBonus(bool invisible, bool aoe, bool targetedAttack)
        {
            if (!invisible) return 0.0;
            if (aoe) return 12.0;
            if (targetedAttack) return -24.0;
            return 0.0;
        }

        public static double TerrorEelBonus(bool terrorActive, bool multiHitMitigation, bool isBlock)
        {
            double bonus = 0.0;
            if (terrorActive && isBlock) bonus += 14.0;
            if (multiHitMitigation && isBlock) bonus += 10.0;
            return bonus;
        }

        public static double SkulkingInertiaBonus(int strengthGain, bool bigAttack)
        {
            double bonus = Math.Min(30.0, 3.0 * Math.Max(0, strengthGain) + 6.0);
            if (bigAttack) bonus += 8.0;
            return bonus;
        }

        public static double GardenerEnlargeBonus(int enlargeTriggers, bool killable)
        {
            double bonus = Math.Min(28.0, 4.0 * Math.Max(0, enlargeTriggers) + 6.0);
            if (killable) bonus += 18.0;
            return bonus;
        }

        // -- Event bosses / special --
        public static double FakeMerchantBonus(bool enraged, bool spewWindow, bool bigAttack)
        {
            double bonus = 0.0;
            if (enraged && bigAttack) bonus += 26.0;
            if (spewWindow) bonus += 10.0;
            return bonus;
        }

        public static double ArchitectSurvivalBonus(int incomingDamage, bool isBlock, bool isHeal)
        {
            if (isBlock || isHeal) return Math.Min(40.0, 2.5 * Math.Max(0, incomingDamage));
            return 0.0;
        }

        public static double DummyRaceBonus(int dummyMaxHp, double availableDamage, bool isAttack)
        {
            if (!isAttack || dummyMaxHp <= 0) return 0.0;
            double turns = dummyMaxHp / Math.Max(1.0, availableDamage);
            return 6.0 + Math.Min(24.0, 8.0 * (4.0 - Math.Min(4.0, turns)));
        }
    }

    /// <summary>Live-board Act-1 scoring; all reads reflection-safe and fail-open.</summary>
    public static class Act1Semantics
    {
        public static double ScoreTargetPriority(MegaCrit.Sts2.Core.Combat.CombatState cs,
            Creature target, CardModel card, double effDamage)
        {
            if (target == null) return 0.0;
            try
            {
                string tgt = Act1EncounterRegistry.MonsterTypeName(target);
                if (string.IsNullOrEmpty(tgt)) return 0.0;
                bool aoe = IsAoe(card);
                bool isAttack = false;
                try { isAttack = card != null && card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack; } catch { }
                bool lethal = IsLethalAttack(card, effDamage, target);
                List<string> living = LivingEnemyNames(cs);
                double adj = 0.0;

                // -- TheKin (#5.189): followers first (wounded / high-Strength), priest LAST --
                if (living.Contains(Act1Mechanics.KinPriest) || living.Contains(Act1Mechanics.KinFollower))
                {
                    int followersAlive = CountAlive(cs, Act1Mechanics.KinFollower);
                    int strength = SafePower(target, "STRENGTH", "StrengthPower");
                    double hpRatio = target != null ? (double)SafeHp(target) / Math.Max(1, SafeMaxHp(target)) : 1.0;
                    adj += Act1Mechanics.KinFocusBonus(tgt, followersAlive,
                        living.Contains(Act1Mechanics.KinPriest), hpRatio, strength, aoe, lethal);
                }

                if (living.Contains(Act1Mechanics.GremlinMerc) || living.Contains(Act1Mechanics.FatGremlin)
                    || living.Contains(Act1Mechanics.SneakyGremlin))
                    adj += Act1Mechanics.GremlinFocusBonus(tgt);

                // -- CultistsNormal (#5.189): race + leftmost focus --
                if (living.Contains(Act1Mechanics.CalcifiedCultist) || living.Contains(Act1Mechanics.DampCultist))
                {
                    if (tgt == Act1Mechanics.CalcifiedCultist || tgt == Act1Mechanics.DampCultist)
                    {
                        bool leftmost = IsLeftmostAlive(cs, target);
                        adj += Act1Mechanics.CultistFocusBonus(tgt, leftmost,
                            SafePower(target, "RITUAL_POWER", "RitualPower"), aoe, lethal);
                    }
                }

                // -- FlyconidNormal (#5.189): strict single-target focus --
                if (living.Contains("Flyconid"))
                {
                    bool focused = IsLowestEffectiveHp(cs, target);
                    adj += Act1Mechanics.FlyconidFocusBonus(tgt, focused, lethal, aoe);
                }

                // -- Generic multi-enemy single-target discipline (#5.189 Task 3.9/3.5) --
                // Only when no dedicated ladder already owns target choice; otherwise the two
                // heuristics would fight (e.g. PhrogParasite vs a low-HP stunned Wriggler).
                bool dedicatedLadder = living.Contains(Act1Mechanics.KinPriest) || living.Contains(Act1Mechanics.KinFollower)
                    || living.Contains(Act1Mechanics.CalcifiedCultist) || living.Contains(Act1Mechanics.DampCultist)
                    || living.Contains(Act1Mechanics.PhrogParasite) || living.Contains(Act1Mechanics.GasBomb)
                    || IsRaiderFight(living) || living.Contains("Flyconid")
                    || living.Contains("PhantasmalGardener") || living.Contains("GremlinMerc")
                    || living.Contains(Act1Mechanics.FatGremlin) || living.Contains(Act1Mechanics.SneakyGremlin)
                    || living.Contains("SlitheringStrangler");
                if (!dedicatedLadder && isAttack && !aoe && target != null && CountLivingEnemies(cs) >= 2)
                {
                    adj += Act1CombatPolicy5_189.FocusFireAdjustment(true, false,
                        IsLowestEffectiveHp(cs, target), SafeHp(target) < SafeMaxHp(target),
                        (double)SafeHp(target) / Math.Max(1, SafeMaxHp(target)), lethal);
                }

                if (living.Contains(Act1Mechanics.PhrogParasite))
                {
                    bool stunned = living.Contains(Act1Mechanics.Wriggler) && SafePower(FindCreature(cs, Act1Mechanics.Wriggler), "STUNNED", "StunnedPower") > 0;
                    adj += Act1Mechanics.PhrogFocusBonus(tgt, true, stunned, lethal);
                }

                if (IsRaiderFight(living))
                    adj += Act1Mechanics.RaiderFocusBonus(tgt,
                        HasPower(FindCreature(cs, Act1Mechanics.CrossbowRaider), "RELOADED", "ReloadPower"), lethal);

                if (living.Contains(Act1Mechanics.GasBomb))
                    adj += Act1Mechanics.GasBombUrgency(true, aoe, lethal);

                if (living.Contains(Act1Mechanics.SlitheringStrangler) && tgt == Act1Mechanics.SlitheringStrangler)
                    adj += Act1Mechanics.StranglerFocusBonus(true);

                if (tgt == Act1Mechanics.SnappingJaxfruit)
                    adj += Act1Mechanics.JaxfruitFocusBonus(HasPower(target, "ENERGY_ORB", "EnergyOrbPower"));

                return adj;
            }
            catch { return 0.0; }
        }

        /// <summary>Act-1 target/card score delta. Positive = better play.</summary>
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
                bool bigAttack = isAttack && effDamage >= 18.0;
                if (hits <= 0) hits = 1;

                double adj = ScoreTargetPriority(cs, target, card, effDamage);
                List<string> living = LivingEnemyNames(cs);
                string tgt = target != null ? Act1EncounterRegistry.MonsterTypeName(target) : null;
                string mapKind = CurrentMapKind();

                // -- #5.189 Task 1: map tilt inside combat (Overgrowth presses, Underdocks mitigates)
                adj += Act1CombatPolicy5_189.MapCombatBias(mapKind, isAttack, effDamage, effBlock);

                // -- Lagavulin / BygoneEffigy sleep windows (#5.189 rewrite) --
                // ASLEEP_POWER is removed by ANY unblocked damage (IL: AsleepPower.AfterDamageReceived
                // compares DamageResult.UnblockedDamage != 0), so a small chip attack is worse than a
                // Power/Skill. Only a real burst (or a kill) may wake the sleeper.
                bool sleeper = living.Contains("LagavulinMatriarch") || living.Contains("BygoneEffigy");
                if (sleeper)
                {
                    Creature boss = FindCreature(cs, "LagavulinMatriarch") ?? FindCreature(cs, "BygoneEffigy");
                    bool asleep = SafePower(boss, "ASLEEP_POWER", "AsleepPower") > 0;
                    bool awake = SafeBool(boss != null ? boss.Monster : null, "IsAwake") || SafePower(boss, "AWAKE", "AwakePower") > 0;
                    // The model flag is authoritative too: `_isAwake == false` with no AwakePower
                    // means the boss is still in its sleep phase even if the power was already read.
                    if (!awake) asleep = true;
                    bool shell = SafeBool(boss != null ? boss.Monster : null, "IsShellAwake");
                    bool killable = boss != null && effDamage >= SafeHp(boss) + SafeBlock(boss);
                    if (asleep && !awake)
                    {
                        double burst = Act1StrategyLive5_189.EstimateHandBurst(actor, ActorEnergy(actor));
                        adj += Act1CombatPolicy5_189.SleepWindowAdjustment(true, isAttack, isPower || isSkill,
                            burst, SafeHp(boss), killable);
                        if (isAttack && shell && !killable) adj -= 8.0;   // chip into the shell is wasted
                    }
                    else
                    {
                        int debuffs = SafePower(actor != null ? actor.Creature : null, "WEAK", "WeakPower")
                            + SafePower(actor != null ? actor.Creature : null, "FRAIL", "FrailPower");
                        adj += Act1Mechanics.LagavulinPhaseBonus(true, shell, isPower || isSkill, isAttack, debuffs);
                    }
                }

                // -- #5.189 Task 3.3: WaterfallGiant / Byrdonis race mode --
                // WaterfallGiant escalates PressureGun into SteamEruption (max buildup 6), Byrdonis
                // adds Peck xN + Swoop. Both are lost by turn count, so damage outranks chip block.
                if (living.Contains("WaterfallGiant") || living.Contains("Byrdonis"))
                    adj += Act1CombatPolicy5_189.RaceModeAdjustment(true, isAttack, effDamage, effBlock);

                // -- CeremonialBeast PLOW_POWER stun line (#5.189) --
                // IL: PlowPower.AfterDamageReceived stuns when CurrentHp <= Power.Amount after an
                // unblocked hit. If this card crosses the line with no follow-up damage and the draw
                // pile can punish the stun next turn, hold one point above the threshold.
                if (living.Contains("CeremonialBeast"))
                {
                    Creature beast = FindCreature(cs, "CeremonialBeast");
                    bool stunned = SafeBool(beast != null ? beast.Monster : null, "IsStunnedByPlowRemoval") || SafePower(beast, "STUNNED", "StunnedPower") > 0;
                    bool second = SafeBool(beast != null ? beast.Monster : null, "IsInSecondPhase");
                    adj += Act1Mechanics.CeremonialStunBonus(stunned, second, bigAttack);
                    if (!stunned && beast != null)
                    {
                        int plow = SafePower(beast, "PLOW_POWER", "PlowPower");
                        int distance = plow > 0 ? SafeHp(beast) - plow : 0;
                        bool killNow = effDamage >= SafeHp(beast) + SafeBlock(beast);
                        bool damageLeft = HandHasAttackAfter(actor, card, ActorEnergy(actor) - cost);
                        bool nextBurst = Act1StrategyLive5_189.DrawPileHasBurst(actor, 5, 18.0);
                        adj += Act1CombatPolicy5_189.StunLineAdjustment(distance, effDamage, killNow,
                            damageLeft, nextBurst, isAttack);
                    }
                }

                // -- #5.189 Task 3.4: TerrorEel SHRIEK_POWER stun line --
                if (living.Contains("TerrorEel"))
                {
                    Creature eel = FindCreature(cs, "TerrorEel");
                    adj += Act1Mechanics.TerrorEelBonus(
                        SafePower(eel, "TERROR", "TerrorPower") > 0, hits >= 2, isSkill && effBlock > 0);
                    if (eel != null)
                    {
                        int shriek = SafePower(eel, "SHRIEK_POWER", "ShriekPower");
                        int distance = shriek > 0 ? SafeHp(eel) - shriek : 0;
                        bool killNow = effDamage >= SafeHp(eel) + SafeBlock(eel);
                        bool damageLeft = HandHasAttackAfter(actor, card, ActorEnergy(actor) - cost);
                        bool nextBurst = Act1StrategyLive5_189.DrawPileHasBurst(actor, 5, 18.0);
                        adj += Act1CombatPolicy5_189.StunLineAdjustment(distance, effDamage, killNow,
                            damageLeft, nextBurst, isAttack);
                    }
                }

                // -- Vantom: Slippery + Dismember wounds (#5.189 re-check with exact entry id) --
                if (living.Contains("Vantom"))
                {
                    Creature vantom = FindCreature(cs, "Vantom");
                    bool slippery = SafePower(vantom, "SLIPPERY_POWER", "SlipperyPower") > 0;
                    int wounds = CountWounds(actor);
                    adj += Act1Mechanics.VantomSlipperyPenalty(slippery, hits >= 2, wounds);
                    if (slippery && hits >= 2)
                    {
                        // Every landed hit consumes exactly one stack, so cheap multi-hit cards are
                        // the efficient strippers even when their printed damage is tiny.
                        adj += cost <= 1 ? 6.0 : 2.0;
                    }
                }

                // -- WaterfallGiant ramp --
                if (living.Contains("WaterfallGiant"))
                {
                    Creature giant = FindCreature(cs, "WaterfallGiant");
                    int pressure = SafePower(giant, "PRESSURIZE", "PressurizePower") + SafePower(giant, "STEAM", "SteamPower");
                    bool lethal = target != null && effDamage >= SafeHp(target);
                    adj += Act1Mechanics.WaterfallRampBonus(pressure, lethal, bigAttack);
                }

                // -- SoulFysh invisible phase + CARD.BECKON (#5.189) --
                if (living.Contains("SoulFysh"))
                {
                    Creature fish = FindCreature(cs, "SoulFysh");
                    bool invisible = SafeBool(fish != null ? fish.Monster : null, "IsInvisible");
                    bool aoe = IsAoe(card);
                    adj += Act1Mechanics.SoulFyshInvisibleBonus(invisible, aoe, isAttack && target != null && !aoe);

                    // BECKON: 6 unblockable HP at end of turn (Beckon.OnTurnEndInHand). With no
                    // Dexterity a 5-Block Defend cannot pay for it, so clearing the Beckon wins.
                    bool isBeckon = idUpper != null && idUpper == "BECKON";
                    bool handBeckon = HandHasBeckon(actor);
                    if (isBeckon || handBeckon)
                    {
                        int dex = SafePower(actor != null ? actor.Creature : null, "DEXTERITY", "DexterityPower");
                        adj += Act1CombatPolicy5_189.BeckonAdjustment(isBeckon, handBeckon,
                            isSkill && effBlock > 0, dex, effBlock);
                    }
                    // While invisible only AoE connects; avoid burning the big single-target hit.
                    if (invisible && isAttack && !aoe) adj -= 10.0;
                }

                // -- SkulkingColony / Gardener (multi-hit + scaling + SKITTISH_POWER) --
                if (living.Contains("SkulkingColony"))
                    adj += Act1Mechanics.SkulkingInertiaBonus(
                        SafePower(FindCreature(cs, "SkulkingColony"), "INERTIA", "InertiaStrengthPower"), bigAttack);
                if (living.Contains("PhantasmalGardener"))
                {
                    Creature g = FindCreature(cs, "PhantasmalGardener");
                    bool killable = target != null && effDamage >= SafeHp(target) + SafeBlock(target);
                    // SkittishPower.AfterAttack grants Block once per turn per gardener: splitting
                    // light hits re-arms it, so AoE and finishing kills are premium.
                    int skittish = SafePower(target, "SKITTISH_POWER", "SkittishPower");
                    adj += Act1Mechanics.GardenerEnlargeBonus(
                        SafePower(g, "ENLARGE", "EnlargePower"), killable);
                    adj += Act1CombatPolicy5_189.GardenerAdjustment(killable, IsAoe(card),
                        target != null ? (double)SafeHp(target) / Math.Max(1, SafeMaxHp(target)) : 1.0,
                        skittish > 0);
                }

                // -- #5.189 Task 3.10: ARTIFACT_POWER must be stripped by a cheap debuff first --
                if (target != null)
                {
                    int artifact = SafePower(target, "ARTIFACT_POWER", "ArtifactPower");
                    if (artifact > 0)
                    {
                        bool appliesDebuff = CardAppliesDebuff(card, idUpper);
                        if (appliesDebuff)
                            adj += Act1CombatPolicy5_189.ArtifactStripAdjustment(artifact, true,
                                IsCoreDebuff(idUpper), cost, effDamage);
                    }
                }

                // -- #5.189 Task 3.8: SLOW_POWER ordering (BygoneEffigy) --
                if (target != null && EnemyHasSlowPower(target) && isAttack)
                    adj += Act1CombatPolicy5_189.SlowOrderAdjustment(effDamage, sim != null ? sim.SimCardsPlayedThisTurn : 0);

                // -- #5.189 Task 3.5: THE_KIN - Weak goes to the highest-intent survivor --
                if (target != null && isSkill && CardAppliesDebuff(card, idUpper)
                    && (idUpper != null && idUpper.IndexOf("WEAK", StringComparison.Ordinal) >= 0))
                {
                    bool highest = IsHighestIntentEnemy(cs, target, actor);
                    int incoming = (int)Math.Max(0.0, LearnedValueStore.GetEnemyIntentIncoming(cs, target, actor));
                    adj += Act1CombatPolicy5_189.WeakToHighestIntentAdjustment(true, highest, incoming);
                }

                // -- Event bosses --
                if (living.Contains("FakeMerchantMonster"))
                {
                    Creature merchant = FindCreature(cs, "FakeMerchantMonster");
                    adj += Act1Mechanics.FakeMerchantBonus(
                        SafePower(merchant, "ENRAGED", "EnragePower") > 0, hits >= 2 && SafePower(merchant, "SPEW", "SpewCoinsPower") > 0, bigAttack);
                }
                if (living.Contains("Architect"))
                    adj += Act1Mechanics.ArchitectSurvivalBonus(IncomingDamageEstimate(cs), isSkill && effBlock > 0, idUpper != null && idUpper.Contains("HEAL"));
                if (living.Contains("BattleFriendV1") || living.Contains("BattleFriendV2") || living.Contains("BattleFriendV3"))
                {
                    string dummy = living.Contains("BattleFriendV3") ? "BattleFriendV3"
                                 : living.Contains("BattleFriendV2") ? "BattleFriendV2" : "BattleFriendV1";
                    Creature d = FindCreature(cs, dummy);
                    adj += Act1Mechanics.DummyRaceBonus(SafeMaxHp(d), effDamage, isAttack);
                }

                return adj;
            }
            catch { return 0.0; }
        }

        public static void ApplyCardPlayToSim(LearnedValueStore.SimCombatOverlay next, Player actor, CardModel card,
            Creature target, int hits, bool allEnemies, MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            // Act-1 has no per-card bookkeeping state in SimCombatOverlay beyond the existing
            // Act-2/Act-3 counters; this hook exists for symmetry and future extension.
        }

        // =====================================================================================
        //  Reflection-safe readers
        // =====================================================================================
        private static object _mapKindAct;
        private static string _mapKindValue = Act1MapKind5_189.Unknown;
        private static long _mapKindStampMsec;

        /// <summary>Act-1 map kind, cached per live ActModel instance (2s TTL for phase swaps).</summary>
        private static string CurrentMapKind()
        {
            try
            {
                object rs = FlowCoordinator.GetRunState();
                object act = null;
                try
                {
                    PropertyInfo p = rs != null ? rs.GetType().GetProperty("Act",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                    if (p != null) act = p.GetValue(rs, null);
                }
                catch { }
                long now = (long)(uint)Environment.TickCount;
                if (act != null && ReferenceEquals(act, _mapKindAct) && now - _mapKindStampMsec < 2000)
                    return _mapKindValue;
                if (act != null)
                {
                    bool actChanged = !ReferenceEquals(act, _mapKindAct);
                    string newKind = Act1StrategyLive5_189.ReadMapKind(rs);
                    bool kindChanged = actChanged || !string.Equals(newKind, _mapKindValue, StringComparison.Ordinal);
                    _mapKindAct = act;
                    _mapKindValue = newKind;
                    _mapKindStampMsec = now;
                    if (kindChanged)
                    {
                        try
                        {
                            BattleTraceRecorder.SafePrint("[AiTeammate][Act1] map-kind=" + _mapKindValue
                                + " boss=" + Act1StrategyLive5_189.ReadBossId(rs)
                                + " draft-tilt=" + _mapKindValue);
                        }
                        catch { }
                    }
                }
                return _mapKindValue;
            }
            catch { return Act1MapKind5_189.Unknown; }
        }

        public static string CurrentMapKindForTests() { return _mapKindValue; }

        private static int ActorEnergy(Player actor)
        {
            try
            {
                if (actor == null || actor.PlayerCombatState == null) return 0;
                return Math.Max(0, actor.PlayerCombatState.Energy);
            }
            catch { return 0; }
        }

        /// <summary>True when another Attack in hand can still be paid for after this one.</summary>
        private static bool HandHasAttackAfter(Player actor, CardModel played, int energyLeft)
        {
            try
            {
                if (actor == null || actor.PlayerCombatState == null || actor.PlayerCombatState.Hand == null) return false;
                var hand = actor.PlayerCombatState.Hand.Cards;
                if (hand == null) return false;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null || c == played) continue;
                    if (c.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack) continue;
                    int cc = 1;
                    try { cc = Math.Max(0, c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All)); } catch { }
                    if (cc <= energyLeft) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool HandHasBeckon(Player actor)
        {
            try
            {
                if (actor == null || actor.PlayerCombatState == null || actor.PlayerCombatState.Hand == null) return false;
                var hand = actor.PlayerCombatState.Hand.Cards;
                if (hand == null) return false;
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null || c.Id == null) continue;
                    if (string.Equals(c.Id.Entry, "BECKON", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Verified debuff carriers: Weak / Vulnerable / Strength-down / Frail style.</summary>
        private static bool CardAppliesDebuff(CardModel card, string idUpper)
        {
            if (card == null) return false;
            string u = idUpper ?? "";
            if (u.IndexOf("WEAK", StringComparison.Ordinal) >= 0 || u.IndexOf("VULNERABLE", StringComparison.Ordinal) >= 0
                || u.IndexOf("BASH", StringComparison.Ordinal) >= 0 || u.IndexOf("UPPERCUT", StringComparison.Ordinal) >= 0
                || u.IndexOf("DISARM", StringComparison.Ordinal) >= 0 || u.IndexOf("SHRINK", StringComparison.Ordinal) >= 0
                || u.IndexOf("TERROR", StringComparison.Ordinal) >= 0 || u.IndexOf("MALAISE", StringComparison.Ordinal) >= 0
                || u.IndexOf("SUPPRESS", StringComparison.Ordinal) >= 0 || u.IndexOf("DEBILITATE", StringComparison.Ordinal) >= 0
                || u.IndexOf("FEAR", StringComparison.Ordinal) >= 0 || u.IndexOf("PUTREFY", StringComparison.Ordinal) >= 0)
                return true;
            try
            {
                if (card.DynamicVars != null)
                {
                    foreach (string k in card.DynamicVars.Keys)
                    {
                        if (string.IsNullOrEmpty(k)) continue;
                        if (k.IndexOf("WeakPower", StringComparison.OrdinalIgnoreCase) >= 0
                            || k.IndexOf("VulnerablePower", StringComparison.OrdinalIgnoreCase) >= 0
                            || k.IndexOf("FrailPower", StringComparison.OrdinalIgnoreCase) >= 0
                            || k.IndexOf("StrengthLoss", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            try { if (card.DynamicVars[k].BaseValue > 0) return true; } catch { return true; }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Core = the debuff we actually want to land (Vulnerable / Weak / big Strength down).</summary>
        private static bool IsCoreDebuff(string idUpper)
        {
            string u = idUpper ?? "";
            return u.IndexOf("VULNERABLE", StringComparison.Ordinal) >= 0 || u.IndexOf("BASH", StringComparison.Ordinal) >= 0
                || u.IndexOf("UPPERCUT", StringComparison.Ordinal) >= 0 || u.IndexOf("TERROR", StringComparison.Ordinal) >= 0
                || u.IndexOf("WEAK", StringComparison.Ordinal) >= 0 || u.IndexOf("DISARM", StringComparison.Ordinal) >= 0
                || u.IndexOf("SHRINK", StringComparison.Ordinal) >= 0;
        }

        private static int CountAlive(MegaCrit.Sts2.Core.Combat.CombatState cs, string monsterName)
        {
            try
            {
                if (cs == null || cs.Enemies == null) return 0;
                int n = 0;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    if (string.Equals(Act1EncounterRegistry.MonsterTypeName(c), monsterName, StringComparison.Ordinal)) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        private static int CountLivingEnemies(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            try
            {
                if (cs == null || cs.Enemies == null) return 0;
                int n = 0;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c != null && c.IsAlive) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>First living enemy in board order (the game's own left-to-right slot order).</summary>
        private static bool IsLeftmostAlive(MegaCrit.Sts2.Core.Combat.CombatState cs, Creature target)
        {
            try
            {
                if (cs == null || cs.Enemies == null || target == null) return false;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    return ReferenceEquals(c, target);
                }
            }
            catch { }
            return false;
        }

        /// <summary>Enemy whose telegraphed hit hurts the most this turn.</summary>
        private static bool IsHighestIntentEnemy(MegaCrit.Sts2.Core.Combat.CombatState cs, Creature target, Player actor)
        {
            try
            {
                if (cs == null || cs.Enemies == null || target == null) return false;
                double best = -1.0;
                Creature bestC = null;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    double inc = LearnedValueStore.GetEnemyIntentIncoming(cs, c, actor);
                    if (inc > best) { best = inc; bestC = c; }
                }
                return bestC != null && ReferenceEquals(bestC, target);
            }
            catch { return false; }
        }

        private static bool IsLowestEffectiveHp(MegaCrit.Sts2.Core.Combat.CombatState cs, Creature target)        {
            try
            {
                if (cs == null || cs.Enemies == null || target == null) return false;
                int best = int.MaxValue;
                Creature bestC = null;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    int eff = SafeHp(c) + SafeBlock(c);
                    if (eff < best) { best = eff; bestC = c; }
                }
                return bestC != null && ReferenceEquals(bestC, target);
            }
            catch { return false; }
        }

        private static bool EnemyHasSlowPower(Creature c)
        {
            return LearnedValueStore.EnemyHasSlowPower(c);
        }

        private static bool IsAoe(CardModel card)
        {
            try { return card != null && card.TargetType == MegaCrit.Sts2.Core.Entities.Cards.TargetType.AllEnemies; }
            catch { return false; }
        }

        private static bool IsLethalAttack(CardModel card, double effDamage, Creature target)
        {
            try
            {
                return card != null && card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack
                    && effDamage >= SafeHp(target) + SafeBlock(target);
            }
            catch { return false; }
        }

        private static bool IsRaiderFight(List<string> living)
        {
            return living.Contains(Act1Mechanics.AssassinRaider) || living.Contains(Act1Mechanics.CrossbowRaider)
                || living.Contains(Act1Mechanics.TrackerRaider) || living.Contains(Act1Mechanics.AxeRaider)
                || living.Contains(Act1Mechanics.BruteRaider);
        }

        private static List<string> LivingEnemyNames(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            var names = new List<string>();
            try
            {
                if (cs == null) return names;
                IEnumerable enemies = cs.Enemies;
                if (enemies == null) return names;
                foreach (object e in enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    string n = Act1EncounterRegistry.MonsterTypeName(c);
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
            }
            catch { }
            return names;
        }

        private static Creature FindCreature(MegaCrit.Sts2.Core.Combat.CombatState cs, string name)
        {
            try
            {
                if (cs == null || string.IsNullOrEmpty(name)) return null;
                IEnumerable enemies = cs.Enemies;
                if (enemies == null) return null;
                foreach (object e in enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    if (name == Act1EncounterRegistry.MonsterTypeName(c)) return c;
                }
            }
            catch { }
            return null;
        }

        private static bool SafeBool(object o, string prop)
        {
            if (o == null) return false;
            try
            {
                // GetProperty(name, Public|NonPublic) throws AmbiguousMatchException when a model
                // declares both a public and a private property of the same name (Lagavulin's
                // IsAwake does). Enumerate and take the first readable bool instead.
                PropertyInfo[] props = o.GetType().GetProperties(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < props.Length; i++)
                {
                    if (!string.Equals(props[i].Name, prop, StringComparison.Ordinal)) continue;
                    try
                    {
                        object v = props[i].GetValue(o, null);
                        if (v is bool) return (bool)v;
                    }
                    catch { }
                }
            }
            catch { }
            string[] fields = new string[] { prop, "<" + prop + ">k__BackingField" };
            for (int i = 0; i < fields.Length; i++)
            {
                try
                {
                    FieldInfo f = o.GetType().GetField(fields[i],
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null) { object v = f.GetValue(o); if (v is bool) return (bool)v; }
                }
                catch { }
            }
            return false;
        }

        private static int SafePower(Creature c, string entry, string type)
        {
            if (c == null) return 0;
            try
            {
                if (c.Powers == null) return 0;
                foreach (object p in c.Powers)
                {
                    if (p == null) continue;
                    string n = p.GetType().Name;
                    string id = "";
                    PropertyInfo idProp = p.GetType().GetProperty("Id",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (idProp != null) id = Convert.ToString(idProp.GetValue(p, null));
                    if (string.Equals(n, type, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(id, entry, StringComparison.OrdinalIgnoreCase))
                    {
                        PropertyInfo amtProp = p.GetType().GetProperty("Amount",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        object amount = amtProp != null ? amtProp.GetValue(p, null) : null;
                        return amount is int ? (int)amount : 0;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static bool HasPower(Creature c, string entry, string type) { return SafePower(c, entry, type) > 0; }

        private static int SafeHp(Creature c)
        {
            try { return c != null ? (int)c.CurrentHp : 0; } catch { return 0; }
        }

        private static int SafeMaxHp(Creature c)
        {
            try { return c != null ? (int)c.MaxHp : 0; } catch { return 0; }
        }

        private static int SafeBlock(Creature c)
        {
            try { return c != null ? (int)c.Block : 0; } catch { return 0; }
        }

        private static int CountWounds(Player actor)
        {
            try
            {
                if (actor == null || actor.Deck == null || actor.Deck.Cards == null) return 0;
                int n = 0;
                foreach (var card in actor.Deck.Cards)
                {
                    if (card == null) continue;
                    string t = card.GetType().Name;
                    if (t.IndexOf("Wound", StringComparison.OrdinalIgnoreCase) >= 0) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        private static int IncomingDamageEstimate(MegaCrit.Sts2.Core.Combat.CombatState cs)
        {
            try
            {
                if (cs == null || cs.Enemies == null) return 0;
                int total = 0;
                foreach (object e in cs.Enemies)
                {
                    Creature c = e as Creature;
                    if (c == null || !c.IsAlive) continue;
                    int creatureIntent = 0;
                    try
                    {
                        PropertyInfo ip = c.GetType().GetProperty("IntentDamage",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (ip != null && ip.GetValue(c, null) is int) creatureIntent = (int)ip.GetValue(c, null);
                    }
                    catch { }
                    if (creatureIntent <= 0)
                    {
                        // No telegraphed intent readable offline - assume a typical single hit so
                        // the Architect survival rule still values Block in the live game.
                        creatureIntent = 12;
                    }
                    total += creatureIntent;
                }
                return total;
            }
            catch { return 0; }
        }
    }
}
