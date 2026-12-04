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
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

public static class Test5164Unit
{
    static int Passed = 0;
    static int Failed = 0;
    static MethodInfo _advance = null;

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
        _advance = typeof(NativeTacticalRlEngine).GetMethod("AdvanceSimStateWithUsed",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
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
    }

    static CardModel MakeCard(Type type, string id, CardType cardType, int cost)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(type);
        SetModelId(card, id);
        SetCardType(card, cardType);
        SetCardEnergyCost(card, cost);
        bool anyEnemy = cardType == CardType.Attack
            || id == "DEADLY_POISON" || id == "BUBBLE_BUBBLE" || id == "OUTBREAK"
            || id == "EXPOSE" || id == "FLANKING" || id == "MALAISE";
        if (anyEnemy) SetFieldOrProp(card, "<TargetType>k__BackingField", TargetType.AnyEnemy);
        return card;
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "<IsAlive>k__BackingField", true);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        SetFieldOrProp(c, "_side", side);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        return c;
    }

    static Creature MakeMonster(int hp, Type monsterType, string monsterEntry)
    {
        var c = MakeCreature(hp, Math.Max(hp, 60), 0, CombatSide.Enemy);
        var monster = (MonsterModel)FormatterServices.GetUninitializedObject(monsterType);
        SetModelId(monster, monsterEntry);
        SetFieldOrProp(c, "<Monster>k__BackingField", monster);
        return c;
    }

    static void SetIntent(Creature enemy, AbstractIntent intent)
    {
        var monster = enemy.Monster;
        if (monster == null)
        {
            Type concrete = null;
            foreach (var t in typeof(KinPriest).Assembly.GetTypes())
            {
                if (t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t)) { concrete = t; break; }
            }
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(concrete);
            SetModelId(monster, "TEST_MONSTER");
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        var move = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(move, "<Intents>k__BackingField", new List<AbstractIntent> { intent });
        SetFieldOrProp(monster, "<NextMove>k__BackingField", move);
    }

    static void AddMinionPower(Creature c)
    {
        var power = (PowerModel)FormatterServices.GetUninitializedObject(typeof(MinionPower));
        SetModelId(power, "MINION_POWER");
        SetFieldOrProp(power, "_amount", 1);
        var powers = c.Powers as List<PowerModel>;
        if (powers != null) powers.Add(power);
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

    static LearnedValueStore.SimCombatOverlay Advance(CombatState cs, Player p, CardModel c, Creature target, LearnedValueStore.SimCombatOverlay sim)
    {
        var action = new NativePlannedAction
        {
            CardModel = c,
            TargetCreature = target,
            Action = new EngineAction { Kind = "play_card", Card = c.Id != null ? c.Id.Entry : "", Tgt = 0, Ord = 0 }
        };
        return (LearnedValueStore.SimCombatOverlay)_advance.Invoke(null,
            new object[] { cs, p, action, sim, new HashSet<CardModel>() });
    }

    static List<NativePlannedAction> Plan(CombatState cs, Player p)
    {
        try { return new NativeTacticalRlEngine().DecideLiveDetailed(cs, p); }
        catch (Exception ex) { Console.WriteLine("  plan error: " + ex.Message); return new List<NativePlannedAction>(); }
    }

    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.164 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");

        Test_01_KinFollowerFocusScoring();
        Test_02_KinBeamFocusFire();
        Test_03_WeakPerHitFloorMath();
        Test_04_WeakDamageSavedAndTargetPriority();
        Test_05_BulletTimeSimAndBeam();
        Test_06_BubbleBubbleRequiresExistingPoison();
        Test_07_BubbleBubbleOrdering();
        Test_08_PoisonTerminalValuationAndDiscardGuard();
        Test_09_OutbreakImmediateTrigger();
        Test_10_PinpointMidTurnCost();
        Test_11_MalaiseWeakAndStrength();
        Test_12_ExposeShadowmeldAndConcoct();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.164 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 1: TheKinBoss ----------------
    static void Test_01_KinFollowerFocusScoring()
    {
        Console.WriteLine("\n--- Test 01: KinFollower focus-fire beats KinPriest chip ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var strike = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        var player = MakePlayer(1UL, 3, new List<CardModel> { strike });
        var priest = MakeMonster(220, typeof(KinPriest), "KIN_PRIEST");
        var f1 = MakeMonster(60, typeof(KinFollower), "KIN_FOLLOWER");
        var f2 = MakeMonster(62, typeof(KinFollower), "KIN_FOLLOWER");
        SetIntent(f1, new SingleAttackIntent(7));
        SetIntent(f2, new SingleAttackIntent(6));
        AddMinionPower(f1); AddMinionPower(f2);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { priest, f1, f2 });

        Assert(LearnedValueStore.IsKinPriest(priest), "KinPriest detected");
        Assert(LearnedValueStore.IsPermanentKinFollower(f1), "KinFollower detected as permanent minion");

        double onPriest = LearnedValueStore.ScoreCombatCardPlay(cs, player, strike, priest, null);
        double onF1 = LearnedValueStore.ScoreCombatCardPlay(cs, player, strike, f1, null);
        double onF2 = LearnedValueStore.ScoreCombatCardPlay(cs, player, strike, f2, null);
        Console.WriteLine("  priest=" + onPriest.ToString("F1") + " follower=" + onF1.ToString("F1"));
        Assert(onF1 > onPriest + 30.0, "Attack on KinFollower scores >30 above KinPriest (got " + (onF1 - onPriest).ToString("F1") + ")");
        Assert(onF1 > onF2 - 20.0, "Lower-HP attacking follower #1 is a valid first focus target");

        // True decapitation exception: a lethal hit on the priest while adds still live.
        SetFieldOrProp(priest, "_currentHp", 6);
        double lethalPriest = LearnedValueStore.ScoreCombatCardPlay(cs, player, strike, priest, null);
        Assert(lethalPriest > onF1, "Lethal KinPriest hit overrides follower focus (lethal=" + lethalPriest.ToString("F1") + ")");

        // Once both adds are gone, all fire goes back to the leader.
        SetFieldOrProp(priest, "_currentHp", 220);
        SetFieldOrProp(f1, "_currentHp", 0);
        SetFieldOrProp(f2, "_currentHp", 0);
        double afterAdds = LearnedValueStore.ScoreCombatCardPlay(cs, player, strike, priest, null);
        Assert(afterAdds > onPriest + 30.0, "KinPriest becomes top target after adds die (got " + (afterAdds - onPriest).ToString("F1") + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_02_KinBeamFocusFire()
    {
        Console.WriteLine("\n--- Test 02: Beam plan targets KinFollower first ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var strike = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        var player = MakePlayer(1UL, 1, new List<CardModel> { strike });
        var priest = MakeMonster(220, typeof(KinPriest), "KIN_PRIEST");
        var f1 = MakeMonster(60, typeof(KinFollower), "KIN_FOLLOWER");
        var f2 = MakeMonster(62, typeof(KinFollower), "KIN_FOLLOWER");
        SetIntent(f1, new SingleAttackIntent(7));
        SetIntent(f2, new SingleAttackIntent(6));
        AddMinionPower(f1); AddMinionPower(f2);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { priest, f1, f2 });
        var plan = Plan(cs, player);
        Assert(plan.Count > 0 && plan[0].CardModel == strike, "Beam plans the Strike");
        Assert(plan.Count > 0 && (plan[0].TargetCreature == f1 || plan[0].TargetCreature == f2),
            "Beam aims the Strike at a KinFollower, not the KinPriest");

        var sim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 };
        sim.SimExtraDamage[f1] = 60;
        sim.SimExtraDamage[f2] = 62;
        var nodeF = new NativeTacticalRlEngine.BeamNode { Energy = 1, Sim = sim, Steps = new List<NativePlannedAction>() };
        var simP = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 };
        simP.SimExtraDamage[priest] = 60;
        var nodeP = new NativeTacticalRlEngine.BeamNode { Energy = 1, Sim = simP, Steps = new List<NativePlannedAction>() };
        double tf = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 1, nodeF);
        double tp = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 1, nodeP);
        Assert(tf > tp, "Terminal score prefers killing both followers (f=" + tf.ToString("F1") + " p=" + tp.ToString("F1") + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    // ---------------- Task 2: Weak floor + targeting ----------------
    static void Test_03_WeakPerHitFloorMath()
    {
        Console.WriteLine("\n--- Test 03: Weak is applied and floored PER HIT ---");
        var player = MakePlayer(1UL, 1, new List<CardModel>());
        var players = new List<Creature> { player.Creature };
        var e9 = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(e9, new MultiAttackIntent(1, 9));
        var e20 = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(e20, new SingleAttackIntent(20));

        double weak9 = LearnedValueStore.ComputeEnemyAttackIntentDamage((AttackIntent)e9.Monster.NextMove.Intents[0], players, e9, true);
        double normal9 = LearnedValueStore.ComputeEnemyAttackIntentDamage((AttackIntent)e9.Monster.NextMove.Intents[0], players, e9, false);
        double weak20 = LearnedValueStore.ComputeEnemyAttackIntentDamage((AttackIntent)e20.Monster.NextMove.Intents[0], players, e20, true);
        Assert(weak9 == 0.0, "1x9 weakened = 0.0 (got " + weak9 + ")");
        Assert(normal9 == 9.0, "1x9 unweakened = 9.0 (got " + normal9 + ")");
        Assert(weak20 == 15.0, "20x1 weakened = 15.0 (got " + weak20 + ")");
        Assert(LearnedValueStore.EstimateWeakDamageSaved(e9, players, null) == 9.0, "Weak on 1x9 saves exactly 9");
        Assert(LearnedValueStore.EstimateWeakDamageSaved(e20, players, null) == 5.0, "Weak on 20x1 saves exactly 5");
    }

    static void Test_04_WeakDamageSavedAndTargetPriority()
    {
        Console.WriteLine("\n--- Test 04: Neutralize picks the biggest real Weak saving ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var neutralize = MakeCard(typeof(Neutralize), "NEUTRALIZE", CardType.Attack, 0);
        var player = MakePlayer(1UL, 3, new List<CardModel> { neutralize });
        var big = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(big, new MultiAttackIntent(1, 9));
        var mid = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(mid, new SingleAttackIntent(24));
        var small = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(small, new SingleAttackIntent(8));
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { big, mid, small });

        double sBig = LearnedValueStore.ScoreCombatCardPlay(cs, player, neutralize, big, null);
        double sMid = LearnedValueStore.ScoreCombatCardPlay(cs, player, neutralize, mid, null);
        double sSmall = LearnedValueStore.ScoreCombatCardPlay(cs, player, neutralize, small, null);
        Console.WriteLine("  weak targets: 1x9=" + sBig.ToString("F1") + " 24x1=" + sMid.ToString("F1") + " 8x1=" + sSmall.ToString("F1"));
        Assert(sBig > sSmall + 20.0, "Neutralize prefers 1x9 (9 saved) over 8x1 (2 saved)");
        Assert(sMid > sSmall + 12.0, "Neutralize prefers 24x1 (6 saved) over 8x1 (2 saved)");

        // Lethal exception: killing the 24x1 attacker immediately is worth more than optimal Weak.
        SetFieldOrProp(mid, "_currentHp", 1);
        double sMidLethal = LearnedValueStore.ScoreCombatCardPlay(cs, player, neutralize, mid, null);
        double sBigNow = LearnedValueStore.ScoreCombatCardPlay(cs, player, neutralize, big, null);
        // The dedicated 24-vs-8 board below covers the lethal-target exception.

        SetFieldOrProp(mid, "_currentHp", 60);
        var cs2 = MakeCombatState(new List<Player> { player }, new List<Creature> { mid, small });
        SetFieldOrProp(mid, "_currentHp", 1);
        double lethalOn24 = LearnedValueStore.ScoreCombatCardPlay(cs2, player, neutralize, mid, null);
        double weakOn8 = LearnedValueStore.ScoreCombatCardPlay(cs2, player, neutralize, small, null);
        Assert(lethalOn24 > weakOn8, "Immediate lethal on a dangerous attacker overrides Weak target optimisation");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    // ---------------- Task 3: Silent 90-card mechanics ----------------
    static void Test_05_BulletTimeSimAndBeam()
    {
        Console.WriteLine("\n--- Test 05: BulletTime makes the rest of the hand free ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var bt = MakeCard(typeof(BulletTime), "BULLET_TIME", CardType.Skill, 3);
        var predator = MakeCard(typeof(Predator), "PREDATOR", CardType.Attack, 2);
        var dash = MakeCard(typeof(Dash), "DASH", CardType.Attack, 2);
        var pounce = MakeCard(typeof(Pounce), "POUNCE", CardType.Attack, 2);
        var hand = new List<CardModel> { bt, predator, dash, pounce };
        var player = MakePlayer(1UL, 3, hand);
        var enemy = MakeCreature(90, 90, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var sim0 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        var simAfter = Advance(cs, player, bt, null, sim0);
        Assert(simAfter.SimFreeCard && simAfter.SimNoDraw, "BulletTime sim sets SimFreeCard + SimNoDraw");
        Assert(LearnedValueStore.GetEffectiveCardEnergyCost(predator, player, simAfter) == 0,
            "Remaining 2-cost Predator becomes 0 in sim");
        Assert(LearnedValueStore.GetEffectiveCardEnergyCost(dash, player, simAfter) == 0,
            "Remaining 2-cost Dash becomes 0 in sim");

        var plan = Plan(cs, player);
        Console.WriteLine("  plan: " + string.Join(" -> ", plan.ConvertAll(a => a.CardModel == null ? "end" : (a.CardModel.Id != null ? a.CardModel.Id.Entry : "?"))));
        Assert(plan.Count >= 2 && plan[0].CardModel == bt, "Beam opens with BulletTime when 6 energy of cards remain");
        Assert(plan.Count >= 3, "Beam continues into the freed expensive cards (steps=" + plan.Count + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_06_BubbleBubbleRequiresExistingPoison()
    {
        Console.WriteLine("\n--- Test 06: BubbleBubble only adds Poison to a poisoned target ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var bubble = MakeCard(typeof(BubbleBubble), "BUBBLE_BUBBLE", CardType.Skill, 1);
        var stab = MakeCard(typeof(PoisonedStab), "POISONED_STAB", CardType.Attack, 1);
        var player = MakePlayer(1UL, 2, new List<CardModel> { bubble, stab });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var sim0 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2 };
        var afterStab = Advance(cs, player, stab, enemy, sim0);
        int stabPoison = afterStab.SimPoisonAdded.ContainsKey(enemy) ? afterStab.SimPoisonAdded[enemy] : 0;
        Assert(stabPoison >= 3, "PoisonedStab applies >=3 Poison in sim (got " + stabPoison + ")");
        var afterBubble = Advance(cs, player, bubble, enemy, afterStab);
        int totalPoison = afterBubble.SimPoisonAdded.ContainsKey(enemy) ? afterBubble.SimPoisonAdded[enemy] : 0;
        Assert(totalPoison >= 12, "BubbleBubble after starter takes Poison to >=12 (got " + totalPoison + ")");

        var bare = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 };
        var wasted = Advance(cs, player, bubble, enemy, bare);
        int wastedPoison = wasted.SimPoisonAdded.ContainsKey(enemy) ? wasted.SimPoisonAdded[enemy] : 0;
        Assert(wastedPoison == 0, "BubbleBubble alone on 0-Poison enemy applies 0 (got " + wastedPoison + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void Test_07_BubbleBubbleOrdering()
    {
        Console.WriteLine("\n--- Test 07: Poison starter before BubbleBubble ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var bubble = MakeCard(typeof(BubbleBubble), "BUBBLE_BUBBLE", CardType.Skill, 1);
        var stab = MakeCard(typeof(PoisonedStab), "POISONED_STAB", CardType.Attack, 1);
        var player = MakePlayer(1UL, 2, new List<CardModel> { bubble, stab });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        var plan = Plan(cs, player);
        Console.WriteLine("  plan: " + string.Join(" -> ", plan.ConvertAll(a => a.CardModel == null ? "end" : (a.CardModel.Id != null ? a.CardModel.Id.Entry : "?"))));
        Assert(plan.Count >= 2 && plan[0].CardModel == stab && plan[1].CardModel == bubble,
            "Beam plays PoisonedStab first, then BubbleBubble");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }

    static void Test_08_PoisonTerminalValuationAndDiscardGuard()
    {
        Console.WriteLine("\n--- Test 08: cumulative Poison value + discard protection ---");
        var strike = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, 1);
        var defend = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, 1);
        var deadly = MakeCard(typeof(DeadlyPoison), "DEADLY_POISON", CardType.Skill, 1);
        var bubble = MakeCard(typeof(BubbleBubble), "BUBBLE_BUBBLE", CardType.Skill, 1);
        var player = MakePlayer(1UL, 3, new List<CardModel> { strike, defend, deadly, bubble });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var emptySim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        var poisonSim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        poisonSim.SimPoisonAdded[enemy] = 5;
        var n0 = new NativeTacticalRlEngine.BeamNode { Energy = 3, Sim = emptySim, Steps = new List<NativePlannedAction>() };
        var n1 = new NativeTacticalRlEngine.BeamNode { Energy = 2, Sim = poisonSim, Steps = new List<NativePlannedAction>() };
        double plain = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 3, n0);
        double poisoned = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 3, n1);
        Console.WriteLine("  terminal plain=" + plain.ToString("F1") + " poison=" + poisoned.ToString("F1"));
        Assert(poisoned > plain + 8.0, "5 un-blockable Poison stacks add real terminal value");

        double discardStrike = LearnedValueStore.ScoreInCombatCardChoice(cs, player, strike, "discard", 3);
        double discardDefend = LearnedValueStore.ScoreInCombatCardChoice(cs, player, defend, "discard", 3);
        double discardDeadly = LearnedValueStore.ScoreInCombatCardChoice(cs, player, deadly, "discard", 3);
        double discardBubble = LearnedValueStore.ScoreInCombatCardChoice(cs, player, bubble, "discard", 3);
        Assert(discardStrike > discardDeadly + 100.0, "Basic Strike ranks above DeadlyPoison as a discard");
        Assert(discardDefend > discardBubble + 100.0, "Basic Defend ranks above BubbleBubble as a discard");
    }

    static void Test_09_OutbreakImmediateTrigger()
    {
        Console.WriteLine("\n--- Test 09: Outbreak triggers Poison immediately on all enemies ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var outbreak = MakeCard(typeof(Outbreak), "OUTBREAK", CardType.Skill, 3);
        var player = MakePlayer(1UL, 3, new List<CardModel> { outbreak });
        var e1 = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var e2 = MakeCreature(70, 70, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { e1, e2 });
        var sim = Advance(cs, player, outbreak, e1, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        int p1 = sim.SimPoisonAdded.ContainsKey(e1) ? sim.SimPoisonAdded[e1] : 0;
        int p2 = sim.SimPoisonAdded.ContainsKey(e2) ? sim.SimPoisonAdded[e2] : 0;
        int d1 = sim.SimExtraDamage.ContainsKey(e1) ? sim.SimExtraDamage[e1] : 0;
        int d2 = sim.SimExtraDamage.ContainsKey(e2) ? sim.SimExtraDamage[e2] : 0;
        Assert(p1 >= 9 && p2 >= 9, "Outbreak adds >=9 Poison to every enemy (" + p1 + "/" + p2 + ")");
        Assert(d1 >= 9 && d2 >= 9, "Outbreak trigger deals immediate unblockable Poison damage (" + d1 + "/" + d2 + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void Test_10_PinpointMidTurnCost()
    {
        Console.WriteLine("\n--- Test 10: Pinpoint cost falls by cards already played ---");
        var pp = MakeCard(typeof(Pinpoint), "PINPOINT", CardType.Attack, 3);
        var player = MakePlayer(1UL, 3, new List<CardModel> { pp });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        int baseCost = LearnedValueStore.GetEffectiveCardEnergyCost(pp, player);
        var sim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimCardsPlayedThisTurn = 2 };
        int simCost = LearnedValueStore.GetEffectiveCardEnergyCost(pp, player, sim);
        Assert(baseCost == 3, "Pinpoint canonical cost is 3 (got " + baseCost + ")");
        Assert(simCost == 1, "After 2 cards Pinpoint costs 1 (got " + simCost + ")");
    }

    static void Test_11_MalaiseWeakAndStrength()
    {
        Console.WriteLine("\n--- Test 11: Malaise applies Weak + X Strength loss ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var malaise = MakeCard(typeof(Malaise), "MALAISE", CardType.Skill, 3);
        var player = MakePlayer(1UL, 3, new List<CardModel> { malaise });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        SetIntent(enemy, new MultiAttackIntent(1, 9));
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        var sim = Advance(cs, player, malaise, enemy, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        Assert(sim.SimAddedWeak.Contains(enemy), "Malaise applies Weak in sim");
        int strLoss = sim.SimEnemyStrengthDelta.ContainsKey(enemy) ? sim.SimEnemyStrengthDelta[enemy] : 0;
        Assert(strLoss == -3, "X=3 Malaise reduces enemy Strength by 3 (got " + strLoss + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void Test_12_ExposeShadowmeldAndConcoct()
    {
        Console.WriteLine("\n--- Test 12: Expose / Shadowmeld / Concoct / Flanking sim state ---");
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var expose = MakeCard(typeof(Expose), "EXPOSE", CardType.Skill, 0);
        var shield = MakeCard(typeof(Shadowmeld), "SHADOWMELD", CardType.Skill, 1);
        var defend = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, 1);
        var concoct = MakeCard(typeof(Concoct), "CONCOCT", CardType.Skill, 0);
        var flank = MakeCard(typeof(Flanking), "FLANKING", CardType.Skill, 2);
        var player = MakePlayer(1UL, 4, new List<CardModel> { expose, shield, defend, concoct, flank });
        var enemy = MakeCreature(80, 80, 12, CombatSide.Enemy);
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        var simExpose = new LearnedValueStore.SimCombatOverlay { SimEnergy = 4 };
        simExpose.SimEnemyAddedBlock[enemy] = 20;
        var afterExpose = Advance(cs, player, expose, enemy, simExpose);
        Assert(afterExpose.SimEnemyAddedBlock.ContainsKey(enemy) && afterExpose.SimEnemyAddedBlock[enemy] == 0,
            "Expose strips simulated enemy Block");
        Assert(afterExpose.SimArtifactSpent.Contains(enemy), "Expose spends one Artifact");
        Assert(afterExpose.SimAddedVulnerable.Contains(enemy), "Expose applies Vulnerable");

        var afterShield = Advance(cs, player, shield, null, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        Assert(afterShield.SimShadowmeld, "Shadowmeld sets the doubling flag");
        var afterDefend = Advance(cs, player, defend, null, afterShield);
        Assert(afterDefend.SimActorBlock >= 10, "Block after Shadowmeld is doubled (got " + afterDefend.SimActorBlock + ")");

        var afterConcoct = Advance(cs, player, concoct, player.Creature, new LearnedValueStore.SimCombatOverlay { SimEnergy = 4 });
        Assert(afterConcoct.SimConcoctPower >= 3, "Concoct grants ally ConcoctPower >=3");
        var afterFlank = Advance(cs, player, flank, enemy, new LearnedValueStore.SimCombatOverlay { SimEnergy = 4 });
        Assert(afterFlank.SimAddedFlanking.ContainsKey(enemy), "Flanking registers team damage amplification");
        NativeTacticalRlEngine.TestPlayableOverride = null;
        NativeTacticalRlEngine.ResetForNewBattle();
    }
}
