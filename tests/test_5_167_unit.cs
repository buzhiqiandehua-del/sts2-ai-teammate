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
// Directive #5.167 - Acceptance unit suite
//   T1: dynamic CardKeyword Exhaust / Ethereal / Retain semantics
//   T2: PRODUCTION / SEEING_RED pure-energy conservation (hold vs combo)
//   T3: Colorless 66-card strict guards + dynamic damage / block / draft
// ============================================================================
public static class Test5167Unit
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

    static void SetKeywords(CardModel card, params CardKeyword[] kws)
    {
        var set = new HashSet<CardKeyword>(kws);
        SetFieldOrProp(card, "_keywords", set);
        SetFieldOrProp(card, "_keywordsAddedFromOutside", set);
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
        if (t == null) return;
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

    static Player MakePlayer(ulong netId, int energy, int hp, int maxHp, int block, List<CardModel> handCards,
        List<CardModel> drawPile = null, List<CardModel> discardPile = null)
    {
        var c = MakeCreature(hp, maxHp, block, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var hand = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(hand, "_cards", handCards);
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards);
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        var draw = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(draw, "_cards", drawPile ?? new List<CardModel>());
        SetFieldOrProp(draw, "<Cards>k__BackingField", drawPile ?? new List<CardModel>());
        SetFieldOrProp(pcs, "<DrawPile>k__BackingField", draw);
        SetFieldOrProp(pcs, "_drawPile", draw);
        var disc = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(disc, "_cards", discardPile ?? new List<CardModel>());
        SetFieldOrProp(disc, "<Cards>k__BackingField", discardPile ?? new List<CardModel>());
        SetFieldOrProp(pcs, "<DiscardPile>k__BackingField", disc);
        SetFieldOrProp(pcs, "_discardPile", disc);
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

    static void SetFullPotionSlots(Player p)
    {
        try
        {
            var prop = typeof(Player).GetProperty("PotionSlots");
            if (prop == null) return;
            Type elem = prop.PropertyType.GetGenericArguments()[0];
            var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elem));
            Type concrete = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(
                t => t.IsClass && !t.IsAbstract && elem.IsAssignableFrom(t));
            if (concrete == null) return;
            list.Add(FormatterServices.GetUninitializedObject(concrete));
            SetFieldOrProp(p, "_potionSlots", list);
            SetFieldOrProp(p, "<PotionSlots>k__BackingField", list);
        }
        catch (Exception ex) { Console.WriteLine("  SetFullPotionSlots error: " + ex.Message); }
    }

    static LearnedValueStore.SimCombatOverlay Sim(int energy)
    {
        return new LearnedValueStore.SimCombatOverlay { SimEnergy = energy };
    }

    static double PlayScore(CombatState cs, Player p, CardModel c, Creature tgt, int energy)
    {
        return LearnedValueStore.ScoreCombatCardPlay(cs, p, c, tgt, Sim(energy));
    }

    static double ChoiceScore(CombatState cs, Player p, CardModel c, string purpose, int remEnergy)
    {
        return LearnedValueStore.ScoreInCombatCardChoice(cs, p, c, purpose, remEnergy);
    }

    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.167 - Dynamic Keywords / Colorless / Energy Conservation");
        Console.WriteLine("=====================================================");

        Test01_ProductionHeldOnDeadTurn();
        Test02_ProductionPlayedForRealCombo();
        Test03_SeeingRedHeldAndBeamPrefersEndTurn();
        Test04_ExhaustKeywordIncrementsSimCounters();
        Test05_EtherealJunkPriorityInChoice();
        Test06_EtherealUsefulCardUrgency();
        Test07_RetainHoldPreferenceAndProtection();
        Test08_TheGambitRefusedInMultiTurnFight();
        Test09_PanicButtonIncomingGuard();
        Test10_DarkShacklesTargetGuard();
        Test11_ProlongBlockGuard();
        Test12_RestlessnessAndImpatience();
        Test13_HandOfGreedAndOmnislice();
        Test14_FisticuffsAndMindBlast();
        Test15_AlchemizeAndPileGuards();
        Test16_ColorlessDraftScoring();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.167 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 2: pure-energy conservation ----------------

    static void Test01_ProductionHeldOnDeadTurn()
    {
        Console.WriteLine("\n--- T01: PRODUCTION held on dead turn ---");
        var production = RealCard("Production");
        var player = MakePlayer(1, 0, 60, 80, 0, new List<CardModel> { production });
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double scoreEmpty = PlayScore(cs, player, production, enemy, 0);
        Console.WriteLine("  PRODUCTION score (empty hand): " + scoreEmpty.ToString("F1"));
        Assert(scoreEmpty < 0.0, "PRODUCTION held (score < 0) when hand is empty");

        var defend = RealCard("DefendIronclad");
        SetCardEnergyCost(defend, 1);
        player = MakePlayer(2, 0, 60, 80, 0, new List<CardModel> { production, defend });
        cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double scoreDefend = PlayScore(cs, player, production, enemy, 0);
        Console.WriteLine("  PRODUCTION score (only unneeded Defend): " + scoreDefend.ToString("F1"));
        Assert(scoreDefend < 0.0, "PRODUCTION held (score < 0) when only an unneeded Defend is in hand");
    }

    static void Test02_ProductionPlayedForRealCombo()
    {
        Console.WriteLine("\n--- T02: PRODUCTION played to unlock a 2-cost Power ---");
        var production = RealCard("Production");
        var power = RealCard("Prowess");
        SetCardEnergyCost(power, 2);
        var player = MakePlayer(3, 0, 60, 80, 0, new List<CardModel> { production, power });
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double score = PlayScore(cs, player, production, enemy, 0);
        Console.WriteLine("  PRODUCTION score (unlocks 2-cost Power): " + score.ToString("F1"));
        Assert(score > 0.0, "PRODUCTION played (score > 0) when it unlocks a 2-cost Power");

        // Beam: burning PRODUCTION for nothing must lose to EndTurn.
        var act = new NativePlannedAction { CardModel = production };
        var sim = Sim(0);
        var nextSim = NativeTacticalRlEngine.AdvanceSimState(cs, player, act, sim);
        var emptyNode = new NativeTacticalRlEngine.BeamNode
        {
            Steps = new List<NativePlannedAction>(), Energy = 0, TotalScore = 0.0, Sim = Sim(0)
        };
        var prodNode = new NativeTacticalRlEngine.BeamNode
        {
            Steps = new List<NativePlannedAction> { act }, Energy = 2, TotalScore = score, Sim = nextSim
        };
        double emptyT = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 0, emptyNode);
        double prodT = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 0, prodNode);
        Console.WriteLine(string.Format("  beam: EndTurn={0:F1} vs burned PRODUCTION={1:F1}", emptyT, prodT));
        Assert(emptyT > prodT, "Beam prefers EndTurn over burning PRODUCTION for no payoff");
    }

    static void Test03_SeeingRedHeldAndBeamPrefersEndTurn()
    {
        Console.WriteLine("\n--- T03: SEEING_RED held when no worthwhile unlock ---");
        var seeingRed = RealCard("Production");
        SetModelId(seeingRed, "SEEING_RED");
        var player = MakePlayer(4, 0, 60, 80, 0, new List<CardModel> { seeingRed });
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double score = PlayScore(cs, player, seeingRed, enemy, 0);
        Console.WriteLine("  SEEING_RED score (no unlock): " + score.ToString("F1"));
        Assert(score < 0.0, "SEEING_RED held (score < 0) with no worthwhile unlock");
    }

    // ---------------- Task 1: dynamic keywords ----------------

    static void Test04_ExhaustKeywordIncrementsSimCounters()
    {
        Console.WriteLine("\n--- T04: CardKeyword.Exhaust increments sim counters ---");
        var production = RealCard("Production");
        var player = MakePlayer(5, 0, 60, 80, 0, new List<CardModel> { production });
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        var act = new NativePlannedAction { CardModel = production };
        var next = NativeTacticalRlEngine.AdvanceSimState(cs, player, act, Sim(0));
        Assert(next.SimExhaustedCount >= 1, "PRODUCTION Exhaust keyword increments SimExhaustedCount (got " + next.SimExhaustedCount + ")");
        Assert(next.SimExhaustedCountThisTurn >= 1, "PRODUCTION Exhaust keyword increments SimExhaustedCountThisTurn");
        Assert(next.SimEnergyGainOnlyPlays >= 1, "PRODUCTION increments SimEnergyGainOnlyPlays");

        // A foreign Exhaust card (no hardcoded id) must also count.
        var foreign = RealCard("DefendIronclad");
        SetModelId(foreign, "FOREIGN_EXHAUST_UTILITY");
        SetKeywords(foreign, CardKeyword.Exhaust);
        var act2 = new NativePlannedAction { CardModel = foreign };
        var next2 = NativeTacticalRlEngine.AdvanceSimState(cs, player, act2, Sim(2));
        Assert(next2.SimExhaustedCount >= 1, "foreign Exhaust card also increments SimExhaustedCount");
    }

    static void Test05_EtherealJunkPriorityInChoice()
    {
        Console.WriteLine("\n--- T05: non-Ethereal junk exhausted before Ethereal junk ---");
        var wound = RealCard("Wound");
        var dazed = RealCard("Dazed");
        var poorSleep = RealCard("PoorSleep");
        var player = MakePlayer(6, 1, 60, 80, 0, new List<CardModel> { wound, dazed, poorSleep });
        var enemy = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double w = ChoiceScore(cs, player, wound, "exhaust", 1);
        double d = ChoiceScore(cs, player, dazed, "exhaust", 1);
        double ps = ChoiceScore(cs, player, poorSleep, "exhaust", 1);
        Console.WriteLine(string.Format("  exhaust choice: Wound={0:F1} Dazed={1:F1} PoorSleep={2:F1}", w, d, ps));
        Assert(w >= d + 100.0, "non-Ethereal Wound scores >= 100 above Ethereal Dazed as Exhaust target");
        Assert(ps > w && ps > d, "Retain+Unplayable PoorSleep is top Exhaust priority");
        Assert(LearnedValueStore.IsEtherealJunkCard(dazed), "Dazed classified as Ethereal junk");
        Assert(!LearnedValueStore.IsEtherealJunkCard(wound), "Wound NOT classified as Ethereal junk");
    }

    static void Test06_EtherealUsefulCardUrgency()
    {
        Console.WriteLine("\n--- T06: useful Ethereal card gets urgency bonus ---");
        var plain = RealCard("Fear");
        var ethereal = RealCard("Fear");
        // Fear is naturally Ethereal; strip the keyword from the control card.
        SetKeywords(plain);
        SetKeywords(ethereal, CardKeyword.Ethereal);
        var player = MakePlayer(7, 3, 60, 80, 0, new List<CardModel> { plain });
        var enemy = MakeCreature(30, 30, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double sPlain = PlayScore(cs, player, plain, enemy, 3);
        double sEther = PlayScore(cs, player, ethereal, enemy, 3);
        Console.WriteLine(string.Format("  Fear plain={0:F1} ethereal={1:F1} hasEther(plain)={2} hasEther(ether)={3}",
            sPlain, sEther, LearnedValueStore.CardHasEthereal(plain), LearnedValueStore.CardHasEthereal(ethereal)));
        Assert(sEther > sPlain, "useful Ethereal card outranks the identical non-Ethereal card");
    }

    static void Test07_RetainHoldPreferenceAndProtection()
    {
        Console.WriteLine("\n--- T07: Retain hold preference + choice protection ---");
        var retainBlade = RealCard("SovereignBlade");
        var plainAttack = RealCard("Fear");
        var player = MakePlayer(8, 1, 60, 80, 0, new List<CardModel> { retainBlade, plainAttack });
        var enemy = MakeCreature(30, 30, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });

        double sRet = PlayScore(cs, player, retainBlade, enemy, 1);
        double sPlain = PlayScore(cs, player, plainAttack, enemy, 1);
        Console.WriteLine(string.Format("  retain blade={0:F1} plain attack={1:F1}", sRet, sPlain));
        Assert(sRet < sPlain, "non-Retain card preferred under tight energy");

        double discardRetain = ChoiceScore(cs, player, retainBlade, "discard", 2);
        Console.WriteLine("  discard choice for SovereignBlade: " + discardRetain.ToString("F1")
            + " hasRetain=" + LearnedValueStore.CardHasRetain(retainBlade)
            + " valuable=" + ColorlessCardClassifier.Classify(retainBlade).IsValuableRetain
            + " cost=" + LearnedValueStore.GetEffectiveCardEnergyCost(retainBlade, player));
        Assert(discardRetain < -100.0, "valuable playable Retain card protected from discard");
    }

    // ---------------- Task 3: Colorless strict guards ----------------

    static void Test08_TheGambitRefusedInMultiTurnFight()
    {
        Console.WriteLine("\n--- T08: TheGambit refused in multi-turn fight ---");
        var gambit = RealCard("TheGambit");
        var player = MakePlayer(9, 3, 60, 80, 0, new List<CardModel> { gambit });
        var enemy = MakeCreature(200, 200, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double score = PlayScore(cs, player, gambit, enemy, 3);
        Console.WriteLine("  TheGambit score: " + score.ToString("F1"));
        Assert(score <= -150.0, "TheGambit refused (<= -150) in a multi-turn fight");
    }

    static void Test09_PanicButtonIncomingGuard()
    {
        Console.WriteLine("\n--- T09: PanicButton incoming guard ---");
        var panic = RealCard("PanicButton");
        var player = MakePlayer(10, 3, 60, 80, 0, new List<CardModel> { panic });
        var enemy0 = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemy0, new BuffIntent());
        var cs0 = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy0 });
        double noIncoming = PlayScore(cs0, player, panic, enemy0, 3);

        var enemyBig = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemyBig, new SingleAttackIntent(18));
        var cs1 = MakeCombatState(new List<Player> { player }, new List<Creature> { enemyBig });
        double bigIncoming = PlayScore(cs1, player, panic, enemyBig, 3);
        Console.WriteLine(string.Format("  PanicButton: no incoming={0:F1}, 18 incoming={1:F1}", noIncoming, bigIncoming));
        Assert(noIncoming < 0.0, "PanicButton suppressed with 0 incoming damage");
        Assert(bigIncoming > noIncoming + 40.0, "PanicButton strongly positive vs heavy incoming");
    }

    static void Test10_DarkShacklesTargetGuard()
    {
        Console.WriteLine("\n--- T10: DarkShackles target guard ---");
        var shackles = RealCard("DarkShackles");
        var player = MakePlayer(11, 3, 60, 80, 0, new List<CardModel> { shackles });
        var nonAttacker = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(nonAttacker, new BuffIntent());
        var cs0 = MakeCombatState(new List<Player> { player }, new List<Creature> { nonAttacker });
        double nonAtkScore = PlayScore(cs0, player, shackles, nonAttacker, 3);

        var multi = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(multi, new MultiAttackIntent(6, 4));
        var cs1 = MakeCombatState(new List<Player> { player }, new List<Creature> { multi });
        double multiScore = PlayScore(cs1, player, shackles, multi, 3);
        Console.WriteLine(string.Format("  DarkShackles: non-attacker={0:F1}, multi-hit={1:F1}", nonAtkScore, multiScore));
        Assert(nonAtkScore < 0.0, "DarkShackles suppressed against a non-attacker");
        Assert(multiScore > nonAtkScore + 40.0, "DarkShackles high value vs multi-hit attacker");
    }

    static void Test11_ProlongBlockGuard()
    {
        Console.WriteLine("\n--- T11: Prolong block guard ---");
        var prolong = RealCard("Prolong");
        var player = MakePlayer(12, 3, 60, 80, 0, new List<CardModel> { prolong });
        var enemy = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double zeroBlock = PlayScore(cs, player, prolong, enemy, 3);

        var playerBlocked = MakePlayer(13, 3, 60, 80, 16, new List<CardModel> { prolong });
        var cs2 = MakeCombatState(new List<Player> { playerBlocked }, new List<Creature> { enemy });
        double highBlock = PlayScore(cs2, playerBlocked, prolong, enemy, 3);
        Console.WriteLine(string.Format("  Prolong: 0 block={0:F1}, 16 block={1:F1}", zeroBlock, highBlock));
        Assert(zeroBlock < 0.0, "Prolong refused at 0 Block");
        Assert(highBlock > zeroBlock + 30.0, "Prolong valued once Block is banked");
    }

    static void Test12_RestlessnessAndImpatience()
    {
        Console.WriteLine("\n--- T12: Restlessness / Impatience conditions ---");
        var rest = RealCard("Restlessness");
        var filler = RealCard("Fear");
        var player = MakePlayer(14, 3, 60, 80, 0, new List<CardModel> { rest, filler });
        var enemy = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double restTwoCards = PlayScore(cs, player, rest, enemy, 3);

        var playerAlone = MakePlayer(15, 3, 60, 80, 0, new List<CardModel> { rest });
        var csAlone = MakeCombatState(new List<Player> { playerAlone }, new List<Creature> { enemy });
        double restAlone = PlayScore(csAlone, playerAlone, rest, enemy, 3);
        Console.WriteLine(string.Format("  Restlessness: 2 cards={0:F1}, alone={1:F1}", restTwoCards, restAlone));
        Assert(restTwoCards < 0.0, "Restlessness held while other cards remain in hand");
        Assert(restAlone > restTwoCards + 80.0, "Restlessness strong when it is the only card");

        var imp = RealCard("Impatience");
        var playerImp = MakePlayer(16, 3, 60, 80, 0, new List<CardModel> { imp, filler });
        var csImp = MakeCombatState(new List<Player> { playerImp }, new List<Creature> { enemy });
        double impWithAttack = PlayScore(csImp, playerImp, imp, enemy, 3);
        var playerImpAlone = MakePlayer(17, 3, 60, 80, 0, new List<CardModel> { imp });
        var csImpAlone = MakeCombatState(new List<Player> { playerImpAlone }, new List<Creature> { enemy });
        double impAlone = PlayScore(csImpAlone, playerImpAlone, imp, enemy, 3);
        Console.WriteLine(string.Format("  Impatience: with attack={0:F1}, no attack={1:F1}", impWithAttack, impAlone));
        Assert(impWithAttack < 0.0, "Impatience deferred while an Attack sits in hand");
        Assert(impAlone > impWithAttack + 40.0, "Impatience strong with 0 Attacks in hand");
    }

    static void Test13_HandOfGreedAndOmnislice()
    {
        Console.WriteLine("\n--- T13: HandOfGreed lethal + Omnislice AoE ---");
        var greed = RealCard("HandOfGreed");
        var player = MakePlayer(18, 3, 60, 80, 0, new List<CardModel> { greed });
        var weakling = MakeCreature(6, 6, 0, CombatSide.Enemy);
        SetIntent(weakling, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { weakling });
        double lethal = PlayScore(cs, player, greed, weakling, 3);

        var tanky = MakeCreature(200, 200, 0, CombatSide.Enemy);
        SetIntent(tanky, new BuffIntent());
        var cs2 = MakeCombatState(new List<Player> { player }, new List<Creature> { tanky });
        double nonLethal = PlayScore(cs2, player, greed, tanky, 3);
        Console.WriteLine(string.Format("  HandOfGreed lethal={0:F1} non-lethal={1:F1}", lethal, nonLethal));
        Assert(lethal > nonLethal, "HandOfGreed prefers a lethal target");

        var omni = RealCard("Omnislice");
        SetCardEnergyCost(omni, 0);
        var player2 = MakePlayer(19, 3, 60, 80, 0, new List<CardModel> { omni });
        var e1 = MakeCreature(40, 40, 0, CombatSide.Enemy);
        var e2 = MakeCreature(40, 40, 0, CombatSide.Enemy);
        SetIntent(e1, new BuffIntent()); SetIntent(e2, new BuffIntent());
        var cs3 = MakeCombatState(new List<Player> { player2 }, new List<Creature> { e1, e2 });
        double dmgOne = LearnedValueStore.EstimateCardEffectiveDamage(omni, player2, e1, 1, Sim(3), 3);
        double dmgTwo = LearnedValueStore.EstimateCardEffectiveDamage(omni, player2, e1, 2, Sim(3), 3);
        Console.WriteLine(string.Format("  Omnislice damage 1 enemy={0:F1} 2 enemies={1:F1}", dmgOne, dmgTwo));
        Assert(dmgTwo >= dmgOne * 1.8, "Omnislice damage scales with living enemy count");
    }

    static void Test14_FisticuffsAndMindBlast()
    {
        Console.WriteLine("\n--- T14: Fisticuffs block + MindBlast draw pile scaling ---");
        var fist = RealCard("Fisticuffs");
        var player = MakePlayer(20, 3, 60, 80, 0, new List<CardModel> { fist });
        var enemy = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        double blk = LearnedValueStore.EstimateCardEffectiveBlock(fist, player, Sim(3));
        double dmg = LearnedValueStore.EstimateCardEffectiveDamage(fist, player, enemy, 1, Sim(3), 3);
        Console.WriteLine(string.Format("  Fisticuffs block={0:F1} damage={1:F1}", blk, dmg));
        Assert(blk > 0.0 && blk >= dmg - 2.0, "Fisticuffs estimated Block includes damage dealt");

        var mb = RealCard("MindBlast");
        var draw5 = new List<CardModel> { RealCard("Fear"), RealCard("Fear"), RealCard("Fear"), RealCard("Fear"), RealCard("Fear") };
        var p5 = MakePlayer(21, 3, 60, 80, 0, new List<CardModel> { mb }, draw5, new List<CardModel>());
        var cs5 = MakeCombatState(new List<Player> { p5 }, new List<Creature> { enemy });
        double dmg5 = LearnedValueStore.EstimateCardEffectiveDamage(mb, p5, enemy, 1, Sim(3), 3);
        var p0 = MakePlayer(22, 3, 60, 80, 0, new List<CardModel> { mb }, new List<CardModel>(), new List<CardModel>());
        var cs0 = MakeCombatState(new List<Player> { p0 }, new List<Creature> { enemy });
        double dmg0 = LearnedValueStore.EstimateCardEffectiveDamage(mb, p0, enemy, 1, Sim(3), 3);
        Console.WriteLine(string.Format("  MindBlast damage draw5={0:F1} draw0={1:F1}", dmg5, dmg0));
        Assert(dmg5 > dmg0, "MindBlast damage scales with current draw pile size");
    }

    static void Test15_AlchemizeAndPileGuards()
    {
        Console.WriteLine("\n--- T15: Alchemize / BeatDown pile guards ---");
        var alc = RealCard("Alchemize");
        var player = MakePlayer(23, 3, 60, 80, 0, new List<CardModel> { alc });
        var enemy = MakeCreature(100, 100, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
        double scoreOpen = PlayScore(cs, player, alc, enemy, 3);
        var playerFull = MakePlayer(26, 3, 60, 80, 0, new List<CardModel> { alc });
        SetFullPotionSlots(playerFull);
        var csFull = MakeCombatState(new List<Player> { playerFull }, new List<Creature> { enemy });
        double scoreFull = PlayScore(csFull, playerFull, alc, enemy, 3);
        Console.WriteLine(string.Format("  Alchemize: open slots={0:F1} full slots={1:F1} slotCount={2} slot0={3}",
            scoreOpen, scoreFull,
            playerFull.PotionSlots == null ? -1 : playerFull.PotionSlots.Count,
            playerFull.PotionSlots != null && playerFull.PotionSlots.Count > 0 ? (playerFull.PotionSlots[0] == null ? "null" : "potion") : "-"));
        Assert(scoreFull < scoreOpen - 30.0, "Alchemize suppressed when all potion slots are full");

        var beat = RealCard("BeatDown");
        var pDiscardEmpty = MakePlayer(24, 3, 60, 80, 0, new List<CardModel> { beat }, new List<CardModel>(), new List<CardModel>());
        var csB = MakeCombatState(new List<Player> { pDiscardEmpty }, new List<Creature> { enemy });
        double beatEmpty = PlayScore(csB, pDiscardEmpty, beat, enemy, 3);
        Console.WriteLine("  BeatDown with 0 Attacks in discard: " + beatEmpty.ToString("F1"));
        Assert(beatEmpty <= -60.0, "BeatDown refused with 0 Attacks in discard pile");
    }

    static void Test16_ColorlessDraftScoring()
    {
        Console.WriteLine("\n--- T16: Colorless draft scoring ---");
        var player = MakePlayer(25, 3, 60, 80, 0, new List<CardModel>());
        var gambit = RealCard("TheGambit");
        var mastery = RealCard("MasterOfStrategy");
        double gam = DeckSynergyEvaluator.ScoreCardDraft(gambit, player, null);
        double mas = DeckSynergyEvaluator.ScoreCardDraft(mastery, player, null);
        Console.WriteLine(string.Format("  draft Gambit={0:F1} MasterOfStrategy={1:F1}", gam, mas));
        double adj = DeckSynergyEvaluator.ScoreColorlessDraftAdjustment(gambit, player, "THE_GAMBIT", 5);
        Console.WriteLine("  TheGambit draft adjustment: " + adj.ToString("F1"));
        Assert(adj <= -40.0, "TheGambit heavily penalised (-45) in draft without invincibility");
        Assert(mas > gam + 40.0, "MasterOfStrategy scored far above TheGambit");
    }
}
