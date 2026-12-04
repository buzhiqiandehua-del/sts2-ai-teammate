using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

// ============================================================================
// Directive #5.166 - Acceptance unit suite
//   T1: unblocked + non-lethal Thorns/FlameBarrier/Reflect hold-fire
//   T2: Ironclad (90 cards) mechanics: Thrash, PactsEnd, ForgottenRitual, Dismantle,
//       Spite, TearAsunder, MoltenFist, Unrelenting/ExpectAFight, Tank
//   T3: cross-class draft universality + Star/Osty/Orb/Fool resource locks
// ============================================================================
public static class Test5166Unit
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

    // ---------------- infrastructure ----------------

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
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static void SetModelId(object model, string entry)
    {
        Type t = model.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField("<Id>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(model, new ModelId("sts2", entry)); return; }
            t = t.BaseType;
        }
    }

    static Type CardTypeByName(string typeName)
    {
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        Type t = types.FirstOrDefault(x => x.Name == typeName && typeof(CardModel).IsAssignableFrom(x));
        if (t == null) throw new InvalidOperationException("card type not found: " + typeName);
        return t;
    }

    /// <summary>Real, fully-initialized card instance (DynamicVars / star cost available).</summary>
    static CardModel RealCard(string typeName)
    {
        Type t = CardTypeByName(typeName);
        try { return (CardModel)Activator.CreateInstance(t, true); }
        catch { return (CardModel)FormatterServices.GetUninitializedObject(t); }
    }

    static void SetCardEnergyCost(CardModel card, int cost)
    {
        SetFieldOrProp(card, "<CanonicalEnergyCost>k__BackingField", cost);
        try
        {
            PropertyInfo prop = typeof(CardModel).GetProperty("EnergyCost");
            if (prop != null)
            {
                object ecObj = FormatterServices.GetUninitializedObject(prop.PropertyType);
                FieldInfo fCanon = prop.PropertyType.GetField("<Canonical>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fCanon != null) fCanon.SetValue(ecObj, cost);
                prop.SetValue(card, ecObj, null);
            }
        }
        catch { }
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        FieldInfo fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, true);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        var powers = new List<PowerModel>();
        SetFieldOrProp(c, "<Powers>k__BackingField", powers);
        SetFieldOrProp(c, "_powers", powers);
        return c;
    }

    static void AddPower(Creature c, string powerTypeName, string entry, int amount)
    {
        Type t = typeof(PowerModel).Assembly.GetTypes().FirstOrDefault(x => x.Name == powerTypeName);
        if (t == null) throw new InvalidOperationException("power type not found: " + powerTypeName);
        var pw = (PowerModel)FormatterServices.GetUninitializedObject(t);
        SetModelId(pw, entry);
        SetFieldOrProp(pw, "_amount", amount);
        SetFieldOrProp(pw, "<Amount>k__BackingField", amount);
        var list = c.Powers as List<PowerModel>;
        if (list == null)
        {
            list = new List<PowerModel>();
            SetFieldOrProp(c, "<Powers>k__BackingField", list);
            SetFieldOrProp(c, "_powers", list);
        }
        list.Add(pw);
    }

    static void SetIntent(Creature enemy, AbstractIntent intent)
    {
        MonsterModel monster = enemy.Monster;
        if (monster == null)
        {
            Type concrete = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(
                t => t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t));
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(concrete);
            SetModelId(monster, "TEST_MONSTER");
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        var move = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(move, "<Intents>k__BackingField", new List<AbstractIntent> { intent });
        SetFieldOrProp(monster, "<NextMove>k__BackingField", move);
    }

    static Player MakePlayer(ulong netId, int energy, int hp, int maxHp, int block, List<CardModel> handCards)
    {
        var c = MakeCreature(hp, maxHp, block, CombatSide.Player);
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

    /// <summary>Player with a real CharacterModel (its Id drives the cross-class logic).</summary>
    static Player MakeDraftPlayer(string characterTypeName, List<CardModel> deck)
    {
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        Type charT = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(
            t => t.Name == characterTypeName && typeof(CharacterModel).IsAssignableFrom(t) && !t.IsAbstract);
        if (charT == null) throw new InvalidOperationException("character type not found: " + characterTypeName);
        var ch = (CharacterModel)Activator.CreateInstance(charT, true);
        SetFieldOrProp(p, "<Character>k__BackingField", ch);
        var pile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(pile, "_cards", deck);
        SetFieldOrProp(pile, "<Cards>k__BackingField", deck);
        SetFieldOrProp(p, "<Deck>k__BackingField", pile);
        return p;
    }

    static CardModel StrikeJunk()
    {
        CardModel c = RealCard("StrikeIronclad");
        SetCardEnergyCost(c, 1);
        return c;
    }

    // ---------------- entry point ----------------

    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.166 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");

        Test_01_ThornsHoldFireSingleTarget();
        Test_02_ThornsHoldFireAoe();
        Test_03_ThornsStillAllowsLethal();
        Test_04_ThornsAllowedWithFullBlockAndNoIncoming();
        Test_05_BeamTerminalThornsEndTurnBeatsChip();
        Test_06_BeamTerminalThornsLethalStillWins();
        Test_07_ThrashDefersToKeyAttack();
        Test_08_ThrashRewardsJunkHand();
        Test_09_PactsEndExhaustGate();
        Test_10_ForgottenRitualExhaustOrdering();
        Test_11_DismantleVulnerableHitCount();
        Test_12_SpiteNeedsHpLoss();
        Test_13_TearAsunderHpLossScaling();
        Test_14_MoltenFistVulnerableBonus();
        Test_15_UnrelentingExpectAFightOrdering();
        Test_16_TankHeavyIncoming();
        Test_17_CrossClassVersatileBeatsStarLocked();
        Test_18_CrossClassVersatileBeatsOstyLocked();
        Test_19_CrossClassVersatileBeatsOrbLocked();
        Test_20_NecrobinderDraftBlockExtracted();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.166 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 1: Thorns hold-fire ----------------

    static void Test_01_ThornsHoldFireSingleTarget()
    {
        Console.WriteLine("\n--- Test 01: unblocked non-lethal single-target Thorns -> strike score < 0 ---");
        CardModel strike = RealCard("StrikeIronclad");
        SetCardEnergyCost(strike, 1);
        Creature thorn = MakeCreature(45, 45, 0, CombatSide.Enemy);
        AddPower(thorn, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(thorn, new SingleAttackIntent(12));
        var p = MakePlayer(1UL, 3, 50, 70, 0, new List<CardModel> { strike });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { thorn });

        double score = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, thorn);
        Console.WriteLine("  Strike into Thorns(3) score = " + score.ToString("F2"));
        Assert(score < 0.0, "Strike into unblocked non-lethal Thorns scores < 0 (got " + score.ToString("F2") + ")");
        Assert(score < -18.0, "Strike penalty is decisive (< -18, got " + score.ToString("F2") + ")");

        // No Thorns on the board -> the same strike must stay clearly positive.
        Creature plain = MakeCreature(45, 45, 0, CombatSide.Enemy);
        SetIntent(plain, new SingleAttackIntent(12));
        var cs2 = MakeCombatState(new List<Player> { p }, new List<Creature> { plain });
        double clean = LearnedValueStore.ScoreCombatCardPlay(cs2, p, strike, plain);
        Console.WriteLine("  Strike into plain enemy score = " + clean.ToString("F2"));
        Assert(clean > 0.0, "Strike into a non-Thorns enemy still scores > 0 (got " + clean.ToString("F2") + ")");
    }

    static void Test_02_ThornsHoldFireAoe()
    {
        Console.WriteLine("\n--- Test 02: AoE attack eats EVERY body's Thorns ---");
        CardModel cleave = RealCard("Thunderclap");
        SetCardEnergyCost(cleave, 1);
        Creature t1 = MakeCreature(45, 45, 0, CombatSide.Enemy);
        AddPower(t1, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(t1, new SingleAttackIntent(10));
        Creature t2 = MakeCreature(45, 45, 0, CombatSide.Enemy);
        AddPower(t2, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(t2, new SingleAttackIntent(10));
        var p = MakePlayer(1UL, 3, 50, 70, 0, new List<CardModel> { cleave });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { t1, t2 });

        double aoeScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, cleave, null);
        Console.WriteLine("  Cleave into 2x Thorns(3) score = " + aoeScore.ToString("F2"));
        Assert(aoeScore < 0.0, "AoE into two Thorned bodies scores < 0 (got " + aoeScore.ToString("F2") + ")");

        int reflect;
        int total = LearnedValueStore.EstimateTotalAttackReflectHp(cleave, cs, null, 1, 8.0, null, out reflect);
        Assert(reflect == 2, "AoE reflect is charged on both Thorned bodies (carriers=" + reflect + ")");
        Assert(total == 6, "AoE reflect total = 3+3 (got " + total + ")");
    }

    static void Test_03_ThornsStillAllowsLethal()
    {
        Console.WriteLine("\n--- Test 03: lethal attack on a Thorned body is still allowed ---");
        CardModel strike = RealCard("StrikeIronclad");
        SetCardEnergyCost(strike, 1);
        Creature thorn = MakeCreature(5, 45, 0, CombatSide.Enemy);
        AddPower(thorn, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(thorn, new SingleAttackIntent(12));
        var p = MakePlayer(1UL, 3, 50, 70, 0, new List<CardModel> { strike });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { thorn });

        double score = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, thorn);
        Console.WriteLine("  lethal Strike into Thorns(3) score = " + score.ToString("F2"));
        Assert(score > 0.0, "Lethal Strike on a Thorned target keeps a positive score (got " + score.ToString("F2") + ")");
    }

    static void Test_04_ThornsAllowedWithFullBlockAndNoIncoming()
    {
        Console.WriteLine("\n--- Test 04: no unblocked incoming -> chip into Thorns not suppressed ---");
        CardModel strike = RealCard("StrikeIronclad");
        SetCardEnergyCost(strike, 1);
        Creature thorn = MakeCreature(45, 45, 0, CombatSide.Enemy);
        AddPower(thorn, "ThornsPower", "THORNS_POWER", 2);
        // Dormant body: buff intent, no attack -> unblockedDamage == 0.
        SetIntent(thorn, new BuffIntent());
        var p = MakePlayer(1UL, 3, 60, 70, 20, new List<CardModel> { strike });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { thorn });

        double score = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, thorn);
        Console.WriteLine("  Strike into Thorns(2) with no incoming = " + score.ToString("F2"));
        Assert(score > 0.0, "No incoming damage -> attacking Thorns is not force-suppressed (got " + score.ToString("F2") + ")");
    }

    static NativeTacticalRlEngine.BeamNode MakeAttackNode(CardModel card, Creature enemy, int extraDamage, int thornsSelfDmg)
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimThornsSelfDamage = thornsSelfDmg;
        if (extraDamage > 0) sim.SimExtraDamage[enemy] = extraDamage;
        var node = new NativeTacticalRlEngine.BeamNode
        {
            Energy = 0,
            TotalScore = 0.0,
            Sim = sim,
            Steps = new List<NativePlannedAction>
            {
                new NativePlannedAction { CardModel = card, TargetCreature = enemy }
            }
        };
        return node;
    }

    static NativeTacticalRlEngine.BeamNode MakeEndTurnNode()
    {
        return new NativeTacticalRlEngine.BeamNode
        {
            Energy = 0,
            TotalScore = 0.0,
            Sim = new LearnedValueStore.SimCombatOverlay(),
            Steps = new List<NativePlannedAction>()
        };
    }

    static void Test_05_BeamTerminalThornsEndTurnBeatsChip()
    {
        Console.WriteLine("\n--- Test 05: beam terminal — EndTurn beats futile chip into Thorns ---");
        CardModel strike = RealCard("StrikeIronclad");
        SetCardEnergyCost(strike, 1);
        Creature thorn = MakeCreature(45, 45, 0, CombatSide.Enemy);
        AddPower(thorn, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(thorn, new SingleAttackIntent(12));
        var p = MakePlayer(1UL, 3, 50, 70, 0, new List<CardModel> { strike });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { thorn });

        double endTurn = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, MakeEndTurnNode());
        double chip = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, MakeAttackNode(strike, thorn, 6, 3));
        Console.WriteLine("  terminal EndTurn = " + endTurn.ToString("F2") + " | chip = " + chip.ToString("F2"));
        Assert(endTurn > chip, "EndTurn terminal strictly beats chipping Thorns (" + endTurn.ToString("F2") + " > " + chip.ToString("F2") + ")");
    }

    static void Test_06_BeamTerminalThornsLethalStillWins()
    {
        Console.WriteLine("\n--- Test 06: beam terminal — lethal through Thorns still wins ---");
        CardModel strike = RealCard("StrikeIronclad");
        SetCardEnergyCost(strike, 1);
        Creature thorn = MakeCreature(5, 45, 0, CombatSide.Enemy);
        AddPower(thorn, "ThornsPower", "THORNS_POWER", 3);
        SetIntent(thorn, new SingleAttackIntent(12));
        var p = MakePlayer(1UL, 3, 50, 70, 0, new List<CardModel> { strike });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { thorn });

        double endTurn = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, MakeEndTurnNode());
        double lethal = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, MakeAttackNode(strike, thorn, 6, 3));
        Console.WriteLine("  terminal EndTurn = " + endTurn.ToString("F2") + " | lethal = " + lethal.ToString("F2"));
        Assert(lethal > endTurn, "Lethal blow through Thorns still beats EndTurn (" + lethal.ToString("F2") + " > " + endTurn.ToString("F2") + ")");
    }

    // ---------------- Task 2: Ironclad mechanics ----------------

    static void Test_07_ThrashDefersToKeyAttack()
    {
        Console.WriteLine("\n--- Test 07: Thrash defers while a key Attack is still playable ---");
        CardModel thrash = RealCard("Thrash");
        SetCardEnergyCost(thrash, 1);
        CardModel bludgeon = RealCard("Bludgeon");
        SetCardEnergyCost(bludgeon, 3);
        Creature enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(8));

        var pKey = MakePlayer(1UL, 4, 55, 70, 0, new List<CardModel> { thrash, bludgeon });
        var csKey = MakeCombatState(new List<Player> { pKey }, new List<Creature> { enemy });
        double withKey = LearnedValueStore.ScoreCombatCardPlay(csKey, pKey, thrash, enemy);

        var pJunk = MakePlayer(1UL, 4, 55, 70, 0, new List<CardModel> { thrash, StrikeJunk() });
        var csJunk = MakeCombatState(new List<Player> { pJunk }, new List<Creature> { enemy });
        double withJunk = LearnedValueStore.ScoreCombatCardPlay(csJunk, pJunk, thrash, enemy);

        Console.WriteLine("  Thrash score hand[Bludgeon] = " + withKey.ToString("F2") + " | hand[Strike] = " + withJunk.ToString("F2"));
        Assert(withJunk - withKey >= 40.0, "Thrash is suppressed by >= 40 while Bludgeon waits in hand (delta " + (withJunk - withKey).ToString("F2") + ")");
    }

    static void Test_08_ThrashRewardsJunkHand()
    {
        Console.WriteLine("\n--- Test 08: Thrash scales on a junk-only hand ---");
        CardModel thrash = RealCard("Thrash");
        SetCardEnergyCost(thrash, 1);
        Creature enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(8));

        var pLone = MakePlayer(1UL, 4, 55, 70, 0, new List<CardModel> { thrash });
        var csLone = MakeCombatState(new List<Player> { pLone }, new List<Creature> { enemy });
        double lone = LearnedValueStore.ScoreCombatCardPlay(csLone, pLone, thrash, enemy);

        var pFeed = MakePlayer(1UL, 4, 55, 70, 0, new List<CardModel> { thrash, StrikeJunk(), StrikeJunk() });
        var csFeed = MakeCombatState(new List<Player> { pFeed }, new List<Creature> { enemy });
        double feed = LearnedValueStore.ScoreCombatCardPlay(csFeed, pFeed, thrash, enemy);

        Console.WriteLine("  Thrash lone = " + lone.ToString("F2") + " | with 2 junk Attacks = " + feed.ToString("F2"));
        Assert(feed > lone, "Thrash gains value when junk Attacks can be fed to it (" + feed.ToString("F2") + " > " + lone.ToString("F2") + ")");
        Assert(feed > 0.0, "Thrash stays a positive playable score on junk (got " + feed.ToString("F2") + ")");
    }

    static void Test_09_PactsEndExhaustGate()
    {
        Console.WriteLine("\n--- Test 09: PactsEnd requires 3 exhausted cards ---");
        CardModel pacts = RealCard("PactsEnd");
        SetCardEnergyCost(pacts, 0);
        Creature e1 = MakeCreature(30, 30, 0, CombatSide.Enemy);
        Creature e2 = MakeCreature(30, 30, 0, CombatSide.Enemy);
        SetIntent(e1, new SingleAttackIntent(6));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { pacts });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e1, e2 });

        double blocked = LearnedValueStore.ScoreCombatCardPlay(cs, p, pacts, null);
        Console.WriteLine("  PactsEnd with 0 exhausted = " + blocked.ToString("F2"));
        Assert(blocked <= -150.0, "PactsEnd is unplayable below 3 exhausted cards (got " + blocked.ToString("F2") + ")");

        var sim3 = new LearnedValueStore.SimCombatOverlay();
        sim3.SimExhaustedCount = 3;
        double ready = LearnedValueStore.ScoreCombatCardPlay(cs, p, pacts, null, sim3);
        Console.WriteLine("  PactsEnd with 3 exhausted (sim) = " + ready.ToString("F2"));
        Assert(ready > 0.0, "PactsEnd scores positive once the Exhaust condition is met (got " + ready.ToString("F2") + ")");
    }

    static void Test_10_ForgottenRitualExhaustOrdering()
    {
        Console.WriteLine("\n--- Test 10: ForgottenRitual waits for an Exhaust, then cashes in ---");
        CardModel ritual = RealCard("ForgottenRitual");
        SetCardEnergyCost(ritual, 1);
        CardModel trueGrit = RealCard("TrueGrit");
        SetCardEnergyCost(trueGrit, 1);
        Creature enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(9));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { ritual, trueGrit });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double before = LearnedValueStore.ScoreCombatCardPlay(cs, p, ritual, null);
        var simAfter = new LearnedValueStore.SimCombatOverlay();
        simAfter.SimExhaustedCount = 1;
        double after = LearnedValueStore.ScoreCombatCardPlay(cs, p, ritual, null, simAfter);
        Console.WriteLine("  ForgottenRitual before exhaust = " + before.ToString("F2") + " | after = " + after.ToString("F2"));
        Assert(after - before >= 40.0, "ForgottenRitual jumps by >= 40 once something was exhausted (delta " + (after - before).ToString("F2") + ")");
        Assert(before < after, "ForgottenRitual is held before the Exhaust and played after");
    }

    static void Test_11_DismantleVulnerableHitCount()
    {
        Console.WriteLine("\n--- Test 11: Dismantle doubles only on Vulnerable ---");
        CardModel dismantle = RealCard("Dismantle");
        SetCardEnergyCost(dismantle, 1);
        Creature plain = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(plain, new SingleAttackIntent(5));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { dismantle });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { plain });

        double plainDmg = LearnedValueStore.EstimateCardEffectiveDamage(dismantle, p, plain, 1, null, 3);
        double vulnDmg = LearnedValueStore.EstimateCardEffectiveDamage(dismantle, p, plain, 1,
            new LearnedValueStore.SimCombatOverlay(), 3);
        // Vulnerable via a simulated application (1.5x, 2 hits) must beat the single-hit read.
        var simVuln = new LearnedValueStore.SimCombatOverlay();
        simVuln.SimAddedVulnerable.Add(plain);
        double vulnApplied = LearnedValueStore.EstimateCardEffectiveDamage(dismantle, p, plain, 1, simVuln, 3);
        Console.WriteLine("  Dismantle plain=" + plainDmg.ToString("F2") + " vuln=" + vulnApplied.ToString("F2"));
        Assert(plainDmg <= 8.5, "Dismantle vs a non-Vulnerable body = single 8-damage hit (got " + plainDmg.ToString("F2") + ")");
        Assert(vulnApplied >= 23.0, "Dismantle vs Vulnerable = 2 hits x 8 x 1.5 (got " + vulnApplied.ToString("F2") + ")");
        Assert(vulnDmg <= 8.5, "Dismantle without Vulnerable in the sim stays single-hit (got " + vulnDmg.ToString("F2") + ")");
    }

    static void Test_12_SpiteNeedsHpLoss()
    {
        Console.WriteLine("\n--- Test 12: Spite needs a HP loss this turn ---");
        CardModel spite = RealCard("Spite");
        SetCardEnergyCost(spite, 0);
        Creature enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(5));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { spite });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double noLoss = LearnedValueStore.EstimateCardEffectiveDamage(spite, p, enemy, 1, null, 3);
        var simLoss = new LearnedValueStore.SimCombatOverlay();
        simLoss.SimSelfHpLossCount = 1;
        double withLoss = LearnedValueStore.EstimateCardEffectiveDamage(spite, p, enemy, 1, simLoss, 3);
        Console.WriteLine("  Spite no-loss=" + noLoss.ToString("F2") + " after-loss=" + withLoss.ToString("F2"));
        Assert(noLoss <= 5.5, "Spite is a single 5-damage hit before losing HP (got " + noLoss.ToString("F2") + ")");
        Assert(withLoss >= 9.5, "Spite doubles to 10 after a HP loss (got " + withLoss.ToString("F2") + ")");
    }

    static void Test_13_TearAsunderHpLossScaling()
    {
        Console.WriteLine("\n--- Test 13: TearAsunder hit count scales with HP-loss events ---");
        CardModel tear = RealCard("TearAsunder");
        SetCardEnergyCost(tear, 2);
        Creature enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(5));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { tear });
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var sim0 = new LearnedValueStore.SimCombatOverlay();
        int hits0 = LearnedValueStore.GetCardHitCount(tear, p, sim0, 3);
        var sim2 = new LearnedValueStore.SimCombatOverlay();
        sim2.SimSelfHpLossCount = 2;
        int hits2 = LearnedValueStore.GetCardHitCount(tear, p, sim2, 3);
        double dmg0 = LearnedValueStore.EstimateCardEffectiveDamage(tear, p, enemy, 1, sim0, 3);
        double dmg2 = LearnedValueStore.EstimateCardEffectiveDamage(tear, p, enemy, 1, sim2, 3);
        Console.WriteLine("  TearAsunder hits0=" + hits0 + " hits2=" + hits2 + " dmg0=" + dmg0.ToString("F2") + " dmg2=" + dmg2.ToString("F2"));
        Assert(hits2 > hits0, "More HP-loss events produce more hits (" + hits2 + " > " + hits0 + ")");
        Assert(dmg2 > dmg0, "TearAsunder damage scales with HP-loss events (" + dmg2.ToString("F2") + " > " + dmg0.ToString("F2") + ")");
    }

    static void Test_14_MoltenFistVulnerableBonus()
    {
        Console.WriteLine("\n--- Test 14: MoltenFist rewards an already-Vulnerable target ---");
        CardModel fist = RealCard("MoltenFist");
        SetCardEnergyCost(fist, 1);
        Creature plain = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(plain, new SingleAttackIntent(8));
        var p = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { fist });
        var csPlain = MakeCombatState(new List<Player> { p }, new List<Creature> { plain });
        double onPlain = LearnedValueStore.ScoreCombatCardPlay(csPlain, p, fist, plain);

        Creature vuln = MakeCreature(50, 50, 0, CombatSide.Enemy);
        AddPower(vuln, "VulnerablePower", "VULNERABLE", 2);
        SetIntent(vuln, new SingleAttackIntent(8));
        var csVuln = MakeCombatState(new List<Player> { p }, new List<Creature> { vuln });
        double onVuln = LearnedValueStore.ScoreCombatCardPlay(csVuln, p, fist, vuln);

        Console.WriteLine("  MoltenFist on plain = " + onPlain.ToString("F2") + " | on Vulnerable(2) = " + onVuln.ToString("F2"));
        Assert(onVuln > onPlain, "MoltenFist scores higher once the target has Vulnerable (" + onVuln.ToString("F2") + " > " + onPlain.ToString("F2") + ")");
    }

    static void Test_15_UnrelentingExpectAFightOrdering()
    {
        Console.WriteLine("\n--- Test 15: Unrelenting / ExpectAFight precede expensive Attacks ---");
        CardModel expect = RealCard("ExpectAFight");
        SetCardEnergyCost(expect, 3);
        CardModel bludgeon = RealCard("Bludgeon");
        SetCardEnergyCost(bludgeon, 3);
        Creature enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(10));

        var pRich = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { expect, bludgeon });
        var csRich = MakeCombatState(new List<Player> { pRich }, new List<Creature> { enemy });
        double withExpensive = LearnedValueStore.ScoreCombatCardPlay(csRich, pRich, expect, null);

        var pPoor = MakePlayer(1UL, 3, 55, 70, 0, new List<CardModel> { expect, StrikeJunk() });
        var csPoor = MakeCombatState(new List<Player> { pPoor }, new List<Creature> { enemy });
        double withJunk = LearnedValueStore.ScoreCombatCardPlay(csPoor, pPoor, expect, null);

        Console.WriteLine("  ExpectAFight with Bludgeon = " + withExpensive.ToString("F2") + " | with Strike = " + withJunk.ToString("F2"));
        Assert(withExpensive > withJunk + 5.0, "ExpectAFight is boosted by a 2+ cost Attack in hand (delta " + (withExpensive - withJunk).ToString("F2") + ")");
    }

    static void Test_16_TankHeavyIncoming()
    {
        Console.WriteLine("\n--- Test 16: Tank is refused under heavy incoming ---");
        CardModel tank = RealCard("Tank");
        SetCardEnergyCost(tank, 1);
        Creature heavy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(heavy, new SingleAttackIntent(22));
        var pLow = MakePlayer(1UL, 3, 22, 70, 0, new List<CardModel> { tank });
        var csHeavy = MakeCombatState(new List<Player> { pLow }, new List<Creature> { heavy });
        double heavyScore = LearnedValueStore.ScoreCombatCardPlay(csHeavy, pLow, tank, null);

        Creature light = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(light, new SingleAttackIntent(2));
        var pHealthy = MakePlayer(1UL, 3, 65, 70, 12, new List<CardModel> { tank });
        var csLight = MakeCombatState(new List<Player> { pHealthy }, new List<Creature> { light });
        double lightScore = LearnedValueStore.ScoreCombatCardPlay(csLight, pHealthy, tank, null);

        Console.WriteLine("  Tank under 22 incoming = " + heavyScore.ToString("F2") + " | healthy = " + lightScore.ToString("F2"));
        Assert(lightScore > heavyScore, "Tank is worth more when healthy than when facing a crushing hit (" + lightScore.ToString("F2") + " > " + heavyScore.ToString("F2") + ")");
    }

    // ---------------- Task 3: cross-class drafting ----------------

    static void Test_17_CrossClassVersatileBeatsStarLocked()
    {
        Console.WriteLine("\n--- Test 17: versatile foreign > dead StarCost cards ---");
        var deck = new List<CardModel> { StrikeJunk(), StrikeJunk() };
        Player silent = MakeDraftPlayer("Silent", deck);

        double offering = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Offering"), silent, null);
        double adrenaline = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Adrenaline"), silent, null);
        double legSweep = DeckSynergyEvaluator.ScoreCardDraft(RealCard("LegSweep"), silent, null);
        double comet = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Comet"), silent, null);
        double alignment = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Alignment"), silent, null);
        Console.WriteLine("  Offering=" + offering.ToString("F2") + " Adrenaline=" + adrenaline.ToString("F2")
            + " LegSweep=" + legSweep.ToString("F2") + " Comet=" + comet.ToString("F2") + " Alignment=" + alignment.ToString("F2"));
        Assert(offering > comet + 25.0, "Offering outranks dead Comet by > 25 (" + offering.ToString("F2") + " vs " + comet.ToString("F2") + ")");
        Assert(adrenaline > alignment + 25.0, "Adrenaline outranks dead Alignment by > 25 (" + adrenaline.ToString("F2") + " vs " + alignment.ToString("F2") + ")");
        Assert(legSweep > comet, "LegSweep (block+Weak) outranks Comet (" + legSweep.ToString("F2") + " vs " + comet.ToString("F2") + ")");
    }

    static void Test_18_CrossClassVersatileBeatsOstyLocked()
    {
        Console.WriteLine("\n--- Test 18: versatile foreign > Osty-locked cards ---");
        var deck = new List<CardModel> { StrikeJunk() };
        Player silent = MakeDraftPlayer("Silent", deck);

        double offering = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Offering"), silent, null);
        double sicEm = DeckSynergyEvaluator.ScoreCardDraft(RealCard("SicEm"), silent, null);
        Console.WriteLine("  Offering=" + offering.ToString("F2") + " | SicEm=" + sicEm.ToString("F2"));
        Assert(offering > sicEm + 40.0, "Offering outranks Osty-locked SicEm by > 40 (" + offering.ToString("F2") + " vs " + sicEm.ToString("F2") + ")");
    }

    static void Test_19_CrossClassVersatileBeatsOrbLocked()
    {
        Console.WriteLine("\n--- Test 19: versatile foreign > orb-locked consumers (0 slots) ---");
        var deck = new List<CardModel> { StrikeJunk() };
        Player silent = MakeDraftPlayer("Silent", deck);

        double offering = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Offering"), silent, null);
        double dualcast = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Dualcast"), silent, null);
        double defragment = DeckSynergyEvaluator.ScoreCardDraft(RealCard("Defragment"), silent, null);
        Console.WriteLine("  Offering=" + offering.ToString("F2") + " | Dualcast=" + dualcast.ToString("F2")
            + " | Defragment=" + defragment.ToString("F2"));
        Assert(offering > dualcast + 30.0, "Offering outranks orb-locked Dualcast by > 30 (" + offering.ToString("F2") + " vs " + dualcast.ToString("F2") + ")");
        Assert(offering > defragment + 30.0, "Offering outranks orb-locked Defragment by > 30 (" + offering.ToString("F2") + " vs " + defragment.ToString("F2") + ")");
    }

    static void Test_20_NecrobinderDraftBlockExtracted()
    {
        Console.WriteLine("\n--- Test 20: Necrobinder Osty synergy is no longer nested in the Regent block ---");
        CardModel sicEm = RealCard("SicEm");
        CardModel osteo = RealCard("Sacrifice");

        var necDeck = new List<CardModel> { osteo, RealCard("Unleash") };
        Player necro = MakeDraftPlayer("Necrobinder", necDeck);
        double necScore = DeckSynergyEvaluator.ScoreCardDraft(sicEm, necro, null);

        var silentDeck = new List<CardModel> { StrikeJunk() };
        Player silent = MakeDraftPlayer("Silent", silentDeck);
        double silentScore = DeckSynergyEvaluator.ScoreCardDraft(sicEm, silent, null);

        Console.WriteLine("  SicEm for Necrobinder = " + necScore.ToString("F2") + " | for Silent = " + silentScore.ToString("F2"));
        Assert(necScore > silentScore + 60.0, "Necrobinder keeps SicEm while a foreign class drops it by >= 60 (" + necScore.ToString("F2") + " vs " + silentScore.ToString("F2") + ")");
        Assert(necScore > 40.0, "SicEm remains a draftable card for its own class (got " + necScore.ToString("F2") + ")");
    }
}
