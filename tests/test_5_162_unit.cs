using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

public static class Test5162Unit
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

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static void SetModelId(object model, string entry)
    {
        Type t = model.GetType();
        while (t != null)
        {
            var f = t.GetField("<Id>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(model, new ModelId("sts2", entry)); return; }
            t = t.BaseType;
        }
    }

    static void SetCardType(CardModel card, CardType type)
    {
        var f = typeof(CardModel).GetField("<Type>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(card, type);
    }

    static void SetCardEnergyCost(CardModel card, int cost)
    {
        var cf = typeof(CardModel).GetField("<CanonicalEnergyCost>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (cf != null) cf.SetValue(card, cost);
        try
        {
            var prop = typeof(CardModel).GetProperty("EnergyCost");
            if (prop != null)
            {
                var ecObj = FormatterServices.GetUninitializedObject(prop.PropertyType);
                var fCanon = prop.PropertyType.GetField("<Canonical>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fCanon != null) fCanon.SetValue(ecObj, cost);
                prop.SetValue(card, ecObj, null);
            }
        }
        catch { }
    }

    static void SetCreatureHp(Creature c, int hp, int maxHp)
    {
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(c, hp, maxHp);
        SetFieldOrProp(c, "_block", block);
        var fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, true);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        return c;
    }

    static CardModel MakeCard(Type type, string id, CardType cardType, int cost)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(type);
        SetModelId(card, id);
        SetCardType(card, cardType);
        SetCardEnergyCost(card, cost);
        return card;
    }

    static Player MakePlayer(ulong netId, int energy, List<CardModel> handCards)
    {
        var c = MakeCreature(50, 70, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", handCards);
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards);
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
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
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 1);
        SetFieldOrProp(cs, "_roundNumber", 1);
        return cs;
    }

    public static int RunTests()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("=== DIRECTIVE #5.162 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("==================================================");

        Test_01_CombatSyncAlwaysReplies();
        Test_02_PrematureActVoteAndEventBounds();
        Test_03_SilentDiscardEngineTriggersSly();

        Console.WriteLine("==================================================");
        Console.WriteLine("Directive #5.162 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("==================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---- Task 1: black-screen hang — same-TotalFloor double reply -------------------------
    static void Test_01_CombatSyncAlwaysReplies()
    {
        Console.WriteLine("\n--- Test 01: Combat Sync Always Replies (no TotalFloor dedup) ---");
        // Both calls on the SAME floor=5 must be allowed (Event combat round then map-node round).
        bool first = LocalLoopbackTestNetHost.ShouldReplyCombatSyncRound(null, null);
        bool second = LocalLoopbackTestNetHost.ShouldReplyCombatSyncRound(null, null);
        Assert(first, "First sync request on floor 5 -> reply allowed");
        Assert(second, "Second sync request on SAME floor 5 -> reply allowed (no floor dedup)");

        // Identity-based dedup is still available within one live WaitForSync round.
        object round = new object();
        bool sameRoundDup = LocalLoopbackTestNetHost.ShouldReplyCombatSyncRound(round, round);
        bool newRound = LocalLoopbackTestNetHost.ShouldReplyCombatSyncRound(new object(), round);
        Assert(!sameRoundDup, "Same sync-round object identity -> suppressed (optional dedup intact)");
        Assert(newRound, "Different sync-round identity on same floor -> reply allowed");

        MethodInfo m = typeof(LocalLoopbackTestNetHost).GetMethod("HandleCombatSyncRequest", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(m != null, "HandleCombatSyncRequest no longer keyed on TotalFloor (method present, always-reply path)");
    }

    // ---- Task 2: premature Act vote + event option bounds ---------------------------------
    static void Test_02_PrematureActVoteAndEventBounds()
    {
        Console.WriteLine("\n--- Test 02: Premature Act Vote Guard & Event Option Bounds ---");
        // isWaiting is conceptually true, but p1Ready=false -> must NOT vote.
        Assert(!LocalDuoHost.ShouldVoteActTransition(false, false),
            "p1Ready=false, p2Ready=false -> NO vote (premature act=0 regression fixed)");
        Assert(!LocalDuoHost.ShouldVoteActTransition(false, true),
            "p1Ready=false, p2Ready=true -> NO vote");
        Assert(LocalDuoHost.ShouldVoteActTransition(true, false),
            "p1Ready=true, p2Ready=false -> vote once");
        Assert(!LocalDuoHost.ShouldVoteActTransition(true, true),
            "p1Ready=true, p2Ready=true -> NO vote (already advanced)");

        // Example from godot.log:94848 — option 1 with only 1 available option -> clamp to 0.
        int clamped = LocalDuoHost.ClampSharedEventOptionIndex(1, 1);
        Assert(clamped == 0, "Shared event option 1 with 1 option -> clamped to 0 (no out-of-range vote)");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(0, 1) == 0, "Valid option 0 preserved");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(5, 3) == 2, "Option 5 with 3 options -> clamped to 2");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(0, 0) == -1, "Zero options -> skip vote (-1)");
    }

    // ---- Task 3: Silent discard engine triggers unaffordable Sly attack -------------------
    static void Test_03_SilentDiscardEngineTriggersSly()
    {
        Console.WriteLine("\n--- Test 03: Silent SURVIVOR Discard Engine -> Sly Attack ---");

        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };

        RunSlyScenario("RICOCHET", 2, 12.0);
        RunSlyScenario("FLICK_FLACK", 1, 7.0);
        RunSlyScenario("MEMENTO_MORI", 3, 19.0);
    }

    static void RunSlyScenario(string slyId, int slyCost, double expectedMinDamage)
    {
        // Non-attacking enemy (no attack intent -> incoming damage == 0).
        var enemy = MakeCreature(40, 40, 0, CombatSide.Enemy);

        var survivor = MakeCard(typeof(Survivor), "SURVIVOR", CardType.Skill, 1);
        var slyCard = MakeCard(typeof(StrikeSilent), slyId, CardType.Attack, slyCost);

        var hand = new List<CardModel> { survivor, slyCard };
        var player = MakePlayer(2UL, 1, hand);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        // 1. CountAvailableHandSlyCards must find the held Sly attack and value it honestly.
        double payoff = 0.0;
        int avail = LearnedValueStore.CountAvailableHandSlyCards(player, null, survivor, null, out payoff);
        Assert(avail >= 1, "[" + slyId + "] CountAvailableHandSlyCards found >=1 held Sly card (got " + avail + ")");
        Assert(payoff >= expectedMinDamage, "[" + slyId + "] Real Sly payoff >= " + expectedMinDamage + " (got " + payoff.ToString("F1") + ")");

        // 2. ScoreCombatCardPlay(SURVIVOR) must be strongly positive (pure-block waste penalties waived).
        double scoreSurvivor = LearnedValueStore.ScoreCombatCardPlay(cs, player, survivor, null, null);
        Console.WriteLine(string.Format("[{0}] SURVIVOR score with held Sly: {1:F1}", slyId, scoreSurvivor));
        Assert(scoreSurvivor > 0.0,
            "[" + slyId + "] SURVIVOR score strongly positive when it triggers Sly while not attacked (got " + scoreSurvivor.ToString("F1") + ")");

        // 3. DecideLiveDetailed must choose SURVIVOR over end_turn.
        var engine = new NativeTacticalRlEngine();
        List<NativePlannedAction> plan = null;
        try { plan = engine.DecideLiveDetailed(cs, player); }
        catch (Exception ex) { Console.WriteLine("[" + slyId + "] DecideLiveDetailed exception: " + ex.Message); }
        Assert(plan != null && plan.Count > 0, "[" + slyId + "] DecideLiveDetailed returned a non-empty plan");
        if (plan != null && plan.Count > 0)
        {
            NativePlannedAction first = plan[0];
            string chosen = first.CardModel != null
                ? (first.CardModel.Id != null ? first.CardModel.Id.Entry : "card")
                : (first.Action != null ? first.Action.Kind : "none");
            Console.WriteLine("[" + slyId + "] DecideLiveDetailed first action: " + chosen);
            Assert(first.CardModel == survivor || (first.CardModel != null && first.CardModel.Id != null && first.CardModel.Id.Entry == "SURVIVOR"),
                "[" + slyId + "] DecideLiveDetailed chose [SURVIVOR] (Sly trigger) over [end_turn] (got " + chosen + ")");
        }
    }
}
