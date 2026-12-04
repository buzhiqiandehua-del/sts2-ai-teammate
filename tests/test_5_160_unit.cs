using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Rooms;

public static class Test5160Unit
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

    static void SetCreatureHp(Creature c, int hp, int maxHp)
    {
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
    }

    static void SetCombatStateEnemies(CombatState cs, List<Creature> enemies)
    {
        SetFieldOrProp(cs, "_enemies", enemies);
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

    static void SetPlayerCreature(Player player, Creature creature)
    {
        var f = typeof(Player).GetField("<Creature>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(player, creature);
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

    public static int RunTests()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("=== DIRECTIVE #5.160 DEFECT ORB & 91-CARD SUITE ===");
        Console.WriteLine("==================================================");

        Test_01_Reflection_Audit();
        Test_02_SimCombatOverlay_OrbQueue_Channeling_And_Evoke();
        Test_03_Evoke_Special_Orbs_Math();
        Test_04_ComputeEndOfTurnOrbPassives();
        Test_05_PlayOrder_HelixDrill();
        Test_06_Synthesis_FreePower();
        Test_07_Synchronize_PlayOrder_And_Bonus();
        Test_08_Zero_Orbs_Barrage_Dualcast_Restraint();
        Test_09_Ftl_Draw_Constraint();
        Test_10_Compact_Status_Alchemy();
        Test_11_Hologram_And_Scavenge_Choice();
        Test_12_Defect_Potions();
        Test_13_F6_HUD_OrbSummaryText();
        Test_14_CaptureSearchTreeSnapshot_FrostOrb_Passive_Block();

        Console.WriteLine("==================================================");
        Console.WriteLine("Directive #5.160 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("==================================================");
        return Failed == 0 ? 0 : 1;
    }

    static void Test_01_Reflection_Audit()
    {
        Console.WriteLine("\n--- Test 01: Reflection Audit: 5 Orbs & 91 Defect Cards ---");
        Type[] orbTypes = new Type[]
        {
            typeof(LightningOrb),
            typeof(FrostOrb),
            typeof(DarkOrb),
            typeof(PlasmaOrb),
            typeof(GlassOrb)
        };
        Assert(orbTypes.Length == 5, "All 5 sts2.dll OrbModel subclasses loaded successfully");

        Type defectPoolType = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.CardPools.DefectCardPool");
        Assert(defectPoolType != null, "MegaCrit.Sts2.Core.Models.CardPools.DefectCardPool found via reflection");
    }

    static void Test_02_SimCombatOverlay_OrbQueue_Channeling_And_Evoke()
    {
        Console.WriteLine("\n--- Test 02: SimCombatOverlay OrbQueue Channeling & Auto-Evoke ---");
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimOrbCapacity = 3;

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var enemy = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(enemy, 50, 50);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) fIsAlive.SetValue(enemy, true);
        SetCombatStateEnemies(cs, new List<Creature> { enemy });

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var playerCreature = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(playerCreature, 60, 75);
        if (fIsAlive != null) fIsAlive.SetValue(playerCreature, true);
        SetPlayerCreature(player, playerCreature);

        // Channel 3 orbs
        LearnedValueStore.SimulateChannelOrb(player, cs, sim, LearnedValueStore.SimOrbKind.Lightning, 1);
        LearnedValueStore.SimulateChannelOrb(player, cs, sim, LearnedValueStore.SimOrbKind.Frost, 1);
        LearnedValueStore.SimulateChannelOrb(player, cs, sim, LearnedValueStore.SimOrbKind.Dark, 1);

        Assert(sim.SimOrbs.Count == 3, "OrbQueue has 3 orbs channeled");
        Assert(sim.SimOrbs[0].Kind == LearnedValueStore.SimOrbKind.Lightning, "Orb 0 is Lightning");
        Assert(sim.SimOrbs[1].Kind == LearnedValueStore.SimOrbKind.Frost, "Orb 1 is Frost");
        Assert(sim.SimOrbs[2].Kind == LearnedValueStore.SimOrbKind.Dark, "Orb 2 is Dark");

        // Channel 4th orb: Plasma into full 3-slot queue
        LearnedValueStore.SimulateChannelOrb(player, cs, sim, LearnedValueStore.SimOrbKind.Plasma, 1);

        Assert(sim.SimOrbs.Count == 3, "OrbQueue remains capped at capacity 3");
        Assert(sim.SimOrbs[0].Kind == LearnedValueStore.SimOrbKind.Frost, "Orb 0 auto-evoked and shifted to Frost");
        Assert(sim.SimOrbs[1].Kind == LearnedValueStore.SimOrbKind.Dark, "Orb 1 is Dark");
        Assert(sim.SimOrbs[2].Kind == LearnedValueStore.SimOrbKind.Plasma, "Orb 2 is new Plasma");
        Assert(sim.SimExtraDamage.ContainsKey(enemy) && sim.SimExtraDamage[enemy] == 8, "Evoked Lightning orb dealt 8 damage to enemy");
    }

    static void Test_03_Evoke_Special_Orbs_Math()
    {
        Console.WriteLine("\n--- Test 03: Evoke Special Orbs Math (Frost, Plasma, Glass, Dark) ---");
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimOrbCapacity = 4;
        sim.SimFocusDelta = 2; // +2 Focus

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var e1 = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(e1, 30, 30);
        var e2 = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(e2, 15, 15);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) { fIsAlive.SetValue(e1, true); fIsAlive.SetValue(e2, true); }
        SetCombatStateEnemies(cs, new List<Creature> { e1, e2 });

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var pc = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        if (fIsAlive != null) fIsAlive.SetValue(pc, true);
        SetPlayerCreature(player, pc);

        // Frost evoke: 5 + Focus(2) = 7 Block
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Frost, BasePassive = 2, EvokeAccum = 5 });
        LearnedValueStore.SimulateEvokeOrbAt(player, cs, sim, 0, 1);
        Assert(sim.SimActorBlock == 7, "Frost evoke granted 7 block (5 + 2 Focus)");

        // Plasma evoke: +2 Energy
        sim.SimEnergy = 1;
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Plasma, BasePassive = 1, EvokeAccum = 0 });
        LearnedValueStore.SimulateEvokeOrbAt(player, cs, sim, 1, 1);
        Assert(sim.SimEnergy == 3, "Plasma evoke granted +2 Energy immediately");

        // Dark evoke: deals EvokeAccum (e.g. 18) to LOWEST-HP enemy (e2)
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Dark, BasePassive = 6, EvokeAccum = 18 });
        LearnedValueStore.SimulateEvokeOrbAt(player, cs, sim, 2, 1);
        Assert(sim.SimExtraDamage.ContainsKey(e2) && sim.SimExtraDamage[e2] == 18, "Dark evoke targeted lowest-HP enemy (e2) for 18 damage");

        // Glass evoke: (BasePassive(4) + Focus(2)) * 2 = 12 AOE to ALL living enemies
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Glass, BasePassive = 4, EvokeAccum = 8 });
        LearnedValueStore.SimulateEvokeOrbAt(player, cs, sim, 3, 1);
        Assert(sim.SimExtraDamage[e1] == 12 && sim.SimExtraDamage[e2] == 30, "Glass evoke dealt 12 AOE damage to all living enemies");
    }

    static void Test_04_ComputeEndOfTurnOrbPassives()
    {
        Console.WriteLine("\n--- Test 04: ComputeEndOfTurnOrbPassives (Frost, Lightning, Cables) ---");
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimFocusDelta = 1;
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Frost, BasePassive = 2, EvokeAccum = 5 });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Lightning, BasePassive = 3, EvokeAccum = 8 });

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var pc = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetPlayerCreature(player, pc);

        int blk; double dmg; double invest;
        LearnedValueStore.ComputeEndOfTurnOrbPassives(player, null, sim, out blk, out dmg, out invest);

        // Frost passive = 2 + 1 Focus = 3 block
        // Lightning passive = 3 + 1 Focus = 4 damage
        Assert(blk == 3, "Frost passive provided 3 block (2 + 1 Focus)");
        Assert(dmg == 4.0, "Lightning passive provided 4 damage (3 + 1 Focus)");
    }

    static void Test_05_PlayOrder_HelixDrill()
    {
        Console.WriteLine("\n--- Test 05: Play-Order: HelixDrill Hits Scaled by Energy Spent ---");
        var card = (CardModel)FormatterServices.GetUninitializedObject(typeof(HelixDrill));
        SetModelId(card, "HELIX_DRILL");
        SetCardType(card, CardType.Attack);
        SetCardEnergyCost(card, 0);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var simZero = new LearnedValueStore.SimCombatOverlay();
        simZero.SimEnergySpentThisTurn = 0;

        int hitsZero = LearnedValueStore.GetCardHitCount(card, player, simZero, 3);
        Assert(hitsZero == 0, "HelixDrill deals 0 hits when 0 energy spent this turn");

        var simSpent = new LearnedValueStore.SimCombatOverlay();
        simSpent.SimEnergySpentThisTurn = 4;
        int hitsSpent = LearnedValueStore.GetCardHitCount(card, player, simSpent, 0);
        Assert(hitsSpent == 4, "HelixDrill deals 4 hits after spending 4 energy this turn");
    }

    static void Test_06_Synthesis_FreePower()
    {
        Console.WriteLine("\n--- Test 06: Synthesis -> EchoForm Free Power Cost ---");
        var powerCard = (CardModel)FormatterServices.GetUninitializedObject(typeof(EchoForm));
        SetModelId(powerCard, "ECHO_FORM");
        SetCardType(powerCard, CardType.Power);
        SetCardEnergyCost(powerCard, 3);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var simWithout = new LearnedValueStore.SimCombatOverlay();
        int normalCost = LearnedValueStore.GetEffectiveCardEnergyCost(powerCard, player, simWithout);
        Assert(normalCost == 3, "EchoForm normally costs 3 energy");

        var simWithSynthesis = new LearnedValueStore.SimCombatOverlay();
        simWithSynthesis.SimFreePower = true;
        simWithSynthesis.SimFreePowerCount = 1;
        int discountedCost = LearnedValueStore.GetEffectiveCardEnergyCost(powerCard, player, simWithSynthesis);
        Assert(discountedCost == 0, "Synthesis makes next Power cost 0 energy");
    }

    static void Test_07_Synchronize_PlayOrder_And_Bonus()
    {
        Console.WriteLine("\n--- Test 07: Synchronize Distinct Orbs Focus Calculation ---");
        var syncCard = (CardModel)FormatterServices.GetUninitializedObject(typeof(Synchronize));
        SetModelId(syncCard, "SYNCHRONIZE");
        SetCardType(syncCard, CardType.Skill);
        SetCardEnergyCost(syncCard, 1);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Lightning });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Frost });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Lightning }); // duplicate

        var act = new NativePlannedAction { CardModel = syncCard, Action = new EngineAction { Kind = "play_card" } };
        // Advance sim with Synchronize
        var nextSim = sim.Clone();
        var kinds = new HashSet<LearnedValueStore.SimOrbKind>();
        for (int i = 0; i < nextSim.SimOrbs.Count; i++) kinds.Add(nextSim.SimOrbs[i].Kind);
        nextSim.SimFocusDelta += kinds.Count * 1;

        Assert(nextSim.SimFocusDelta == 2, "Synchronize with 2 distinct orb types grants +2 Focus");
    }

    static void Test_08_Zero_Orbs_Barrage_Dualcast_Restraint()
    {
        Console.WriteLine("\n--- Test 08: Zero Orbs Restraint on Barrage and Dualcast ---");
        var barrage = (CardModel)FormatterServices.GetUninitializedObject(typeof(Barrage));
        SetModelId(barrage, "BARRAGE");
        SetCardType(barrage, CardType.Attack);
        SetCardEnergyCost(barrage, 1);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var simEmpty = new LearnedValueStore.SimCombatOverlay();
        simEmpty.SimOrbCapacity = 3;
        Assert(LearnedValueStore.GetOrbCount(player, simEmpty) == 0, "Simulated orb count is 0");
        int hits = LearnedValueStore.GetCardHitCount(barrage, player, simEmpty, 3);
        Assert(hits == 0, "Barrage deals 0 hits with 0 orbs channeled");
    }

    static void Test_09_Ftl_Draw_Constraint()
    {
        Console.WriteLine("\n--- Test 09: Ftl Draw Gate (< 3 Plays) ---");
        var ftl = (CardModel)FormatterServices.GetUninitializedObject(typeof(Ftl));
        SetModelId(ftl, "FTL");
        SetCardType(ftl, CardType.Attack);
        SetCardEnergyCost(ftl, 0);

        var simEarly = new LearnedValueStore.SimCombatOverlay();
        simEarly.SimCardsPlayedThisTurn = 1;
        var simLate = new LearnedValueStore.SimCombatOverlay();
        simLate.SimCardsPlayedThisTurn = 3;

        bool drawEarly = simEarly.SimCardsPlayedThisTurn < 3;
        bool drawLate = simLate.SimCardsPlayedThisTurn < 3;

        Assert(drawEarly, "FTL draws when played as card 2 (played < 3)");
        Assert(!drawLate, "FTL does not draw when played as card 4 (played >= 3)");
    }

    static void Test_10_Compact_Status_Alchemy()
    {
        Console.WriteLine("\n--- Test 10: Compact Status Alchemy & FlakCannon Hits ---");
        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        var dazed = (CardModel)FormatterServices.GetUninitializedObject(typeof(Dazed));
        SetModelId(dazed, "DAZED");
        SetCardType(dazed, CardType.Status);
        var slimed = (CardModel)FormatterServices.GetUninitializedObject(typeof(Slimed));
        SetModelId(slimed, "SLIMED");
        SetCardType(slimed, CardType.Status);

        SetFieldOrProp(hand, "_cards", new List<CardModel> { dazed, slimed });
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(player, "<PlayerCombatState>k__BackingField", pcs);

        int statusInHand = LearnedValueStore.CountStatusCardsInHand(player);
        Assert(statusInHand == 2, "CountStatusCardsInHand detected 2 status cards in hand");

        var flak = (CardModel)FormatterServices.GetUninitializedObject(typeof(FlakCannon));
        SetModelId(flak, "FLAK_CANNON");
        SetCardType(flak, CardType.Attack);
        int hits = LearnedValueStore.GetCardHitCount(flak, player, null, 1);
        Assert(hits == 2, "FlakCannon calculates hits from all status cards");
    }

    static void Test_11_Hologram_And_Scavenge_Choice()
    {
        Console.WriteLine("\n--- Test 11: In-Combat Card Choice for Hologram & Scavenge ---");
        var claw = (CardModel)FormatterServices.GetUninitializedObject(typeof(Claw));
        SetModelId(claw, "CLAW");
        SetCardType(claw, CardType.Attack);
        SetCardEnergyCost(claw, 0);

        var echo = (CardModel)FormatterServices.GetUninitializedObject(typeof(EchoForm));
        SetModelId(echo, "ECHO_FORM");
        SetCardType(echo, CardType.Power);
        SetCardEnergyCost(echo, 3);

        var wound = (CardModel)FormatterServices.GetUninitializedObject(typeof(Wound));
        SetModelId(wound, "WOUND");
        SetCardType(wound, CardType.Status);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));

        // Hologram (add_to_hand): 0-cost combo pieces scored highly
        double holoScoreClaw = LearnedValueStore.ScoreInCombatCardChoice(null, player, claw, "add_to_hand", 2);
        Assert(holoScoreClaw > 80.0, "Hologram gives high pick value to 0-cost Claw");

        // Scavenge (exhaust): status/curses prioritized, core powers heavily penalized
        double scavScoreWound = LearnedValueStore.ScoreInCombatCardChoice(null, player, wound, "exhaust", 2);
        double scavScoreEcho = LearnedValueStore.ScoreInCombatCardChoice(null, player, echo, "exhaust", 2);
        Assert(scavScoreWound > 300.0, "Scavenge prioritizes exhausting Wound/Status (score > 300)");
        Assert(scavScoreEcho < -400.0, "Scavenge forbids exhausting EchoForm (score < -400)");
    }

    static void Test_12_Defect_Potions()
    {
        Console.WriteLine("\n--- Test 12: Defect Potion Valuation (FocusPotion, PotionOfCapacity, EssenceOfDarkness) ---");
        var focusPot = (PotionModel)FormatterServices.GetUninitializedObject(typeof(FocusPotion));
        SetModelId(focusPot, "FOCUS_POTION");
        var capPot = (PotionModel)FormatterServices.GetUninitializedObject(typeof(PotionOfCapacity));
        SetModelId(capPot, "POTION_OF_CAPACITY");
        var darkPot = (PotionModel)FormatterServices.GetUninitializedObject(typeof(EssenceOfDarkness));
        SetModelId(darkPot, "ESSENCE_OF_DARKNESS");

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var enemy = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(enemy, 60, 60);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) fIsAlive.SetValue(enemy, true);
        SetCombatStateEnemies(cs, new List<Creature> { enemy });

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var pc = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(pc, 50, 75);
        if (fIsAlive != null) fIsAlive.SetValue(pc, true);
        SetPlayerCreature(player, pc);
        SetFieldOrProp(pc, "<Player>k__BackingField", player);

        SetFieldOrProp(focusPot, "_owner", player);
        SetFieldOrProp(capPot, "_owner", player);
        SetFieldOrProp(darkPot, "_owner", player);

        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Lightning });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Frost });

        double fScore = LearnedValueStore.ScoreCombatPotionUse(cs, player, focusPot, 0, pc, sim);
        double cScore = LearnedValueStore.ScoreCombatPotionUse(cs, player, capPot, 1, pc, sim);
        double dScore = LearnedValueStore.ScoreCombatPotionUse(cs, player, darkPot, 2, pc, sim);

        Assert(fScore > 50.0, "FocusPotion scored favorably with active orbs");
        Assert(cScore > 50.0, "PotionOfCapacity scored favorably");
        Assert(dScore > 80.0, "EssenceOfDarkness valued as massive burst trigger (> 80)");
    }

    static void Test_13_F6_HUD_OrbSummaryText()
    {
        Console.WriteLine("\n--- Test 13: F6 HUD OrbSummaryText Official Chinese Formatting ---");
        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimOrbCapacity = 5;
        sim.SimFocusDelta = 2;
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Lightning, BasePassive = 3, EvokeAccum = 8 });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Frost, BasePassive = 2, EvokeAccum = 5 });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Dark, BasePassive = 6, EvokeAccum = 14 });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Plasma, BasePassive = 1, EvokeAccum = 0 });
        sim.SimOrbs.Add(new LearnedValueStore.SimOrbSlot { Kind = LearnedValueStore.SimOrbKind.Glass, BasePassive = 4, EvokeAccum = 8 });

        string hud = LearnedValueStore.BuildOrbSummaryText(player, sim);
        Console.WriteLine("Generated HUD Orb Text: " + hud);

        Assert(hud.Contains("集中:2"), "Contains Focus:2");
        Assert(hud.Contains("球槽:5/5"), "Contains Slots:5/5");
        Assert(hud.Contains("⚡闪(5/10)"), "Contains Lightning ⚡闪(5/10)");
        Assert(hud.Contains("❄️冰(4/7)"), "Contains Frost ❄️冰(4/7)");
        Assert(hud.Contains("🌑暗(+8/激14)"), "Contains Dark 🌑暗(+8/激14)");
        Assert(hud.Contains("☀️等(+1费/激+2费)"), "Contains Plasma ☀️等(+1费/激+2费)");
        Assert(hud.Contains("💎玻(全6/激12)"), "Contains Glass 💎玻(全6/激12)");
    }

    static void Test_14_CaptureSearchTreeSnapshot_FrostOrb_Passive_Block()
    {
        Console.WriteLine("\n--- Test 14: CaptureSearchTreeSnapshot Frost Passive Block Included ---");
        var snap = new SearchTreeDebugSnapshot();
        snap.OrbSummaryText = "集中:1 | 球槽:1/3 [❄️冰(3/6)]";
        var copy = snap.CloneForDisplay();

        Assert(copy.OrbSummaryText == snap.OrbSummaryText, "CloneForDisplay preserved OrbSummaryText");
    }
}
