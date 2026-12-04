using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

// ============================================================================
// Directive #5.181 acceptance suite.
//   Task 1 - RestSite Dig/Hatch/AnimateRelic deadlock: guard decisions, AI-safe
//            Task<bool> contracts, Cook card selection, completion safety net.
//   Task 2 - Full Act 1: live ModelDb audit (22/29 + 20/22 + 9) and every key
//            boss / elite / event combat tactic.
// ============================================================================
public static class Test5181Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }
    static void AssertEq(double a, double b, string name)
    {
        Assert(Math.Abs(a - b) < 0.001, string.Format("{0} (got={1:F3} want={2:F3})", name, a, b));
    }
    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }
    static void AssertLt(double a, double b, string name)
    {
        Assert(a < b, string.Format("{0} (left={1:F2} < right={2:F2})", name, a, b));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static Type TypeByName(Type baseType, string typeName)
    {
        Type[] types;
        try { types = baseType.Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        Type t = types.FirstOrDefault(x => x.Name == typeName && baseType.IsAssignableFrom(x));
        if (t == null) throw new InvalidOperationException("type not found: " + typeName);
        return t;
    }

    static CardModel RealCard(string typeName)
    {
        Type t = TypeByName(typeof(CardModel), typeName);
        try { return (CardModel)Activator.CreateInstance(t, true); }
        catch { return (CardModel)FormatterServices.GetUninitializedObject(t); }
    }

    static CardModel Typed(string typeName, CardType type)
    {
        CardModel c = RealCard(typeName);
        string[] names = new string[] { "<Type>k__BackingField", "_type", "Type" };
        for (int i = 0; i < names.Length; i++)
        {
            try { if (c.Type == type) break; SetFieldOrProp(c, names[i], type); } catch { }
        }
        return c;
    }

    static PowerModel RealPower(string typeName, int amount)
    {
        Type t = TypeByName(typeof(PowerModel), typeName);
        PowerModel pm;
        try { pm = (PowerModel)Activator.CreateInstance(t, true); }
        catch { pm = (PowerModel)FormatterServices.GetUninitializedObject(t); }
        SetFieldOrProp(pm, "<Amount>k__BackingField", amount);
        SetFieldOrProp(pm, "_amount", amount);
        return pm;
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        FieldInfo fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, hp > 0);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        var powers = new List<PowerModel>();
        SetFieldOrProp(c, "<Powers>k__BackingField", powers);
        SetFieldOrProp(c, "_powers", powers);
        return c;
    }

    static Creature MakeMonster(string typeName, int hp, int block)
    {
        Creature c = MakeCreature(hp, hp, block, CombatSide.Enemy);
        Type mt = TypeByName(typeof(MonsterModel), typeName);
        object m;
        try { m = Activator.CreateInstance(mt, true); }
        catch { m = FormatterServices.GetUninitializedObject(mt); }
        SetFieldOrProp(c, "<Monster>k__BackingField", m);
        return c;
    }

    static void AddPower(Creature c, string typeName, int amount)
    {
        try
        {
            var list = c.Powers as List<PowerModel>;
            if (list != null) list.Add(RealPower(typeName, amount));
        }
        catch { }
    }

    static Player MakeCombatPlayer(ulong netId, int hp, int maxHp, List<CardModel> hand)
    {
        var c = MakeCreature(hp, maxHp, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "<Energy>k__BackingField", 3);
        var handPile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(handPile, "_cards", hand ?? new List<CardModel>());
        SetFieldOrProp(handPile, "<Cards>k__BackingField", hand ?? new List<CardModel>());
        SetFieldOrProp(pcs, "<Hand>k__BackingField", handPile);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        SetFieldOrProp(p, "_relics", new List<RelicModel>());
        SetFieldOrProp(p, "<Relics>k__BackingField", new List<RelicModel>());
        return p;
    }

    static CombatState MakeCombatState(List<Player> players, List<Creature> enemies)
    {
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetFieldOrProp(cs, "_players", players);
        SetFieldOrProp(cs, "<Players>k__BackingField", players);
        var allies = new List<Creature>();
        foreach (var p in players) if (p != null && p.Creature != null) allies.Add(p.Creature);
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "<Allies>k__BackingField", allies);
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "<Enemies>k__BackingField", enemies);
        return cs;
    }

    static LearnedValueStore.SimCombatOverlay Sim(int energy)
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = energy;
        return sim;
    }

    static int RunTests()
    {
        // ====================================================================
        // Task 1 - RestSite deadlock fixes
        // ====================================================================
        string reason;

        // T1.1-T1.4: AnimateRelic guard decision core (pure).
        Assert(AnimateRelicGuardDecision.ShouldSkip(null, null, null, out reason) && reason == "relic-null",
            "T1.1 null relic always skips AnimateRelic");
        Assert(AnimateRelicGuardDecision.ShouldSkip(RealRelic("Circlet"), null, null, out reason) && reason == "holder-missing",
            "T1.2 no holders -> skip");
        var holdersEmpty = new ArrayList();
        Assert(AnimateRelicGuardDecision.ShouldSkip(RealRelic("Circlet"), null, holdersEmpty, out reason),
            "T1.3 empty holder list -> skip");
        var relicForMatch = RealRelic("Circlet");
        var holdersMatch = new ArrayList();
        holdersMatch.Add(new FakeHolder(relicForMatch));
        Assert(!AnimateRelicGuardDecision.ShouldSkip(relicForMatch, null, holdersMatch, out reason),
            "T1.4 matching holder -> animate normally");

        // T1.5: a holder holding a different relic must not match.
        var holdersWrong = new ArrayList();
        holdersWrong.Add(new FakeHolder(AnotherRelic(relicForMatch)));
        Assert(AnimateRelicGuardDecision.ShouldSkip(relicForMatch, null, holdersWrong, out reason) && reason == "holder-missing",
            "T1.5 wrong holder -> skip (the live InvalidOperationException case)");

        // T1.6: fake holder exposes Model through Relic.Model.
        Assert(AnimateRelicGuardDecision.HolderMatches(new FakeHolder(relicForMatch), relicForMatch),
            "T1.6 holder.Relic.Model == relic recognised");

        // T1.7-T1.9: AI-safe Task<bool> contracts never fault, even on a null owner.
        Task<bool> digTask = DigRestSiteOptionAi.ExecuteAsync(null);
        Assert(digTask != null, "T1.7 Dig ExecuteAsync returns a Task");
        try { Assert(digTask.Result, "T1.8 Dig AI task resolves true with null owner"); }
        catch { Assert(false, "T1.8 Dig AI task resolved (no fault)"); }
        Task<bool> hatchTask = HatchRestSiteOptionAi.ExecuteAsync(null);
        try { Assert(hatchTask.Result, "T1.9 Hatch AI task resolves true with null owner"); }
        catch { Assert(false, "T1.9 Hatch AI task resolved (no fault)"); }
        Task<bool> cookTask = CookRestSiteOptionAi.ExecuteAsync(null);
        try { Assert(cookTask.Result, "T1.10 Cook AI task resolves true with null owner"); }
        catch { Assert(false, "T1.10 Cook AI task resolved (no fault)"); }

        // T1.11-T1.14: completion safety net decisions.
        Assert(!RestSiteCompletionSafety.ShouldForceComplete(true, true, true, true),
            "T1.11 already completed -> never force");
        Assert(!RestSiteCompletionSafety.ShouldForceComplete(false, false, true, true),
            "T1.12 non-AI -> never force (zero intrusion)");
        Assert(RestSiteCompletionSafety.ShouldForceComplete(false, true, true, false),
            "T1.13 faulted AI task -> force completion");
        Assert(RestSiteCompletionSafety.ShouldForceComplete(false, true, false, true),
            "T1.14 timed-out AI task -> force completion");

        // T1.15-T1.18: Cook card selection indices (worst cards first, stable).
        var scores = new List<double> { 10.0, -1000.0, -500.0, 3.0, 7.0 };
        int[] picks = CookAiDecision.PickRemovalIndices(scores, 2);
        Assert(picks.Length == 2 && picks[0] == 1 && picks[1] == 2,
            "T1.15 Cook picks the two lowest-scoring (curse/status) cards");
        int[] ties = CookAiDecision.PickRemovalIndices(new List<double> { 5, 5, 5 }, 2);
        Assert(ties[0] == 0 && ties[1] == 1, "T1.16 deterministic tie-break by index");
        Assert(CookAiDecision.PickRemovalIndices(scores, 0).Length == 0, "T1.17 zero removals");
        Assert(CookAiDecision.PickRemovalIndices(scores, 99).Length == scores.Count, "T1.18 cap at deck size");

        // T1.19: all 11 rest option kinds still classify (no semantic mismatch regression).
        string[] kinds = new string[] { "HealRestSiteOption", "MendRestSiteOption", "SmithRestSiteOption",
            "HatchRestSiteOption", "EvolveRestSiteOption", "LiftRestSiteOption", "DigRestSiteOption",
            "CookRestSiteOption", "KindleRestSiteOption", "CloneRestSiteOption", "RestoreRestSiteOption" };
        string[] expected = new string[] { "heal", "mend", "smith", "hatch", "evolve", "lift", "dig",
            "cook", "kindle", "clone", "restore" };
        bool allKinds = true;
        for (int i = 0; i < kinds.Length; i++)
            if (FlowCoordinator.GetRestOptionSemanticByName(kinds[i], null) != expected[i]) allKinds = false;
        Assert(allKinds, "T1.19 all 11 RestSiteOption kinds classify correctly");

        // ====================================================================
        // Task 2 - live Act 1 audit
        // ====================================================================
        Act1AuditResult audit = Act1EncounterRegistry.Audit();
        Act1EncounterRegistry.LastAudit = audit;
        Assert(string.IsNullOrEmpty(audit.Error), "T2.1 audit ran without error (" + audit.Error + ")");
        AssertEq(audit.OvergrowthEncounters, 22, "T2.2 Overgrowth 22 encounters");
        AssertEq(audit.OvergrowthMonsters, 29, "T2.3 Overgrowth 29 monsters");
        AssertEq(audit.UnderdocksEncounters, 20, "T2.4 Underdocks 20 encounters");
        AssertEq(audit.UnderdocksMonsters, 22, "T2.5 Underdocks 22 monsters");
        AssertEq(audit.EventEncounters, 9, "T2.6 Event 9 encounters");
        AssertEq(audit.LiveEncounterCount, 51, "T2.7 total 51 encounters");
        AssertEq(audit.LiveMonsterCount, 59, "T2.8 total 59 distinct monsters");
        AssertEq(audit.Unclassified.Count, 0, "T2.9 zero unclassified monsters");
        AssertEq(audit.Missing.Count, 0, "T2.10 zero missing registry monsters");
        AssertEq(audit.EncounterMismatch.Count, 0, "T2.11 zero encounter mismatches");
        Assert(audit.Ok, "T2.12 full Act1 audit OK");

        AssertEq(Act1EncounterRegistry.EncounterCount, 51, "T2.13 registry has 51 encounters");
        AssertEq(Act1EncounterRegistry.MonsterCount, 59, "T2.14 registry has 59 monsters");
        Act1MonsterSpec msp;
        Assert(Act1EncounterRegistry.TryGetMonster("KinPriest", out msp) && msp.MaxHp == 190,
            "T2.15 KinPriest HP read from real model (190)");
        Assert(Act1EncounterRegistry.TryGetMonster("Architect", out msp) && msp.MaxHp == 9999,
            "T2.16 Architect is a 9999 HP survival race");
        Assert(Act1EncounterRegistry.TryGetMonster("GasBomb", out msp) && msp.MaxHp == 7,
            "T2.17 GasBomb is 7 HP");
        Assert(Act1EncounterRegistry.FindEncounter("TheKinBoss").RoomType == "Boss", "T2.18 TheKinBoss is a Boss room");
        Assert(Act1EncounterRegistry.FindEncounter("RubyRaidersNormal").Monsters.Length == 5,
            "T2.19 RubyRaiders has 5 monsters");
        Assert(Act1EncounterRegistry.FindEncounter("SlitheringStranglerNormal").Monsters.Length == 6,
            "T2.20 SlitheringStrangler has 6 monsters");

        // ---- pure mechanics: multi-enemy kill priorities -------------------
        // #5.189 supersedes the #5.181 priest-first ladder: the directive order is
        // KinFollower (wounded / high Strength) -> second follower -> KinPriest LAST.
        AssertGt(Act1Mechanics.KinFocusBonus("KinFollower", 2, true, 0.9, 0, false, false),
            Act1Mechanics.KinFocusBonus("KinPriest", 2, true, 1.0, 0, false, false),
            "T2.21 KinFollower outranks KinPriest while both followers live (#5.189)");
        AssertGt(Act1Mechanics.KinFocusBonus("KinPriest", 0, true, 1.0, 0, false, false),
            Act1Mechanics.KinFocusBonus("KinPriest", 2, true, 1.0, 0, false, false),
            "T2.22 priest focus only after both followers are dead");
        AssertGt(Act1Mechanics.GremlinFocusBonus("SneakyGremlin"), Act1Mechanics.GremlinFocusBonus("GremlinMerc"),
            "T2.23 SneakyGremlin outranks GremlinMerc");
        AssertGt(Act1Mechanics.GremlinFocusBonus("FatGremlin"), Act1Mechanics.GremlinFocusBonus("GremlinMerc"),
            "T2.24 FatGremlin (flee) outranks GremlinMerc");
        AssertGt(Act1Mechanics.CultistRitualBonus(4, false, false), Act1Mechanics.CultistRitualBonus(0, false, false),
            "T2.25 Ritual scaling raises cultist urgency");
        AssertGt(Act1Mechanics.CultistRitualBonus(2, true, false), Act1Mechanics.CultistRitualBonus(2, false, false),
            "T2.26 AoE valued against two ritual cultists");
        AssertGt(Act1Mechanics.PhrogFocusBonus("PhrogParasite", true, false, false),
            Act1Mechanics.PhrogFocusBonus("Wriggler", true, false, false),
            "T2.27 PhrogParasite outranks Wriggler before infection");
        AssertLt(Act1Mechanics.PhrogFocusBonus("Wriggler", true, true, false),
            Act1Mechanics.PhrogFocusBonus("Wriggler", true, false, false),
            "T2.28 stunned Wriggler is a bad early target");
        AssertGt(Act1Mechanics.PhrogFocusBonus("Wriggler", true, true, true),
            Act1Mechanics.PhrogFocusBonus("Wriggler", true, true, false),
            "T2.29 lethal on stunned Wriggler is allowed");
        AssertGt(Act1Mechanics.RaiderFocusBonus("AssassinRubyRaider", false, false),
            Act1Mechanics.RaiderFocusBonus("BruteRubyRaider", false, false),
            "T2.30 Assassin Killshot outranks Brute Roar");
        AssertGt(Act1Mechanics.RaiderFocusBonus("CrossbowRubyRaider", true, false),
            Act1Mechanics.RaiderFocusBonus("CrossbowRubyRaider", false, false),
            "T2.31 reloaded Crossbow is a priority window");
        AssertGt(Act1Mechanics.RaiderFocusBonus("TrackerRubyRaider", false, false),
            Act1Mechanics.RaiderFocusBonus("AxeRubyRaider", false, false),
            "T2.32 Tracker Hounds outranks Axe Swing");
        AssertGt(Act1Mechanics.GasBombUrgency(true, false, false), 30.0,
            "T2.33 GasBomb must-die priority");
        AssertGt(Act1Mechanics.GasBombUrgency(true, true, true), Act1Mechanics.GasBombUrgency(true, false, false),
            "T2.34 AoE + lethal GasBomb bonus stacks");
        AssertEq(Act1Mechanics.GasBombUrgency(false, false, false), 0, "T2.35 no bonus once bomb is dead");
        AssertGt(Act1Mechanics.StranglerFocusBonus(true), 0, "T2.36 SlitheringStrangler focus");
        AssertGt(Act1Mechanics.JaxfruitFocusBonus(true), Act1Mechanics.JaxfruitFocusBonus(false),
            "T2.37 active EnergyOrb raises Jaxfruit priority");

        // ---- pure mechanics: boss / elite windows --------------------------
        AssertGt(Act1Mechanics.LagavulinPhaseBonus(false, false, true, false, 0),
            Act1Mechanics.LagavulinPhaseBonus(true, false, true, false, 0),
            "T2.38 free setup while Lagavulin sleeps");
        AssertLt(Act1Mechanics.LagavulinPhaseBonus(false, true, false, true, 0), 0,
            "T2.39 chip into awake shell is penalised");
        AssertGt(Act1Mechanics.LagavulinPhaseBonus(true, false, false, true, 0), 0,
            "T2.40 burst bonus once awake");
        AssertGt(Act1Mechanics.LagavulinPhaseBonus(true, false, true, false, 2),
            Act1Mechanics.LagavulinPhaseBonus(true, false, true, false, 0),
            "T2.41 debuff cleanse valued in Awake window");
        AssertGt(Act1Mechanics.CeremonialStunBonus(true, false, true),
            Act1Mechanics.CeremonialStunBonus(false, false, true),
            "T2.42 big attack inside CeremonialBeast stun window");
        AssertGt(Act1Mechanics.CeremonialStunBonus(false, true, true),
            Act1Mechanics.CeremonialStunBonus(false, false, true),
            "T2.43 second phase burst bonus");
        AssertLt(Act1Mechanics.VantomSlipperyPenalty(true, false, 0), 0,
            "T2.44 single-target hit wasted while Vantom is Slippery");
        AssertGt(Act1Mechanics.VantomSlipperyPenalty(true, true, 0),
            Act1Mechanics.VantomSlipperyPenalty(true, false, 0),
            "T2.45 multi-hit is the answer to Slippery");
        AssertLt(Act1Mechanics.VantomSlipperyPenalty(false, true, 3),
            Act1Mechanics.VantomSlipperyPenalty(false, true, 0),
            "T2.46 Dismember Wounds tax later draws");
        AssertGt(Act1Mechanics.WaterfallRampBonus(4, false, true), Act1Mechanics.WaterfallRampBonus(0, false, true),
            "T2.47 WaterfallGiant pressure ramp => DPS race");
        AssertGt(Act1Mechanics.WaterfallRampBonus(2, true, true), Act1Mechanics.WaterfallRampBonus(2, false, true),
            "T2.48 lethal window on the giant");
        AssertLt(Act1Mechanics.SoulFyshInvisibleBonus(true, false, true), 0,
            "T2.49 targeted attack into Invisible SoulFysh is bad");
        AssertGt(Act1Mechanics.SoulFyshInvisibleBonus(true, true, false),
            Act1Mechanics.SoulFyshInvisibleBonus(true, false, true),
            "T2.50 AoE still reaches invisible SoulFysh");
        AssertGt(Act1Mechanics.TerrorEelBonus(true, false, true), 0, "T2.51 block vs Terror");
        AssertGt(Act1Mechanics.TerrorEelBonus(false, true, true), 0, "T2.52 multi-hit mitigation block");
        AssertGt(Act1Mechanics.SkulkingInertiaBonus(3, true), Act1Mechanics.SkulkingInertiaBonus(0, true),
            "T2.53 Inertia strength gain => kill faster");
        AssertGt(Act1Mechanics.GardenerEnlargeBonus(2, false), Act1Mechanics.GardenerEnlargeBonus(0, false),
            "T2.54 Enlarge triggers => Gardener urgency");
        AssertGt(Act1Mechanics.GardenerEnlargeBonus(2, true), Act1Mechanics.GardenerEnlargeBonus(2, false),
            "T2.55 killable Gardener bonus");

        // ---- pure mechanics: event bosses ---------------------------------
        AssertGt(Act1Mechanics.FakeMerchantBonus(true, false, true), 0,
            "T2.56 FakeMerchant Enrage makes big attacks urgent");
        AssertGt(Act1Mechanics.ArchitectSurvivalBonus(20, true, false), 0,
            "T2.57 Architect 9999 HP -> value Block");
        AssertEq(Act1Mechanics.ArchitectSurvivalBonus(20, false, false), 0,
            "T2.58 Architect does not reward plain attacks");
        AssertGt(Act1Mechanics.DummyRaceBonus(75, 60, true), Act1Mechanics.DummyRaceBonus(300, 60, true),
            "T2.59 smaller BattlewornDummy race rewards each attack more");
        AssertGt(Act1Mechanics.DummyRaceBonus(300, 60, true), 0, "T2.60 V3 dummy still rewards attacks");

        // ---- live-board wiring with real MonsterModel instances ------------
        Creature priest = MakeMonster("KinPriest", 190, 0);
        Creature follower = MakeMonster("KinFollower", 58, 0);
        Player p1 = MakeCombatPlayer(1L, 60, 80, new List<CardModel>());
        CombatState kinCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { follower, priest });
        CardModel attack = Typed("Bludgeon", CardType.Attack);
        double priestScore = Act1Semantics.ScoreTargetPriority(kinCs, priest, attack, 40.0);
        double followerScore = Act1Semantics.ScoreTargetPriority(kinCs, follower, attack, 40.0);
        // #5.189 supersedes the #5.181 priority: kill both KinFollowers before the priest.
        AssertGt(followerScore, priestScore, "T2.61 live board: KinFollower target outranks KinPriest (#5.189)");

        Creature sneaky = MakeMonster("SneakyGremlin", 12, 0);
        Creature merc = MakeMonster("GremlinMerc", 47, 0);
        CombatState gremlinCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { merc, sneaky });
        AssertGt(Act1Semantics.ScoreTargetPriority(gremlinCs, sneaky, attack, 20.0),
            Act1Semantics.ScoreTargetPriority(gremlinCs, merc, attack, 20.0),
            "T2.62 live board: SneakyGremlin outranks GremlinMerc");

        Creature bomb = MakeMonster("GasBomb", 7, 0);
        Creature fog = MakeMonster("LivingFog", 80, 0);
        CombatState fogCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { fog, bomb });
        AssertGt(Act1Semantics.ScoreTargetPriority(fogCs, bomb, attack, 20.0),
            Act1Semantics.ScoreTargetPriority(fogCs, fog, attack, 20.0),
            "T2.63 live board: GasBomb outranks LivingFog");

        Creature parasite = MakeMonster("PhrogParasite", 62, 0);
        Creature wriggler = MakeMonster("Wriggler", 18, 0);
        AddPower(wriggler, "StunnedPower", 1);
        CombatState phrogCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { parasite, wriggler });
        AssertGt(Act1Semantics.ScoreTargetPriority(phrogCs, parasite, attack, 20.0),
            Act1Semantics.ScoreTargetPriority(phrogCs, wriggler, attack, 20.0),
            "T2.64 live board: PhrogParasite outranks stunned Wriggler");

        Creature cultist = MakeMonster("CalcifiedCultist", 40, 0);
        AddPower(cultist, "RitualPower", 3);
        Creature damp = MakeMonster("DampCultist", 52, 0);
        CombatState cultistCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { cultist, damp });
        AssertGt(Act1Semantics.ScoreTargetPriority(cultistCs, cultist, attack, 20.0), 0,
            "T2.65 live board: Ritual cultist focus bonus applies");

        Creature assassin = MakeMonster("AssassinRubyRaider", 20, 0);
        Creature axe = MakeMonster("AxeRubyRaider", 21, 0);
        CombatState raiderCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { axe, assassin });
        AssertGt(Act1Semantics.ScoreTargetPriority(raiderCs, assassin, attack, 20.0),
            Act1Semantics.ScoreTargetPriority(raiderCs, axe, attack, 20.0),
            "T2.66 live board: Assassin outranks Axe among RubyRaiders");

        Creature lagavulin = MakeMonster("LagavulinMatriarch", 222, 0);
        SetFieldOrProp(lagavulin.Monster, "_isAwake", false);
        CombatState lavaCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { lagavulin });
        CardModel power = Typed("Corruption", CardType.Power);
        double sleepPower = Act1Semantics.ScorePlayAdjustment(lavaCs, p1, power, lagavulin, Sim(3), 0.0, 0.0, 0.0, 1, 1, "INFLAME");
        AssertGt(sleepPower, 0, "T2.67 live board: Power while Lagavulin sleeps is rewarded");
        SetFieldOrProp(lagavulin.Monster, "_isAwake", true);
        SetFieldOrProp(lagavulin.Monster, "<IsAwake>k__BackingField", true);
        double awakeStrike = Act1Semantics.ScorePlayAdjustment(lavaCs, p1, attack, lagavulin, Sim(3), 0.0, 30.0, 0.0, 1, 1, "STRIKE");
        AssertGt(awakeStrike, 0, "T2.68 live board: burst while Lagavulin awake is rewarded");

        Creature beast = MakeMonster("CeremonialBeast", 252, 0);
        SetFieldOrProp(beast.Monster, "_isStunnedByPlowRemoval", true);
        SetFieldOrProp(beast.Monster, "<IsStunnedByPlowRemoval>k__BackingField", true);
        CombatState beastCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { beast });
        AssertGt(Act1Semantics.ScorePlayAdjustment(beastCs, p1, attack, beast, Sim(3), 0.0, 40.0, 0.0, 1, 2, "BIGATTACK"), 0,
            "T2.69 live board: burst inside CeremonialBeast stun window");

        Creature vantom = MakeMonster("Vantom", 173, 0);
        AddPower(vantom, "SlipperyPower", 1);
        CombatState vantomCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { vantom });
        AssertLt(Act1Semantics.ScorePlayAdjustment(vantomCs, p1, attack, vantom, Sim(3), 0.0, 30.0, 0.0, 1, 2, "STRIKE"), 0,
            "T2.70 live board: single hit while Vantom Slippery is penalised");

        Creature fish = MakeMonster("SoulFysh", 211, 0);
        SetFieldOrProp(fish.Monster, "_isInvisible", true);
        SetFieldOrProp(fish.Monster, "<IsInvisible>k__BackingField", true);
        CombatState fishCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { fish });
        AssertLt(Act1Semantics.ScorePlayAdjustment(fishCs, p1, attack, fish, Sim(3), 0.0, 30.0, 0.0, 1, 1, "STRIKE"), 0,
            "T2.71 live board: targeted attack into invisible SoulFysh is penalised");

        Creature merchant = MakeMonster("FakeMerchantMonster", 165, 0);
        AddPower(merchant, "EnragePower", 2);
        CombatState merchantCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { merchant });
        AssertGt(Act1Semantics.ScorePlayAdjustment(merchantCs, p1, attack, merchant, Sim(3), 0.0, 40.0, 0.0, 1, 2, "BIGATTACK"), 0,
            "T2.72 live board: FakeMerchant Enrage window rewards burst");

        Creature architect = MakeMonster("Architect", 9999, 0);
        CombatState architectCs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { architect });
        CardModel defend = Typed("Backflip", CardType.Skill);
        AssertGt(Act1Semantics.ScorePlayAdjustment(architectCs, p1, defend, architect, Sim(3), 0.0, 0.0, 12.0, 1, 1, "DEFEND"), 0,
            "T2.73 live board: Block valued in the Architect survival race");

        Console.WriteLine("========== RESULT: " + Passed + " passed / " + Failed + " failed ==========");
        return Failed == 0 ? 0 : 1;
    }

    static object MonsterObj(Creature c)
    {
        FieldInfo f = typeof(Creature).GetField("<Monster>k__BackingField",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return f != null ? f.GetValue(c) : null;
    }

    static RelicModel RealRelic(string typeName)
    {
        Type t = TypeByName(typeof(RelicModel), typeName);
        try { return (RelicModel)Activator.CreateInstance(t, true); }
        catch { return (RelicModel)FormatterServices.GetUninitializedObject(t); }
    }

    static RelicModel AnotherRelic(RelicModel exclude)
    {
        foreach (Type t in typeof(RelicModel).Assembly.GetTypes())
        {
            if (t == null || t.IsAbstract || t == exclude.GetType()) continue;
            if (!typeof(RelicModel).IsAssignableFrom(t)) continue;
            try { return (RelicModel)FormatterServices.GetUninitializedObject(t); } catch { }
        }
        return null;
    }

    // Minimal stand-in that exposes Relic.Model, matching NRelicInventoryHolder's shape.
    sealed class FakeNRelic
    {
        public RelicModel Model { get; set; }
    }
    sealed class FakeHolder
    {
        public FakeNRelic Relic { get; set; }
        public FakeHolder(RelicModel model) { Relic = new FakeNRelic(); Relic.Model = model; }
    }
}
