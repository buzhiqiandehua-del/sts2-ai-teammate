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
// Directive #5.168 - Acceptance unit suite
//   T1: doomed-turn "Last Stand" mode (single-card policy + beam re-ranking)
//   T2: Osty tanking physics / Bodyguard > Defend parity + FLATTEN cost rule
//   T3: full Necrobinder 91-card archetype-gated classifier + drafting
// ============================================================================
public static class Test5168Unit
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
        var hand = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(hand, "_cards", handCards);
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards);
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        var draw = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(draw, "_cards", new List<CardModel>());
        SetFieldOrProp(draw, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<DrawPile>k__BackingField", draw);
        SetFieldOrProp(pcs, "_drawPile", draw);
        var disc = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(disc, "_cards", new List<CardModel>());
        SetFieldOrProp(disc, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<DiscardPile>k__BackingField", disc);
        SetFieldOrProp(pcs, "_discardPile", disc);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    static Player MakeDraftPlayer(string characterTypeName, List<CardModel> deck)
    {
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        Type charT = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(
            t => t.Name == characterTypeName && typeof(CharacterModel).IsAssignableFrom(t) && !t.IsAbstract);
        if (charT == null) throw new InvalidOperationException("character type not found: " + characterTypeName);
        var ch = (CharacterModel)Activator.CreateInstance(charT, true);
        SetFieldOrProp(p, "<Character>k__BackingField", ch);
        var pile = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
        SetFieldOrProp(pile, "_cards", deck);
        SetFieldOrProp(pile, "<Cards>k__BackingField", deck);
        SetFieldOrProp(p, "<Deck>k__BackingField", pile);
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

    static LearnedValueStore.SimCombatOverlay Sim(int energy, bool ostyAlive = false, int ostyHp = 0)
    {
        return new LearnedValueStore.SimCombatOverlay { SimEnergy = energy, SimOstyAlive = ostyAlive, SimOstyHp = ostyHp };
    }

    static double PlayScore(CombatState cs, Player p, CardModel c, Creature tgt, int energy, bool ostyAlive = false, int ostyHp = 0)
    {
        return LearnedValueStore.ScoreCombatCardPlay(cs, p, c, tgt, Sim(energy, ostyAlive, ostyHp));
    }

    static NativeTacticalRlEngine.BeamNode Node(List<NativePlannedAction> steps, int energy, double total, LearnedValueStore.SimCombatOverlay sim)
    {
        return new NativeTacticalRlEngine.BeamNode
        {
            Steps = steps,
            Energy = energy,
            TotalScore = total,
            Used = new HashSet<CardModel>(),
            UsedPotionSlots = new HashSet<int>(),
            Sim = sim
        };
    }

    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.168 - Last Stand / Osty Tanking / Necrobinder 91");
        Console.WriteLine("=====================================================");

        Test01_BodyguardBeatsDefendUnderPoweredIncoming();
        Test02_ZeroIncomingBodyguardVsDefend();
        Test03_OstySummonValuedWhenOstyAlive();
        Test04_RemovalOrderBodyguardOverDefend();
        Test05_ClassifierSplits();
        Test06_DraftSoulPayoffGate();
        Test07_DraftEtherealPayoffGate();
        Test08_DraftOstyPayoffAndOstyKillGate();
        Test09_LastStandSingleCardPolicy();
        Test10_LastStandBeamRanking();
        Test11_BeamNodeSurvival();
        Test12_FlattenFreeAfterOstyAttack();
        Test13_SummonBeforeUnleash();
        Test14_DoomPayoffGateAndLockedPowers();
        Test15_EngineLastStandIntegration();
        Test16_TerminalBodyguardBeatsDefend();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.168 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 2: Osty tanking parity ----------------

    static void Test01_BodyguardBeatsDefendUnderPoweredIncoming()
    {
        Console.WriteLine("\n--- T01: Bodyguard > Defend under powered incoming ---");
        CardModel bodyguard = RealCard("Bodyguard");
        CardModel defend = RealCard("DefendNecrobinder");
        var hand = new List<CardModel> { bodyguard, defend };
        Player p = MakePlayer(1, 2, 40, 80, 0, hand);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(12));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double sBody = PlayScore(cs, p, bodyguard, enemy, 2, true, 5);
        double sDef = PlayScore(cs, p, defend, enemy, 2, true, 5);
        Console.WriteLine(string.Format("  Bodyguard={0:F1} Defend={1:F1} summon={2}", sBody, sDef,
            LearnedValueStore.GetCardSummonAmount(bodyguard)));
        Assert(sBody > sDef, "Bodyguard strictly outscores Defend vs powered attack");
        Assert(sBody > 0.0, "Bodyguard is a positive play vs 12 powered incoming");
    }

    static void Test02_ZeroIncomingBodyguardVsDefend()
    {
        Console.WriteLine("\n--- T02: 0-incoming turn, Defend wasted / Bodyguard banks HP ---");
        CardModel bodyguard = RealCard("Bodyguard");
        CardModel defend = RealCard("DefendNecrobinder");
        var hand = new List<CardModel> { bodyguard, defend };
        Player p = MakePlayer(2, 2, 60, 80, 0, hand);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double sBody = PlayScore(cs, p, bodyguard, enemy, 2, true, 5);
        double sDef = PlayScore(cs, p, defend, enemy, 2, true, 5);
        Console.WriteLine(string.Format("  Bodyguard={0:F1} Defend={1:F1}", sBody, sDef));
        Assert(sDef < 0.0, "Defend scored negative on a 0-incoming turn");
        Assert(sBody > 0.0, "Bodyguard scored positive on a 0-incoming turn");
        Assert(sBody > sDef + 40.0, "Bodyguard wins the 0-incoming comparison by a wide margin");
    }

    static void Test03_OstySummonValuedWhenOstyAlive()
    {
        Console.WriteLine("\n--- T03: summon cards are no longer worth 0 with a live Osty ---");
        CardModel bodyguard = RealCard("Bodyguard");
        var hand = new List<CardModel> { bodyguard };
        Player p = MakePlayer(3, 2, 60, 80, 0, hand);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });
        double s = PlayScore(cs, p, bodyguard, enemy, 2, true, 5);
        Console.WriteLine("  Bodyguard (Osty alive, no incoming) = " + s.ToString("F1"));
        Assert(s >= 8.0, "Bodyguard retains real value when the Osty is already alive");
    }

    static void Test04_RemovalOrderBodyguardOverDefend()
    {
        Console.WriteLine("\n--- T04: removal priority DEFEND_NECROBINDER > BODYGUARD ---");
        CardModel bodyguard = RealCard("Bodyguard");
        CardModel defend = RealCard("DefendNecrobinder");
        Player p = MakeDraftPlayer("Necrobinder", new List<CardModel> { bodyguard, defend });
        double rBody = DeckSynergyEvaluator.ScoreCardForRemoval(bodyguard, p, null, null);
        double rDef = DeckSynergyEvaluator.ScoreCardForRemoval(defend, p, null, null);
        Console.WriteLine(string.Format("  removal keep-score Bodyguard={0:F1} Defend={1:F1}", rBody, rDef));
        Assert(rDef < rBody, "DefendNecrobinder is removed before Bodyguard");
    }

    // ---------------- Task 3: classifier ----------------

    static void Test05_ClassifierSplits()
    {
        Console.WriteLine("\n--- T05: 91-card classifier splits enablers from payoffs ---");
        var calcify = NecrobinderCardClassifier.Classify(RealCard("Calcify"));
        var bodyguard = NecrobinderCardClassifier.Classify(RealCard("Bodyguard"));
        var devour = NecrobinderCardClassifier.Classify(RealCard("DevourLife"));
        var reave = NecrobinderCardClassifier.Classify(RealCard("Reave"));
        var ash = NecrobinderCardClassifier.Classify(RealCard("SpiritOfAsh"));
        var banshee = NecrobinderCardClassifier.Classify(RealCard("BansheesCry"));
        var timesUp = NecrobinderCardClassifier.Classify(RealCard("TimesUp"));
        var countdown = NecrobinderCardClassifier.Classify(RealCard("Countdown"));
        var squeeze = NecrobinderCardClassifier.Classify(RealCard("Squeeze"));
        var shards = NecrobinderCardClassifier.Classify(RealCard("BoneShards"));

        Console.WriteLine("  calcify=" + calcify.SummaryString());
        Console.WriteLine("  bodyguard=" + bodyguard.SummaryString());
        Console.WriteLine("  devour=" + devour.SummaryString());
        Console.WriteLine("  spiritOfAsh=" + ash.SummaryString());
        Assert(!calcify.IsOstySummon, "CALCIFY is not an Osty summon");
        Assert(calcify.IsOstyAttackPayoff, "CALCIFY is an Osty attack payoff");
        Assert(bodyguard.IsOstySummon, "BODYGUARD is an Osty summon");
        Assert(devour.IsSoulPayoff && !devour.IsSoulGenerator, "DEVOUR_LIFE is a Soul payoff, not a generator");
        Assert(reave.IsSoulGenerator && !reave.IsSoulPayoff, "REAVE is a Soul generator");
        Assert(ash.IsEtherealPayoff, "SPIRIT_OF_ASH is an Ethereal payoff");
        Assert(banshee.IsEtherealPayoff, "BANSHEES_CRY is an Ethereal payoff");
        Assert(timesUp.IsDoomPayoff && !timesUp.IsDoomApplier, "TIMES_UP is a Doom payoff, not an applier");
        Assert(countdown.IsDoomApplier, "COUNTDOWN is a Doom applier");
        Assert(squeeze.IsOstyAttackPayoff, "SQUEEZE is an Osty attack payoff");
        Assert(shards.KillsOsty, "BONE_SHARDS consumes the Osty");
        Assert(NecrobinderCardClassifier.ClassifyById("NEUROSURGE").IsArchetypeLockedPower, "NEUROSURGE is archetype-locked");
        Assert(NecrobinderCardClassifier.ClassifyById("DEMESNE").IsStandaloneStrongPower, "DEMESNE is a standalone Power");
        Assert(!NecrobinderCardClassifier.ClassifyById("DRAIN_POWER").IsSoulEngine, "DRAIN_POWER is not a Soul card");
        Assert(!NecrobinderCardClassifier.ClassifyById("WISP").IsSoulEngine, "WISP is not a Soul card");
    }

    // ---------------- Task 3: draft gating ----------------

    static void Test06_DraftSoulPayoffGate()
    {
        Console.WriteLine("\n--- T06: Soul payoff blind-draft block ---");
        CardModel devour = RealCard("DevourLife");
        Player empty = MakeDraftPlayer("Necrobinder", new List<CardModel> { RealCard("StrikeNecrobinder") });
        double sEmpty = DeckSynergyEvaluator.ScoreCardDraft(devour, empty, null);
        var richDeck = new List<CardModel>
        {
            RealCard("Reave"), RealCard("CaptureSpirit"), RealCard("StrikeNecrobinder")
        };
        Player rich = MakeDraftPlayer("Necrobinder", richDeck);
        double sRich = DeckSynergyEvaluator.ScoreCardDraft(devour, rich, null);
        Console.WriteLine(string.Format("  DEVOUR_LIFE draft: 0 soulGen={0:F1}  2 soulGen={1:F1}", sEmpty, sRich));
        Assert(sEmpty < 0.0 || sRich - sEmpty >= 40.0, "Soul payoff with no generator is heavily penalised (-42)");
        Assert(sRich > sEmpty + 40.0, "Soul payoff is only drafted once generators exist");
    }

    static void Test07_DraftEtherealPayoffGate()
    {
        Console.WriteLine("\n--- T07: Ethereal payoff blind-draft block ---");
        CardModel banshee = RealCard("BansheesCry");
        Player empty = MakeDraftPlayer("Necrobinder", new List<CardModel> { RealCard("StrikeNecrobinder") });
        double sEmpty = DeckSynergyEvaluator.ScoreCardDraft(banshee, empty, null);
        var ethDeck = new List<CardModel>
        {
            RealCard("StrikeNecrobinder"), RealCard("DefendNecrobinder"), RealCard("Fear")
        };
        SetKeywords(ethDeck[2], CardKeyword.Ethereal);
        Player eth = MakeDraftPlayer("Necrobinder", ethDeck);
        double sEth = DeckSynergyEvaluator.ScoreCardDraft(banshee, eth, null);
        Console.WriteLine(string.Format("  9-cost BANSHEES_CRY draft: 0 ethereal={0:F1}  1 ethereal={1:F1}", sEmpty, sEth));
        Assert(sEth > sEmpty + 30.0, "Ethereal payoff is gated on real Ethereal cards");
    }

    static void Test08_DraftOstyPayoffAndOstyKillGate()
    {
        Console.WriteLine("\n--- T08: Osty payoff / Osty-kill gates ---");
        CardModel squeeze = RealCard("Squeeze");
        // Starter-like deck: only Unleash as an Osty attack, no summon engine.
        Player starter = MakeDraftPlayer("Necrobinder", new List<CardModel> { RealCard("StrikeNecrobinder"), RealCard("Unleash") });
        double sStarter = DeckSynergyEvaluator.ScoreCardDraft(squeeze, starter, null);
        var richOsty = new List<CardModel>
        {
            RealCard("Unleash"), RealCard("Poke"), RealCard("SicEm"), RealCard("Snap"), RealCard("Bodyguard")
        };
        Player rich = MakeDraftPlayer("Necrobinder", richOsty);
        double sRich = DeckSynergyEvaluator.ScoreCardDraft(squeeze, rich, null);
        Console.WriteLine(string.Format("  3-cost SQUEEZE draft: starter={0:F1}  ostyDeck={1:F1}", sStarter, sRich));
        Assert(sRich > sStarter + 40.0, "Osty attack payoff only drafted with an Osty attack suite");

        CardModel accept = RealCard("Sacrifice");
        Player noSummon = MakeDraftPlayer("Necrobinder", new List<CardModel> { RealCard("StrikeNecrobinder") });
        double sNoSummon = DeckSynergyEvaluator.ScoreCardDraft(accept, noSummon, null);
        var summonDeck = new List<CardModel>
        {
            RealCard("Bodyguard"), RealCard("Afterlife"), RealCard("Spur")
        };
        Player withSummon = MakeDraftPlayer("Necrobinder", summonDeck);
        double sSummon = DeckSynergyEvaluator.ScoreCardDraft(accept, withSummon, null);
        Console.WriteLine(string.Format("  SACRIFICE draft: noSummon={0:F1}  summonDeck={1:F1}", sNoSummon, sSummon));
        Assert(sSummon > sNoSummon, "SACRIFICE prefers a deck that can re-summon the Osty");
    }

    // ---------------- Task 1: Last Stand ----------------

    static void Test09_LastStandSingleCardPolicy()
    {
        Console.WriteLine("\n--- T09: doomed turn, personal Block is worthless ---");
        CardModel defend = RealCard("DefendNecrobinder");
        CardModel strike = RealCard("StrikeNecrobinder");
        var hand = new List<CardModel> { defend, strike };
        Player p = MakePlayer(9, 3, 8, 80, 0, hand);
        var enemy = MakeCreature(200, 200, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(30));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        bool doomed = LearnedValueStore.IsUnavoidablyDoomedThisTurn(cs, p, Sim(3), 30, 30.0);
        double sDef = PlayScore(cs, p, defend, enemy, 3);
        double sAtk = PlayScore(cs, p, strike, enemy, 3);
        Console.WriteLine(string.Format("  doomed={0} Defend={1:F1} Strike={2:F1}", doomed, sDef, sAtk));
        Assert(doomed, "IsUnavoidablyDoomedThisTurn detects the lost turn");
        Assert(sDef <= -110.0, "Pure personal Block forced <= -110 on a doomed turn");
        Assert(sAtk > sDef + 60.0, "Attack heavily outranks Block on a doomed turn");

        // Not doomed when a Fairy potion is held.
        CardModel guard = RealCard("Bodyguard");
        var safeHand = new List<CardModel> { guard };
        Player safe = MakePlayer(10, 3, 8, 80, 0, safeHand);
        var cs2 = MakeCombatState(new List<Player> { safe }, new List<Creature> { enemy });
        Assert(!LearnedValueStore.IsUnavoidablyDoomedThisTurn(cs2, safe, Sim(3), 7, 7.0),
            "not doomed when unblocked damage is below current HP");
    }

    static void Test10_LastStandBeamRanking()
    {
        Console.WriteLine("\n--- T10: Last Stand beam re-ranking prefers team impact ---");
        CardModel defend = RealCard("DefendNecrobinder");
        CardModel strike = RealCard("StrikeNecrobinder");
        Player p = MakePlayer(11, 3, 6, 80, 0, new List<CardModel> { defend, strike });
        var enemy = MakeCreature(10, 30, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(40));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var defendAct = new NativePlannedAction { CardModel = defend };
        var strikeAct = new NativePlannedAction { CardModel = strike };
        var simDef = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimActorBlock = 5 };
        var simAtk = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2 };
        simAtk.SimExtraDamage[enemy] = 12;

        var nodeDef = Node(new List<NativePlannedAction> { defendAct }, 2, 20.0, simDef);
        var nodeAtk = Node(new List<NativePlannedAction> { strikeAct }, 2, 20.0, simAtk);
        double lsDef = NativeTacticalRlEngine.EvaluateLastStandBeamScore(cs, p, 3, nodeDef);
        double lsAtk = NativeTacticalRlEngine.EvaluateLastStandBeamScore(cs, p, 3, nodeAtk);
        double termDef = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeDef);
        double termAtk = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeAtk);
        Console.WriteLine(string.Format("  lastStand: Defend={0:F1} Attack={1:F1} | terminal: Defend={2:F1} Attack={3:F1}",
            lsDef, lsAtk, termDef, termAtk));
        Assert(lsAtk > lsDef + 100.0, "Last Stand score prefers the kill line over personal Block");
    }

    static void Test11_BeamNodeSurvival()
    {
        Console.WriteLine("\n--- T11: DoesBeamNodeSurvive post-Block/post-Osty math ---");
        CardModel defend = RealCard("DefendNecrobinder");
        Player p = MakePlayer(12, 3, 6, 80, 0, new List<CardModel> { defend });
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(15));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var naked = Node(new List<NativePlannedAction>(), 3, 0.0, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        var blocked = Node(new List<NativePlannedAction>(), 3, 0.0, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimActorBlock = 10 });
        var tanked = Node(new List<NativePlannedAction>(), 3, 0.0, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimOstyAlive = true, SimOstyHp = 12 });
        bool sNaked = NativeTacticalRlEngine.DoesBeamNodeSurvive(cs, p, naked);
        bool sBlocked = NativeTacticalRlEngine.DoesBeamNodeSurvive(cs, p, blocked);
        bool sTanked = NativeTacticalRlEngine.DoesBeamNodeSurvive(cs, p, tanked);
        Console.WriteLine(string.Format("  naked={0} 10block={1} osty12={2}", sNaked, sBlocked, sTanked));
        Assert(!sNaked, "6 HP vs 15 unblocked powered attack does not survive");
        Assert(sBlocked, "10 Block + 6 HP survives 15 (post-Block math)");
        Assert(sTanked, "Osty 12 HP absorbs the unblocked powered attack");
    }

    // ---------------- Task 3: combat order rules ----------------

    static void Test12_FlattenFreeAfterOstyAttack()
    {
        Console.WriteLine("\n--- T12: FLATTEN costs 0 after any Osty attack ---");
        CardModel flatten = RealCard("Flatten");
        Player p = MakePlayer(13, 3, 60, 80, 0, new List<CardModel> { flatten });
        int before = LearnedValueStore.GetEffectiveCardEnergyCost(flatten, p, Sim(3, true, 5));
        var afterSim = Sim(3, true, 5);
        afterSim.SimOstyAttackedThisTurn = true;
        afterSim.SimOstyAttacksThisTurnCount = 1;
        int after = LearnedValueStore.GetEffectiveCardEnergyCost(flatten, p, afterSim);
        Console.WriteLine(string.Format("  FLATTEN cost before={0} after={1}", before, after));
        Assert(before >= 2, "FLATTEN is a 2-cost attack before any Osty attack");
        Assert(after == 0, "FLATTEN becomes free after the Osty attacked this turn");
    }

    static void Test13_SummonBeforeUnleash()
    {
        Console.WriteLine("\n--- T13: Summon BEFORE Unleash ---");
        CardModel unleash = RealCard("Unleash");
        CardModel bodyguard = RealCard("Bodyguard");
        var hand = new List<CardModel> { unleash, bodyguard };
        Player p = MakePlayer(14, 2, 60, 80, 0, hand);
        var enemy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(enemy, new BuffIntent());
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double unleashAlone = LearnedValueStore.ScoreCombatCardPlay(cs, p, unleash, enemy,
            new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimOstyAlive = true, SimOstyHp = 6 });
        double unleashWithSummon = LearnedValueStore.ScoreCombatCardPlay(cs, p, unleash, enemy,
            new LearnedValueStore.SimCombatOverlay { SimEnergy = 2 });
        Console.WriteLine(string.Format("  UNLEASH with live Osty={0:F1} after Osty died={1:F1}", unleashAlone, unleashWithSummon));
        Assert(unleashWithSummon < unleashAlone, "UNLEASH is deferred while the Osty body is missing and a summon is affordable");
    }

    static void Test14_DoomPayoffGateAndLockedPowers()
    {
        Console.WriteLine("\n--- T14: Doom payoff gate + archetype-locked Power draft ---");
        CardModel shroud = RealCard("Shroud");
        Player empty = MakeDraftPlayer("Necrobinder", new List<CardModel> { RealCard("StrikeNecrobinder") });
        double sEmpty = DeckSynergyEvaluator.ScoreCardDraft(shroud, empty, null);
        var doomDeck = new List<CardModel> { RealCard("BlightStrike"), RealCard("Scourge") };
        Player doom = MakeDraftPlayer("Necrobinder", doomDeck);
        double sDoom = DeckSynergyEvaluator.ScoreCardDraft(shroud, doom, null);
        Console.WriteLine(string.Format("  SHROUD draft: 0 appliers={0:F1}  2 appliers={1:F1}", sEmpty, sDoom));
        Assert(sDoom > sEmpty + 30.0, "Doom payoff is gated on real Doom appliers");

        CardModel dragon = RealCard("DanseMacabre");
        double lowCurve = DeckSynergyEvaluator.ScoreCardDraft(dragon, empty, null);
        var bigDeck = new List<CardModel>
        {
            RealCard("Reap"), RealCard("Bury"), RealCard("BansheesCry"), RealCard("EndOfDays")
        };
        Player big = MakeDraftPlayer("Necrobinder", bigDeck);
        double highCurve = DeckSynergyEvaluator.ScoreCardDraft(dragon, big, null);
        Console.WriteLine(string.Format("  DANSE_MACABRE draft: lowCurve={0:F1} highCurve={1:F1}", lowCurve, highCurve));
        Assert(highCurve > lowCurve + 20.0, "DANSE_MACABRE prefers a high-cost deck");
    }

    static void Test15_EngineLastStandIntegration()
    {
        Console.WriteLine("\n--- T15: engine-level Last Stand integration ---");
        CardModel defend = RealCard("DefendNecrobinder");
        CardModel strike = RealCard("StrikeNecrobinder");
        var hand = new List<CardModel> { defend, strike };
        Player p = MakePlayer(15, 3, 6, 80, 0, hand);
        var enemy = MakeCreature(400, 400, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(45));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var engine = new NativeTacticalRlEngine();
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        List<NativePlannedAction> plan = null;
        try { plan = engine.DecideLiveDetailed(cs, p); }
        catch (Exception ex) { Console.WriteLine("  DecideLiveDetailed exception: " + ex.Message); }
        finally { NativeTacticalRlEngine.TestPlayableOverride = null; }
        Assert(plan != null, "engine returned a plan on the doomed turn");
        if (plan != null)
        {
            string first = plan.Count > 0 && plan[0].CardModel != null && plan[0].CardModel.Id != null
                ? plan[0].CardModel.Id.Entry : "(end turn)";
            Console.WriteLine("  doomed-turn plan length=" + plan.Count + " first=" + first);
            Assert(plan.Count > 0 && first.ToUpperInvariant().Contains("STRIKE"),
                "Last Stand opens with the attack instead of a pure personal Defend (first=" + first + ")");
        }
    }

    static void Test16_TerminalBodyguardBeatsDefend()
    {
        Console.WriteLine("\n--- T16: beam terminal Bodyguard vs Defend parity ---");
        CardModel bodyguard = RealCard("Bodyguard");
        CardModel defend = RealCard("DefendNecrobinder");
        Player p = MakePlayer(16, 2, 40, 80, 0, new List<CardModel> { bodyguard, defend });
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(12));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var simBody = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1, SimOstyAlive = true, SimOstyHp = 5 };
        var simDef = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1, SimActorBlock = 5 };
        var nodeBody = Node(new List<NativePlannedAction> { new NativePlannedAction { CardModel = bodyguard } }, 1, 30.0, simBody);
        var nodeDef = Node(new List<NativePlannedAction> { new NativePlannedAction { CardModel = defend } }, 1, 30.0, simDef);
        double tBody = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 2, nodeBody);
        double tDef = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 2, nodeDef);
        Console.WriteLine(string.Format("  terminal Bodyguard={0:F1} Defend={1:F1}", tBody, tDef));
        Assert(tBody > tDef, "Beam terminal ranks Bodyguard above an equal-size Defend under powered attack");
    }
}
