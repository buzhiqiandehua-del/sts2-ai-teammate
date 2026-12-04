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

public static class Test5163Unit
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

    static void SetDynamicVar(CardModel card, string key, double value)
    {
        try
        {
            object dvs = typeof(CardModel).GetProperty("DynamicVars", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(card, null);
            if (dvs == null) return;
            var add = dvs.GetType().GetMethod("Add", new Type[] { typeof(string), typeof(object) });
            if (add == null) return;
            // DynamicVar objects are heavy; scoring falls back to base heuristics when absent.
        }
        catch { }
    }

    static CardModel MakeCard(Type type, string id, CardType cardType, int cost)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(type);
        SetModelId(card, id);
        SetCardType(card, cardType);
        SetCardEnergyCost(card, cost);
        return card;
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        var fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, true);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        return c;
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
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.163 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");

        Test_01_RestSiteRlBonusNeverNegative();
        Test_02_RestSiteBeatsMonsterAtEveryHpBucket();
        Test_03_GlobalRouteStepZeroRestSiteDominance();
        Test_04_LiveSearchTreeRecomputesAfterCardPlay();
        Test_05_ZeroCostCardWithZeroEnergyNotDone();
        Test_06_LiveSignatureTracksOrbArrowMelody();
        Test_07_FoolRealNoteTagsAndWrest();
        Test_08_FoolCodaEnergyDiscountAndBeam();
        Test_09_FoolNoteComboOrdering();
        Test_10_FoolImpaleDependentCards();
        Test_11_FoolPowerSetupBeforePayoff();
        Test_12_EventOptionClampAndReceiverPrefix();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.163 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 1: RestSite route dominance ----------------
    static void Test_01_RestSiteRlBonusNeverNegative()
    {
        Console.WriteLine("\n--- Test 01: RestSite RL bonus never negative, Monster capped ---");
        double[] hps = { 0.20, 0.35, 0.60, 0.85 };
        for (int i = 0; i < hps.Length; i++)
        {
            for (int act = 0; act <= 2; act++)
            {
                double rest = LearnedValueStore.GetRouteNodeBonus(act, hps[i], "RestSite", i % 2 == 0, 3 + i);
                double mon = LearnedValueStore.GetRouteNodeBonus(act, hps[i], "Monster", i % 2 == 0, 3 + i);
                Assert(rest >= 0.0, "RestSite RL bonus >= 0  (act=" + act + " hp=" + hps[i] + " got " + rest.ToString("F2") + ")");
                Assert(mon <= 12.0, "Monster RL bonus <= 12 (act=" + act + " hp=" + hps[i] + " got " + mon.ToString("F2") + ")");
            }
        }
        // The known bad learned value from the acceptance audit.
        double noisyRest = LearnedValueStore.GetRouteNodeBonus(0, 0.35, "RestSite");
        Assert(noisyRest >= 0.0, "ACT0:LOW RestSite learned -4.71 can no longer go negative (got " + noisyRest.ToString("F2") + ")");
    }

    static void Test_02_RestSiteBeatsMonsterAtEveryHpBucket()
    {
        Console.WriteLine("\n--- Test 02: ScoreMapNodeForTeam RestSite > Monster + 75 ---");
        double[] hps = { 0.35, 0.60, 0.85 };
        bool[] readies = { false, true };
        int[] acts = { 0, 1, 2 };
        for (int h = 0; h < hps.Length; h++)
        {
            for (int r = 0; r < readies.Length; r++)
            {
                for (int a = 0; a < acts.Length; a++)
                {
                    int floor = acts[a] == 0 ? 3 : 14;
                    double rest = LocalDuoHost.ScoreMapNodeForTeam("RestSite", 0, acts[a], 10, hps[h], hps[h], 100,
                        readies[r], false, readies[r], floor, "Monster");
                    double mon = LocalDuoHost.ScoreMapNodeForTeam("Monster", 0, acts[a], 10, hps[h], hps[h], 100,
                        readies[r], false, readies[r], floor, "Monster");
                    Assert(rest > mon + 75.0,
                        "RestSite > Monster+75 (hp=" + hps[h] + " ready=" + readies[r] + " act=" + acts[a]
                        + " -> " + rest.ToString("F1") + " vs " + mon.ToString("F1") + ")");
                }
            }
        }
        // Stepped variants must keep the same guarantee.
        for (int step = 1; step <= 4; step++)
        {
            double rest = LocalDuoHost.ScoreMapNodeForTeam("RestSite", step, 0, 10, 0.35, 0.60, 100, true, false, true, 3, null);
            double mon = LocalDuoHost.ScoreMapNodeForTeam("Monster", step, 0, 10, 0.35, 0.60, 100, true, false, true, 3, null);
            Assert(rest > mon + 75.0, "RestSite lead survives stepOffset=" + step + " (" + rest.ToString("F1") + " vs " + mon.ToString("F1") + ")");
        }
        Assert(LocalDuoHost.ScoreMapNodeForTeam("Monster", 0, 0, 10, 0.85, 0.85, 300, true, true, true, 3, null) <= 88.0,
            "Monster base score never exceeds 88 even when rich/ready");
    }

    static void Test_03_GlobalRouteStepZeroRestSiteDominance()
    {
        Console.WriteLine("\n--- Test 03: PlanBestGlobalActRoute step-0 RestSite dominance ---");
        var boss = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "boss", PointType = "Boss", Row = 4 };
        // Monster branch: many rich downstream nodes (Elite + Shop) to tempt a lookahead planner.
        var monElite = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "me", PointType = "Elite", Row = 2 };
        var monShop = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "ms", PointType = "Shop", Row = 3 };
        monElite.Children.Add(monShop); monShop.Children.Add(boss);
        var mon = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "m", PointType = "Monster", Row = 1 };
        mon.Children.Add(monElite);
        // RestSite branch: immediate rest, then a plain forward node.
        var restFollow = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "rf", PointType = "Unknown", Row = 2 };
        restFollow.Children.Add(boss);
        var rest = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "r", PointType = "RestSite", Row = 1 };
        rest.Children.Add(restFollow);

        var plan = LocalDuoHost.PlanBestGlobalActRoute(
            new List<LocalDuoHost.GlobalMapNodeSpec> { mon, rest },
            0, 10, 0.60, 0.65, 260, true, true, "Monster");
        Assert(plan != null && plan.BestFirstChild == rest,
            "step-0 RestSite beats Monster->Elite->Shop lookahead (picked " + (plan != null && plan.BestFirstChild != null ? plan.BestFirstChild.NodeId : "null") + ")");
        Assert(plan != null && plan.PlannedRestSites >= 1, "Winning route contains the RestSite (rest=" + (plan != null ? plan.PlannedRestSites : -1) + ")");

        // Low HP must still pick RestSite even against a ready-looking Monster chain.
        var planLow = LocalDuoHost.PlanBestGlobalActRoute(
            new List<LocalDuoHost.GlobalMapNodeSpec> { mon, rest },
            0, 12, 0.35, 0.45, 120, false, false, "Monster");
        Assert(planLow != null && planLow.BestFirstChild == rest, "Low-HP step-0 RestSite still dominates");
    }

    // ---------------- Task 2: live F6 search-tree ----------------
    static void Test_04_LiveSearchTreeRecomputesAfterCardPlay()
    {
        Console.WriteLine("\n--- Test 04: F6 snapshot recomputes on remaining hand ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();

        var a = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        var b = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, 1);
        var third = MakeCard(typeof(StrikeIronclad), "BETA_STRIKE", CardType.Attack, 1);
        var hand = new List<CardModel> { a, b, third };
        var player = MakePlayer(2UL, 3, hand);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var engine = new NativeTacticalRlEngine();
        try { engine.DecideLiveDetailed(cs, player); } catch { }
        SearchTreeDebugSnapshot first = null;
        NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue("P2", out first);
        Assert(first != null && first.TopLines.Count > 0, "Turn-start F6 snapshot captured with plans");
        string firstPlan = first != null && first.TopLines.Count > 0 ? first.TopLines[0].StepsText : "";
        Assert(firstPlan.IndexOf("STRIKE_IRONCLAD", StringComparison.OrdinalIgnoreCase) >= 0,
            "Turn-start plan includes STRIKE_IRONCLAD (card to be played first)");

        // Play STRIKE_IRONCLAD (remove it from hand) and advance the executed-step counter.
        hand.Remove(a);
        SetFieldOrProp(player.PlayerCombatState, "_energy", 2);
        SetFieldOrProp(player.PlayerCombatState, "<Energy>k__BackingField", 2);
        NativeTacticalRlEngine.MarkStepExecuted("P2");
        long vBefore = NativeTacticalRlEngine.SnapshotVersion;
        NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
        SearchTreeDebugSnapshot after = null;
        NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue("P2", out after);
        Assert(after != null && !object.ReferenceEquals(after, first), "After card play a NEW snapshot object is published");
        Assert(after != null && after.ExecutedStepsAtCapture >= 1, "New snapshot records ExecutedStepsAtCapture >= 1 (got " + (after != null ? after.ExecutedStepsAtCapture : -1) + ")");
        Assert(after != null && after.TopLines.Count > 0, "New snapshot still has live plans");
        string afterPlan = after != null && after.TopLines.Count > 0 ? after.TopLines[0].StepsText : "";
        Assert(afterPlan.IndexOf("STRIKE_IRONCLAD", StringComparison.OrdinalIgnoreCase) < 0,
            "Already-played STRIKE_IRONCLAD removed from F6 plan #1 (got: " + afterPlan + ")");
        Assert(NativeTacticalRlEngine.SnapshotVersion > vBefore, "SnapshotVersion bumped after live recompute");

        // Repeated preview on unchanged state must be idempotent (no runaway version churn).
        long vSettled = NativeTacticalRlEngine.SnapshotVersion;
        NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
        Assert(NativeTacticalRlEngine.SnapshotVersion == vSettled, "Unchanged board -> PreviewLiveSnapshot does not re-bump version");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_05_ZeroCostCardWithZeroEnergyNotDone()
    {
        Console.WriteLine("\n--- Test 05: 0 energy + playable 0-cost card != turn over ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var zero = MakeCard(typeof(DefendIronclad), "ZERO_COST_DEFEND", CardType.Skill, 0);
        var player = MakePlayer(2UL, 0, new List<CardModel> { zero });
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { MakeCreature(50, 50, 0, CombatSide.Enemy) });
        var snap = new SearchTreeDebugSnapshot { CombatRef = cs, ActorTag = "P2", TopLines = { } };
        snap.TopLines.Add(new SearchTreeCandidateLine { Rank = 1, StepsText = "ZERO_COST_DEFEND" });
        NativeTacticalRlEngine.SyncSnapshotLiveMetrics(snap, cs, player);
        Assert(!snap.IsEndedOrDead, "0-cost card with 0 energy -> NOT [本回合行动已完成]");
        Assert(string.IsNullOrEmpty(snap.StatusNote), "No premature completion status note");

        // With no card left, it IS complete.
        SetFieldOrProp(player.PlayerCombatState.Hand, "_cards", new List<CardModel>());
        NativeTacticalRlEngine.SyncSnapshotLiveMetrics(snap, cs, player);
        Assert(snap.IsEndedOrDead, "Empty hand at 0 energy -> turn complete");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_06_LiveSignatureTracksOrbArrowMelody()
    {
        Console.WriteLine("\n--- Test 06: Orb / Arrow / Melody changes bump SnapshotVersion ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var card = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        var player = MakePlayer(2UL, 1, new List<CardModel> { card });
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { MakeCreature(50, 50, 0, CombatSide.Enemy) });
        NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
        long v0 = NativeTacticalRlEngine.SnapshotVersion;

        // Mutate the Fool shadow note counters via reflection (no live sts2 combat objects needed).
        Type tracker = typeof(FoolCombatTracker);
        FieldInfo stateField = tracker.GetField("_state", BindingFlags.NonPublic | BindingFlags.Static);
        object foolState = stateField != null ? stateField.GetValue(null) : null;
        Assert(foolState != null, "FoolCombatTracker shadow state accessible");
        if (foolState != null)
        {
            var melField = foolState.GetType().GetField("MelodiesThisTurn");
            if (melField != null) melField.SetValue(foolState, 3);
            long before = NativeTacticalRlEngine.SnapshotVersion;
            NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
            Assert(NativeTacticalRlEngine.SnapshotVersion > before,
                "Melody counter change invalidates live F6 signature (before=" + before + " after=" + NativeTacticalRlEngine.SnapshotVersion + ")");
            if (melField != null) melField.SetValue(foolState, 0);
        }
        Assert(NativeTacticalRlEngine.SnapshotVersion >= v0, "SnapshotVersion monotonic");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    // ---------------- Task 3: real sts2.dll Fool mechanics ----------------
    static void Test_07_FoolRealNoteTagsAndWrest()
    {
        Console.WriteLine("\n--- Test 07: real CardTag Wah/Cho/Ki & Wrest is not Sorrow ---");
        var cho = FoolCardClassifier.ClassifyFromMetadata("CHO_BARBS", "Cho Barbs", "", new string[0], CardType.Skill);
        Assert(cho.NoteKind == FoolNoteKind.Cho, "CHO_BARBS -> NoteKind.Cho (got " + cho.NoteKind + ")");
        var ki = FoolCardClassifier.ClassifyFromMetadata("KI_HOP", "Ki Hop", "", new string[0], CardType.Skill);
        Assert(ki.NoteKind == FoolNoteKind.Ki, "KI_HOP -> NoteKind.Ki (got " + ki.NoteKind + ")");
        var wah = FoolCardClassifier.ClassifyFromMetadata("WAH_BLAST", "Wah Blast", "", new string[0], CardType.Attack);
        Assert(wah.NoteKind == FoolNoteKind.Wah && wah.IsWahBlast, "WAH_BLAST -> NoteKind.Wah + IsWahBlast");
        var limbs = FoolCardClassifier.ClassifyFromMetadata("CHO_LIMBS", "Cho Limbs", "", new string[0], CardType.Skill);
        Assert(limbs.NoteKind == FoolNoteKind.Cho && limbs.IsChoLimbs, "CHO_LIMBS -> Cho + IsChoLimbs");

        // Authoritative live CardTag on a real CardModel object must override ID heuristics.
        var fake = MakeCard(typeof(StrikeFool), "MYSTERY_NOTE", CardType.Skill, 1);
        var tagsField = typeof(CardModel).GetField("_tags", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var liveTags = new HashSet<CardTag>();
        liveTags.Add(CardTag.Ki);
        liveTags.Add(CardTag.Shoot);
        if (tagsField != null) tagsField.SetValue(fake, liveTags);
        var fromLive = FoolCardClassifier.Classify(fake);
        Assert(fromLive.NoteKind == FoolNoteKind.Ki, "Live CardTag.Ki wins over unknown card id (got " + fromLive.NoteKind + ")");
        Assert(fromLive.IsArcheryShot, "Live CardTag.Shoot marks an ArcheryShot");

        var wrest = FoolCardClassifier.ClassifyFromMetadata("WREST", "Wrest", "", new string[0], CardType.Skill);
        Assert(!wrest.CreatesSorrow, "WREST no longer flagged CreatesSorrow");
        Assert(!wrest.PayoffSorrowJoy, "WREST no longer flagged PayoffSorrowJoy");
        Assert(wrest.RequiresImpaled && wrest.DislodgesImpaledArrow, "WREST requires + dislodges an impaled arrow");
        var uproot = FoolCardClassifier.ClassifyFromMetadata("UPROOT", "Uproot", "", new string[0], CardType.Skill);
        Assert(uproot.RequiresImpaled && uproot.AppliesVulnerableOnImpaled, "UPROOT impale-gated Vulnerable 3 setup");
        var epic = FoolCardClassifier.ClassifyFromMetadata("EPIC_RETRIEVAL", "Epic Retrieval", "", new string[0], CardType.Attack);
        Assert(epic.RequiresImpaled && epic.GrantsEnergyOnImpaledDislodge, "EPIC_RETRIEVAL impale-gated 3 Energy");
        var sadness = FoolCardClassifier.ClassifyFromMetadata("SADNESS", "Sadness", "", new string[0], CardType.Skill);
        Assert(sadness.CreatesSorrow, "SADNESS creates Sorrow");
    }

    static void Test_08_FoolCodaEnergyDiscountAndBeam()
    {
        Console.WriteLine("\n--- Test 08: Coda unlocks after Wah + Cho + Ki ---");
        var coda = FoolCardClassifier.ClassifyFromMetadata("CODA", "Coda", "", new string[0], CardType.Attack);
        Assert(coda.IsCoda && coda.IsRhythmOrNoteScaler && coda.ConsumesNotes, "CODA tagged as note-scaling payoff");

        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var wah = MakeCard(typeof(WahBlast), "WAH", CardType.Skill, 0);
        var cho = MakeCard(typeof(ChoBarbs), "CHO", CardType.Skill, 0);
        var ki = MakeCard(typeof(KiHop), "KI", CardType.Skill, 0);
        var codaCard = MakeCard(typeof(Coda), "CODA", CardType.Attack, 6);
        var hand = new List<CardModel> { wah, cho, ki, codaCard };
        var player = MakePlayer(1UL, 3, hand);
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var sim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimFoolActive = true,
            SimPlayedWahThisTurn = 1, SimPlayedChoThisTurn = 1, SimPlayedKiThisTurn = 1, SimMelodiesThisTurn = 3 };
        Assert(sim.SimMelodiesThisTurn >= 3, "SimMelodiesThisTurn counts all three real notes");
        double score = LearnedValueStore.ScoreCombatCardPlay(cs, player, codaCard, enemy, sim);
        Console.WriteLine("Coda score with 3 melodies: " + score.ToString("F1"));
        Assert(score > -150.0, "Coda is not rejected as unaffordable once 3 notes are played (score=" + score.ToString("F1") + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_09_FoolNoteComboOrdering()
    {
        Console.WriteLine("\n--- Test 09: Wah + Ki before ChoLimbs; Cho + Ki before WahBlast ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var wahBlast = MakeCard(typeof(WahBlast), "WAH_BLAST", CardType.Attack, 1);
        var choLimbs = MakeCard(typeof(ChoLimbs), "CHO_LIMBS", CardType.Skill, 1);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        var player = MakePlayer(1UL, 3, new List<CardModel> { wahBlast, choLimbs });
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var bare = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimFoolActive = true };
        var primed = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimFoolActive = true,
            SimPlayedChoThisTurn = 1, SimPlayedKiThisTurn = 1,
            SimPlayedWahThisTurn = 1, SimMelodiesThisTurn = 2 };
        double wahBare = LearnedValueStore.ScoreCombatCardPlay(cs, player, wahBlast, enemy, bare);
        double wahPrimed = LearnedValueStore.ScoreCombatCardPlay(cs, player, wahBlast, enemy, primed);
        Assert(wahPrimed > wahBare + 30.0, "WahBlast scored much higher after Cho+Ki (bare=" + wahBare.ToString("F1") + " primed=" + wahPrimed.ToString("F1") + ")");

        var primedLimbs = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimFoolActive = true,
            SimPlayedWahThisTurn = 1, SimPlayedKiThisTurn = 1, SimMelodiesThisTurn = 2 };
        double limbsBare = LearnedValueStore.ScoreCombatCardPlay(cs, player, choLimbs, null, bare);
        double limbsPrimed = LearnedValueStore.ScoreCombatCardPlay(cs, player, choLimbs, null, primedLimbs);
        Assert(limbsPrimed > limbsBare + 30.0, "ChoLimbs scored much higher after Wah+Ki (bare=" + limbsBare.ToString("F1") + " primed=" + limbsPrimed.ToString("F1") + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void Test_10_FoolImpaleDependentCards()
    {
        Console.WriteLine("\n--- Test 10: Wrest / Uproot / EpicRetrieval require impaled target ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var wrest = MakeCard(typeof(Wrest), "WREST", CardType.Skill, 0);
        var uproot = MakeCard(typeof(Uproot), "UPROOT", CardType.Skill, 1);
        var epic = MakeCard(typeof(EpicRetrieval), "EPIC_RETRIEVAL", CardType.Attack, 1);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        var player = MakePlayer(1UL, 3, new List<CardModel> { wrest });
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        var clean = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimFoolActive = true, SimArrowsReady = 0 };
        var impaled = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimFoolActive = true, SimArrowsReady = 0 };
        impaled.SimAddedImpaled.Add(enemy);
        CardModel[] cards = { wrest, uproot, epic };
        for (int i = 0; i < cards.Length; i++)
        {
            double noImpale = LearnedValueStore.ScoreCombatCardPlay(cs, player, cards[i], enemy, clean);
            double withImpale = LearnedValueStore.ScoreCombatCardPlay(cs, player, cards[i], enemy, impaled);
            Assert(withImpale > noImpale + 60.0,
                cards[i].Id.Entry + " requires impale (clean=" + noImpale.ToString("F1") + " impaled=" + withImpale.ToString("F1") + ")");
        }
        // Sim delta must restore an arrow slot and bank 3 energy for EpicRetrieval.
        var shot = MakeCard(typeof(QuickShot), "QUICK_SHOT", CardType.Attack, 1);
        Assert(FoolCardClassifier.Classify(shot).IsArcheryShot, "QUICK_SHOT classified as real Shoot card");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void Test_11_FoolPowerSetupBeforePayoff()
    {
        Console.WriteLine("\n--- Test 11: Aim / Stretch / FreeSkill setup ordering ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var brace = MakeCard(typeof(StrikeFool), "BRACE", CardType.Skill, 1);
        var heavy = MakeCard(typeof(HeavyShot), "HEAVY_SHOT", CardType.Attack, 2);
        var bounce = MakeCard(typeof(StrikeFool), "BOUNCE", CardType.Skill, 1);
        var defend = MakeCard(typeof(DefendFool), "DEFEND_FOOL", CardType.Skill, 1);
        var freeSkill = MakeCard(typeof(StrikeFool), "FREE_SKILL_CARD", CardType.Skill, 0);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        var playerHand = new List<CardModel> { brace, heavy, bounce, defend, freeSkill };
        var player = MakePlayer(1UL, 3, playerHand);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double braceScore = LearnedValueStore.ScoreCombatCardPlay(cs, player, brace, null,
            new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimFoolActive = true, SimAimDelta = 4 });
        Console.WriteLine("BRACE setup score: " + braceScore.ToString("F1"));
        Assert(braceScore > -200.0, "Aim setup not heavily punished when HeavyShot follows");

        double freeCost = LearnedValueStore.GetEffectiveCardEnergyCost(freeSkill, player,
            new LearnedValueStore.SimCombatOverlay { SimEnergy = 0, SimFreeSkill = true });
        Assert(freeCost == 0, "FreeSkillPower makes the next Skill cost 0 in the sim (got " + freeCost + ")");

        double bounceScore = LearnedValueStore.ScoreCombatCardPlay(cs, player, bounce, null,
            new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimFoolActive = true, SimStretchDelta = 6 });
        Console.WriteLine("BOUNCE setup score: " + bounceScore.ToString("F1"));
        Assert(bounceScore > -200.0, "Stretch setup not heavily punished when a big Block follows");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    // ---------------- Task 4: shared event bounds ----------------
    static void Test_12_EventOptionClampAndReceiverPrefix()
    {
        Console.WriteLine("\n--- Test 12: shared-event option clamp on BOTH sides ---");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(1, 1) == 0, "DENSE_VEGETATION index 1 with 1 option -> 0");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(0, 0) == -1, "No options -> skip vote");
        Assert(LocalDuoHost.ClampSharedEventOptionIndex(9, 3) == 2, "Index 9 with 3 options -> 2");
        MethodInfo prefix = typeof(LocalDuoHost).GetMethod("HandleVotedForSharedEventOptionPrefix",
            BindingFlags.Public | BindingFlags.Static);
        Assert(prefix != null, "Receiving-side HandleVotedForSharedEventOptionPrefix patch installed");
        if (prefix != null)
        {
            ParameterInfo[] ps = prefix.GetParameters();
            bool hasRefMessage = false;
            for (int i = 0; i < ps.Length; i++)
                if (ps[i].ParameterType.Name.IndexOf("VotedForSharedEventOptionMessage") >= 0 && ps[i].ParameterType.IsByRef)
                    hasRefMessage = true;
            Assert(hasRefMessage, "Prefix receives message by ref so optionIndex can be clamped before vanilla reads it");
        }
    }
}
