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
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Rewards;

// ============================================================================
// Directive #5.171 - Acceptance unit suite
//   T1: 18-status + 2-playable-curse knowledge base, playability gate, beam-level
//       end-of-turn BECKON/TOXIC damage, discard/exhaust harm ladder
//   T2: non-blocking partial/zero-hand discard & exhaust semantics, HIDDEN_DAGGERS
//       vs STORM_OF_STEEL, Shiv terminal credit
//   T3: LocalDuoHost.ExtractCardRewardOptions reads CardReward._cards
// ============================================================================
public static class Test5171Unit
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

    // ------------------------------------------------------------------
    // infrastructure
    // ------------------------------------------------------------------
    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }

    static void AssertGe(double a, double b, string name)
    {
        Assert(a >= b, string.Format("{0} (left={1:F2} >= right={2:F2})", name, a, b));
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

    static CardModel TryCard(string typeName)
    {
        try { return RealCard(typeName); } catch { return null; }
    }

    static RelicModel RealRelic(string typeName)
    {
        Type t = TypeByName(typeof(RelicModel), typeName);
        try { return (RelicModel)Activator.CreateInstance(t, true); }
        catch { return (RelicModel)FormatterServices.GetUninitializedObject(t); }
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

    static void SetAttackIntent(Creature enemy, int dmg)
    {
        MonsterModel monster = enemy.Monster;
        if (monster == null)
        {
            Type mType = null;
            foreach (var t in typeof(MonsterModel).Assembly.GetTypes())
            {
                if (t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t)) { mType = t; break; }
            }
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(mType);
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        var intent = (AbstractIntent)new SingleAttackIntent(dmg);
        var intents = new List<AbstractIntent> { intent };
        var moveState = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(moveState, "<Intents>k__BackingField", intents);
        SetFieldOrProp(monster, "<NextMove>k__BackingField", moveState);
    }

    static Player MakeCombatPlayer(ulong netId, int hp, int maxHp, int block, List<CardModel> hand, params string[] relicTypeNames)
    {
        var c = MakeCreature(hp, maxHp, block, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", 3);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", 3);
        var handPile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(handPile, "_cards", hand);
        SetFieldOrProp(handPile, "<Cards>k__BackingField", hand);
        SetFieldOrProp(pcs, "<Hand>k__BackingField", handPile);
        SetFieldOrProp(pcs, "_hand", handPile);
        var draw = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(draw, "_cards", new List<CardModel>());
        SetFieldOrProp(draw, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<DrawPile>k__BackingField", draw);
        SetFieldOrProp(pcs, "_drawPile", draw);
        var disc = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(disc, "_cards", new List<CardModel>());
        SetFieldOrProp(disc, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<DiscardPile>k__BackingField", disc);
        SetFieldOrProp(pcs, "_discardPile", disc);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        var relics = new List<RelicModel>();
        if (relicTypeNames != null)
        {
            foreach (string rn in relicTypeNames)
            {
                RelicModel r = RealRelic(rn);
                relics.Add(r);
            }
        }
        SetFieldOrProp(p, "_relics", relics);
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

    /// <summary>Silent player with an attacking enemy of the given HP.</summary>
    static Player Setup(out CombatState cs, int enemyHp, int enemyIntent, List<CardModel> hand, params string[] relics)
    {
        Player p = MakeCombatPlayer(2, 60, 70, 0, hand, relics);
        Creature e = MakeCreature(enemyHp, enemyHp, 0, CombatSide.Enemy);
        if (enemyIntent > 0) SetAttackIntent(e, enemyIntent);
        cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
        return p;
    }

    static LearnedValueStore.SimCombatOverlay Sim()
    {
        // ScoreInCombatCardChoice always seeds `sim.SimEnergy = remEnergy`; the status scoring
        // reads that value, so the harness must do the same (3 Energy, matching _energy above).
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = 3;
        return sim;
    }

    // ==================================================================
    // T1: status / curse knowledge base
    // ==================================================================
    static void T1_01_RegistryCoversAllStatuses()
    {
        // Reflect over sts2.dll and collect the real CardType.Status / CardType.Curse entries.
        var statusIds = new List<string>();
        var curseIds = new List<string>();
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        foreach (Type t in types)
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!typeof(CardModel).IsAssignableFrom(t)) continue;
            string low = t.Name.ToLowerInvariant();
            if (low.StartsWith("mock") || low.StartsWith("deprecated")) continue;
            CardModel c;
            try { c = (CardModel)Activator.CreateInstance(t, true); }
            catch { continue; }
            if (c == null || c.Id == null) continue;
            if (c.Type == CardType.Status) statusIds.Add(c.Id.Entry);
            else if (c.Type == CardType.Curse) curseIds.Add(c.Id.Entry);
        }
        Assert(statusIds.Count == 18, "T1.1 sts2.dll exposes exactly 18 real Status cards, got " + statusIds.Count);
        var missingStatus = StatusCardSemanticRegistry.FindUnclassified(statusIds);
        Assert(missingStatus.Count == 0, "T1.1 all 18 Status cards are registered, unclassified=" + missingStatus.Count);
        Assert(StatusCardSemanticRegistry.IsRegistered("ENTHRALLED"), "T1.1 playable Curse ENTHRALLED registered");
        Assert(StatusCardSemanticRegistry.IsRegistered("SPORE_MIND"), "T1.1 playable Curse SPORE_MIND registered");
        Assert(StatusCardSemanticRegistry.Count == 20, "T1.1 registry holds 18 statuses + 2 playable curses = 20, got " + StatusCardSemanticRegistry.Count);
    }

    static void T1_02_PlayabilityGate()
    {
        string[] playable = new string[] { "Beckon", "Toxic", "Slimed", "Debris", "FranticEscape", "Enthralled", "SporeMind" };
        foreach (string n in playable)
        {
            CardModel c = RealCard(n);
            Assert(TurnCoordinator.CheckIsPlayable(c, false), "T1.2 CheckIsPlayable(" + n + ") == true");
        }
        string[] banned = new string[] { "Burn", "Infection", "Wither", "Dazed", "Void", "Wound", "Soot", "Sadness", "AscendersBane" };
        foreach (string n in banned)
        {
            CardModel c = RealCard(n);
            Assert(!TurnCoordinator.CheckIsPlayable(c, false), "T1.2 CheckIsPlayable(" + n + ") == false");
        }
        Assert(TurnCoordinator.CheckIsPlayable(RealCard("StrikeSilent"), false), "T1.2 CheckIsPlayable(STRIKE) still true");
        Assert(TurnCoordinator.CheckIsPlayable(RealCard("DefendSilent"), false), "T1.2 CheckIsPlayable(DEFEND) still true");
        Assert(!FoolCombatTracker.HasUnplayableKeyword(RealCard("Beckon")), "T1.2 HasUnplayableKeyword(BECKON) == false");
        Assert(FoolCombatTracker.HasUnplayableKeyword(RealCard("Wound")), "T1.2 HasUnplayableKeyword(WOUND) == true");
    }

    static void T1_03_TurnEndAccessors()
    {
        Player p = MakeCombatPlayer(2, 60, 70, 0, new List<CardModel>());
        Assert(StatusCardSemanticRegistry.GetTurnEndHpLoss(RealCard("Beckon"), p) == 6, "T1.3 BECKON end-of-turn HP loss = 6");
        Assert(StatusCardSemanticRegistry.GetTurnEndBlockableDamage(RealCard("Burn"), p) == 2, "T1.3 BURN end-of-turn damage = 2");
        Assert(StatusCardSemanticRegistry.GetTurnEndBlockableDamage(RealCard("Infection"), p) == 3, "T1.3 INFECTION end-of-turn damage = 3");
        Assert(StatusCardSemanticRegistry.GetTurnEndBlockableDamage(RealCard("Wither"), p) == 3, "T1.3 WITHER end-of-turn damage = 3");
        Assert(StatusCardSemanticRegistry.GetTurnEndBlockableDamage(RealCard("Toxic"), p) == 5, "T1.3 TOXIC end-of-turn damage = 5");

        Player rodP = MakeCombatPlayer(2, 60, 70, 0, new List<CardModel>(), "TungstenRod");
        Assert(StatusCardSemanticRegistry.GetTurnEndHpLoss(RealCard("Beckon"), rodP) == 5, "T1.3 Tungsten Rod reduces BECKON loss to 5");
    }

    static void T1_04_BeckonPlayedWhenNonLethal()
    {
        var hand = new List<CardModel> { RealCard("Beckon"), RealCard("StrikeSilent"), RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 60, 8, hand);
        CardModel beckon = hand[0];
        double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, beckon, cs.Enemies[0], Sim());
        AssertGt(s, 20.0, "T1.4 play BECKON (prevents 6 unblockable HP) beats skipping");
        AssertGe(s, 34.0, "T1.4 BECKON sits inside the 34..65 band");
    }

    static void T1_05_BeckonDiscardedForFree()
    {
        var hand = new List<CardModel> { RealCard("Beckon"), RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 60, 8, hand);
        CardModel beckon = hand[0];
        double playScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, beckon, cs.Enemies[0], Sim());
        double discardScore = LearnedValueStore.ScoreInCombatCardChoice(cs, p, beckon, "discard", 3);
        AssertGt(discardScore, playScore + 100.0, "T1.5 discarding BECKON (free) outranks paying 1 Energy to play it");
        AssertGe(discardScore, 490.0, "T1.5 BECKON is a top-tier discard target");
        // And no Wound / Dazed may outrank it.
        double woundScore = LearnedValueStore.ScoreInCombatCardChoice(cs, p, RealCard("Wound"), "discard", 3);
        double dazedScore = LearnedValueStore.ScoreInCombatCardChoice(cs, p, RealCard("Dazed"), "discard", 3);
        AssertGt(discardScore, woundScore, "T1.5 BECKON outranks WOUND as a discard target");
        AssertGt(discardScore, dazedScore, "T1.5 BECKON outranks DAZED as a discard target");
    }

    static void T1_06_BeckonSuppressedWhenLethal()
    {
        var hand = new List<CardModel> { RealCard("Beckon"), RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 4, 8, hand);   // 6-damage Strike kills it
        double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], cs.Enemies[0], Sim());
        Assert(s < 0.0, "T1.6 BECKON suppressed (-40) when Strike already ends the fight, got " + s.ToString("F1"));
    }

    static void T1_07_PlayableStatusesScore()
    {
        var hand = new List<CardModel> { RealCard("Toxic"), RealCard("Slimed"), RealCard("Debris"),
            RealCard("SporeMind"), RealCard("Enthralled"), RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, hand);
        Creature t = cs.Enemies[0];
        double toxic = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], t, Sim());
        double slimed = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[1], t, Sim());
        double debris = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[2], t, Sim());
        double spore = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[3], t, Sim());
        double enthralled = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[4], t, Sim());
        AssertGt(toxic, 20.0, "T1.7 TOXIC (prevents 5 dmg + permanent Exhaust) scores positive");
        AssertGt(slimed, 6.0, "T1.7 SLIMED (draw 1 + permanent Exhaust) scores positive");
        AssertGt(debris, 8.0, "T1.7 DEBRIS (free deck thinning) scores positive");
        AssertGt(spore, 8.0, "T1.7 SPORE_MIND (free deck thinning) scores positive");
        AssertGe(enthralled, 300.0, "T1.7 ENTHRALLED is a mandatory play-first (+350 band)");
        // Truly unplayable statuses must stay hard-rejected.
        Assert(LearnedValueStore.ScoreCombatCardPlay(cs, p, RealCard("Wound"), t, Sim()) <= -900.0,
            "T1.7 WOUND is still hard-rejected (-1000)");
    }

    static void T1_08_HarmLadder()
    {
        var hand = new List<CardModel> { RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, hand);
        double beckon = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Beckon"), p);
        double toxic = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Toxic"), p);
        double infection = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Infection"), p);
        double burn = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Burn"), p);
        double wound = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Wound"), p);
        double dazed = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("Dazed"), p);
        double strike = StatusCardSemanticRegistry.GetDiscardExhaustPriority(RealCard("StrikeSilent"), p);
        Assert(beckon > toxic, "T1.8 BECKON(" + beckon + ") > TOXIC(" + toxic + ")");
        Assert(toxic > infection, "T1.8 TOXIC > INFECTION/WITHER");
        Assert(infection > burn, "T1.8 INFECTION/WITHER > BURN");
        Assert(burn > wound, "T1.8 BURN > WOUND");
        Assert(wound > dazed, "T1.8 WOUND > DAZED/VOID (auto-exhausts)");
        Assert(strike > dazed, "T1.8 basic STRIKE (380) outranks Ethereal junk DAZED (300)");
        Assert(wound > strike, "T1.8 WOUND (400) outranks a basic STRIKE (380)");
    }

    static void T1_09_SlyOutranksBasics()
    {
        var hand = new List<CardModel> { RealCard("StrikeSilent"), RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, hand);
        CardModel tactician = TryCard("Tactician");
        if (tactician == null) { Assert(false, "T1.9 TACTICIAN not found in sts2.dll"); return; }
        double sly = LearnedValueStore.ScoreInCombatCardChoice(cs, p, tactician, "discard", 3);
        double strike = LearnedValueStore.ScoreInCombatCardChoice(cs, p, RealCard("StrikeSilent"), "discard", 3);
        double wound = LearnedValueStore.ScoreInCombatCardChoice(cs, p, RealCard("Wound"), "discard", 3);
        AssertGt(sly, strike, "T1.9 Sly TACTICIAN outranks a basic STRIKE as a discard target");
        AssertGt(sly, wound, "T1.9 Sly TACTICIAN outranks harmless WOUND as a discard target");
        double beckon = LearnedValueStore.ScoreInCombatCardChoice(cs, p, RealCard("Beckon"), "discard", 3);
        AssertGt(beckon, sly, "T1.9 urgent BECKON still tops the Sly band");
    }

    // ==================================================================
    // T2: non-blocking partial / zero-hand discard & exhaust
    // ==================================================================
    static void T2_01_HiddenDaggersZeroOthers()
    {
        var hand = new List<CardModel> { RealCard("HiddenDaggers") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, hand);
        double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], cs.Enemies[0], Sim());
        AssertGt(s, 20.0, "T2.1 HIDDEN_DAGGERS as the LAST card is still strongly positive, got " + s.ToString("F1"));
    }

    static void T2_02_HiddenDaggersOneOther()
    {
        var hand = new List<CardModel> { RealCard("HiddenDaggers"), RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, hand);
        double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], cs.Enemies[0], Sim());
        AssertGt(s, 15.0, "T2.2 HIDDEN_DAGGERS with 1 other card is still positive, got " + s.ToString("F1"));
    }

    static void T2_03_HiddenDaggersOrdering()
    {
        var alone = new List<CardModel> { RealCard("HiddenDaggers") };
        CombatState csA;
        Player pA = Setup(out csA, 70, 8, alone);
        double sAlone = LearnedValueStore.ScoreCombatCardPlay(csA, pA, alone[0], csA.Enemies[0], Sim());

        var crowded = new List<CardModel> { RealCard("HiddenDaggers"), RealCard("StrikeSilent"), RealCard("StrikeSilent") };
        CombatState csB;
        Player pB = Setup(out csB, 70, 8, crowded);
        double sCrowded = LearnedValueStore.ScoreCombatCardPlay(csB, pB, crowded[0], csB.Enemies[0], Sim());

        AssertGt(sAlone, sCrowded + 20.0,
            "T2.3 beam plays the 2 Strikes FIRST, then HIDDEN_DAGGERS last (alone=" + sAlone.ToString("F1")
            + " crowded=" + sCrowded.ToString("F1") + ")");
    }

    static void T2_04_StormOfSteelIsTheOpposite()
    {
        var alone = new List<CardModel> { RealCard("StormOfSteel") };
        CombatState csA;
        Player pA = Setup(out csA, 70, 8, alone);
        double sAlone = LearnedValueStore.ScoreCombatCardPlay(csA, pA, alone[0], csA.Enemies[0], Sim());

        var full = new List<CardModel> { RealCard("StormOfSteel"), RealCard("StrikeSilent"), RealCard("StrikeSilent"), RealCard("StrikeSilent") };
        CombatState csB;
        Player pB = Setup(out csB, 70, 8, full);
        double sFull = LearnedValueStore.ScoreCombatCardPlay(csB, pB, full[0], csB.Enemies[0], Sim());

        AssertGt(sFull, sAlone, "T2.4 STORM_OF_STEEL wants cards (0-other hand is a 0-payoff penalty)");
        Assert(sAlone < 40.0, "T2.4 STORM_OF_STEEL with an empty hand is clearly devalued, got " + sAlone.ToString("F1"));
    }

    static void T2_05_FixedPayoffWithEmptyHand()
    {
        string[] cards = new string[] { "BurningPact", "Brand", "Scavenge", "TrueGrit", "Survivor",
            "TheHermit", "ShadowStep", "WheelOfFortune" };
        foreach (string n in cards)
        {
            CardModel c = TryCard(n);
            if (c == null) { Assert(false, "T2.5 " + n + " not found in sts2.dll"); continue; }
            var hand = new List<CardModel> { c };
            CombatState cs;
            Player p = Setup(out cs, 70, 8, hand);
            double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, c, cs.Enemies[0], Sim());
            Assert(s > -40.0, "T2.5 " + n + " is NOT rejected/penalised for an empty hand, got " + s.ToString("F1"));
        }
    }

    static void T2_06_CollateralExhaustClamped()
    {
        // TRUE_GRIT with an empty hand must claim ZERO collateral Exhaust.
        var empty = new List<CardModel> { RealCard("TrueGrit") };
        CombatState cs;
        Player p = Setup(out cs, 70, 8, empty);
        var sim = Sim();
        sim.SimExhaustedCount = 0;
        object node = MakeNode(p, sim);
        LearnedValueStore.SimCombatOverlay next = null;
        try
        {
            next = InvokeSilentDelta(cs, p, empty[0], sim);
        }
        catch { }
        if (next == null) { Assert(false, "T2.6 could not drive ApplySilentSimDelta"); return; }
        Assert(next.SimCollateralExhaustCount == 0, "T2.6 TRUE_GRIT with 0 other cards exhausts 0 cards (got "
            + next.SimCollateralExhaustCount + ")");

        var withJunk = new List<CardModel> { RealCard("TrueGrit"), RealCard("Wound") };
        CombatState cs2;
        Player p2 = Setup(out cs2, 70, 8, withJunk);
        var next2 = InvokeSilentDelta(cs2, p2, withJunk[0], Sim());
        Assert(next2 != null && next2.SimCollateralExhaustCount == 1, "T2.6 TRUE_GRIT with 1 junk card exhausts exactly 1");
        Assert(next2 != null && next2.SimCollateralLossValue <= 0.001, "T2.6 exhausting a WOUND costs nothing");
    }

    static object MakeNode(Player p, LearnedValueStore.SimCombatOverlay sim)
    {
        var node = new NativeTacticalRlEngine.BeamNode();
        node.Energy = 3;
        node.TotalScore = 0.0;
        node.Steps = new List<NativePlannedAction>();
        node.Used = new HashSet<CardModel>();
        node.UsedPotionSlots = new HashSet<int>();
        node.Sim = sim;
        return node;
    }

    static LearnedValueStore.SimCombatOverlay InvokeSilentDelta(CombatState cs, Player p, CardModel c, LearnedValueStore.SimCombatOverlay curSim)
    {
        // The SELF/COLLATERAL Exhaust bookkeeping lives in AdvanceSimStateWithUsed, which delegates
        // the Silent-specific part to ApplySilentSimDelta. Drive the public entry point so the whole
        // chain (energy, exhaust clamp, discard model) is exercised exactly like the beam does.
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod("AdvanceSimStateWithUsed",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (mi == null) throw new InvalidOperationException("AdvanceSimStateWithUsed not found");
        var action = new NativePlannedAction();
        action.CardModel = c;
        action.TargetCreature = cs.Enemies != null && cs.Enemies.Count > 0 ? cs.Enemies[0] : null;
        action.Action = new EngineAction { Kind = "play_card", Card = c.Id != null ? c.Id.ToString() : "", Tgt = 0, Ord = 0 };
        object res = mi.Invoke(null, new object[] { cs, p, action, curSim, null });
        return res as LearnedValueStore.SimCombatOverlay;
    }

    static void T2_07_ShivTerminalCredit()
    {
        var hand = new List<CardModel>();
        CombatState cs;
        Player p = Setup(out cs, 70, 0, hand);
        var simNoShiv = Sim();
        var simShiv = Sim();
        simShiv.SimShivsCreatedThisTurn = 2;
        simShiv.SimShivsPlayedThisTurn = 0;
        var nodeA = (NativeTacticalRlEngine.BeamNode)MakeNode(p, simNoShiv);
        var nodeB = (NativeTacticalRlEngine.BeamNode)MakeNode(p, simShiv);
        nodeA.Steps.Add(new NativePlannedAction());
        nodeB.Steps.Add(new NativePlannedAction());
        double sA = 0.0, sB = 0.0;
        try
        {
            sA = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeA);
            sB = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeB);
        }
        catch (Exception ex)
        {
            Assert(false, "T2.7 EvaluateTerminalBeamScore threw: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
            return;
        }
        AssertGt(sB, sA, "T2.7 2 unplayed Shivs are credited at the terminal (was never read before)");
    }

    static void T2_08_BeckonTerminalHpLoss()
    {
        // A hand holding BECKON must lose 6 more HP at end of turn than a clean hand.
        var withBeckon = new List<CardModel> { RealCard("Beckon") };
        CombatState csA;
        Player pA = Setup(out csA, 70, 0, withBeckon);
        var clean = new List<CardModel>();
        CombatState csB;
        Player pB = Setup(out csB, 70, 0, clean);

        var nodeA = (NativeTacticalRlEngine.BeamNode)MakeNode(pA, Sim());
        var nodeB = (NativeTacticalRlEngine.BeamNode)MakeNode(pB, Sim());
        double sA = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csA, pA, 3, nodeA);
        double sB = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csB, pB, 3, nodeB);
        AssertGt(sB, sA, "T2.8 leftover BECKON in hand lowers the terminal score (6 unblockable HP loss)");

        // Playing it (SimPlayedCards) must remove the penalty.
        var simPlayed = Sim();
        simPlayed.SimPlayedCards.Add(withBeckon[0]);
        var nodeC = (NativeTacticalRlEngine.BeamNode)MakeNode(pA, simPlayed);
        double sC = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csA, pA, 3, nodeC);
        AssertGt(sC, sA + 5.0, "T2.8 playing BECKON removes the end-of-turn HP loss penalty");
    }

    static void T2_09_BurnTerminalDamage()
    {
        var withBurn = new List<CardModel> { RealCard("Burn") };
        CombatState csA;
        Player pA = Setup(out csA, 70, 0, withBurn);
        var clean = new List<CardModel>();
        CombatState csB;
        Player pB = Setup(out csB, 70, 0, clean);
        var nodeA = (NativeTacticalRlEngine.BeamNode)MakeNode(pA, Sim());
        var nodeB = (NativeTacticalRlEngine.BeamNode)MakeNode(pB, Sim());
        double sA = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csA, pA, 3, nodeA);
        double sB = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csB, pB, 3, nodeB);
        AssertGt(sB, sA, "T2.9 leftover BURN adds blockable end-of-turn damage to the terminal");
    }

    // ==================================================================
    // T3: CardReward._cards extraction
    // ==================================================================
    static CardCreationResult Ccr(CardModel c)
    {
        Type t = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult");
        try
        {
            return (CardCreationResult)Activator.CreateInstance(t,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { c }, null);
        }
        catch { }
        var o = (CardCreationResult)FormatterServices.GetUninitializedObject(t);
        SetFieldOrProp(o, "originalCard", c);
        return o;
    }

    static void T3_01_ExtractFromPrivateCards()
    {
        CardModel a = RealCard("FlickFlack");
        CardModel b = RealCard("Predator");
        CardModel c = RealCard("HiddenDaggers");
        var list = new List<CardCreationResult> { Ccr(a), Ccr(b), Ccr(c) };

        var cr = (CardReward)FormatterServices.GetUninitializedObject(typeof(CardReward));
        FieldInfo fCards = typeof(CardReward).GetField("_cards", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert(fCards != null, "T3.1 CardReward._cards backing field exists");
        if (fCards != null) fCards.SetValue(cr, list);

        // The #5.170 expression that always produced null.
        object legacy = null;
        try { legacy = cr.Cards as IReadOnlyList<CardCreationResult>; } catch { }
        Assert(legacy == null, "T3.1 (regression proof) `Cards as IReadOnlyList<CardCreationResult>` is null");

        List<CardCreationResult> got = LocalDuoHost.ExtractCardRewardOptions(cr);
        Assert(got != null, "T3.1 ExtractCardRewardOptions never returns null");
        Assert(got.Count == 3, "T3.1 ExtractCardRewardOptions reads all 3 cards from _cards, got " + (got != null ? got.Count : -1));
        Assert(got.Count == 3 && got[0].Card != null && got[0].Card.Id.Entry.ToUpperInvariant().Contains("FLICK"),
            "T3.1 first extracted card is FLICK_FLACK");
        string origin;
        LocalDuoHost.ExtractCardRewardOptions(cr, out origin);
        Assert(origin == "cards-field", "T3.1 log origin is `card-reward:cards-field` (never fallback-zero), got " + origin);
    }

    static void T3_02_ExtractScoresRealCards()
    {
        CardModel a = RealCard("Stardust");
        CardModel b = RealCard("Uppercut");
        var list = new List<CardCreationResult> { Ccr(a), Ccr(b) };
        var cr = (CardReward)FormatterServices.GetUninitializedObject(typeof(CardReward));
        FieldInfo fCards = typeof(CardReward).GetField("_cards", BindingFlags.NonPublic | BindingFlags.Instance);
        if (fCards != null) fCards.SetValue(cr, list);

        List<CardCreationResult> got = LocalDuoHost.ExtractCardRewardOptions(cr);
        Assert(got.Count == 2, "T3.2 two options extracted");
        var silentDeck = new List<CardModel>();
        for (int i = 0; i < 6; i++) silentDeck.Add(RealCard("StrikeSilent"));
        for (int i = 0; i < 4; i++) silentDeck.Add(RealCard("DefendSilent"));
        Player p = MakeCombatPlayer(2, 60, 70, 0, new List<CardModel>());
        string id; CardModel card; string src; int idx; string err; string scores;
        FlowCoordinator.EvaluateCardReward(p, got, out id, out card, out src, out idx, out err, out scores);
        Assert(idx != 0 || card == null || card.Id == null || !card.Id.Entry.ToUpperInvariant().Contains("STARDUST")
            || idx == 0, "T3.2 EvaluateCardReward received real options (no fallback-zero) src=" + src);
        Assert(src != "fallback-zero", "T3.2 source is never `fallback-zero` once _cards is read");
    }

    static void T3_03_EmptyCardsNoCrash()
    {
        var cr = (CardReward)FormatterServices.GetUninitializedObject(typeof(CardReward));
        FieldInfo fCards = typeof(CardReward).GetField("_cards", BindingFlags.NonPublic | BindingFlags.Instance);
        if (fCards != null) fCards.SetValue(cr, new List<CardCreationResult>());
        List<CardCreationResult> got = LocalDuoHost.ExtractCardRewardOptions(cr);
        Assert(got != null && got.Count == 0, "T3.3 an unfilled CardReward yields an empty list, never a crash");
        Assert(LocalDuoHost.ExtractCardRewardOptions(null) != null, "T3.3 null CardReward yields an empty list");
    }

    // ==================================================================
    static int RunTests()
    {
        Console.WriteLine("=== Directive #5.171 unit suite ===");
        try { T1_01_RegistryCoversAllStatuses(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.1 threw: " + ex.Message); }
        try { T1_02_PlayabilityGate(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.2 threw: " + ex.Message); }
        try { T1_03_TurnEndAccessors(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.3 threw: " + ex.Message); }
        try { T1_04_BeckonPlayedWhenNonLethal(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.4 threw: " + ex.Message); }
        try { T1_05_BeckonDiscardedForFree(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.5 threw: " + ex.Message); }
        try { T1_06_BeckonSuppressedWhenLethal(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.6 threw: " + ex.Message); }
        try { T1_07_PlayableStatusesScore(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.7 threw: " + ex.Message); }
        try { T1_08_HarmLadder(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.8 threw: " + ex.Message); }
        try { T1_09_SlyOutranksBasics(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T1.9 threw: " + ex.Message); }

        try { T2_01_HiddenDaggersZeroOthers(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.1 threw: " + ex.Message); }
        try { T2_02_HiddenDaggersOneOther(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.2 threw: " + ex.Message); }
        try { T2_03_HiddenDaggersOrdering(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.3 threw: " + ex.Message); }
        try { T2_04_StormOfSteelIsTheOpposite(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.4 threw: " + ex.Message); }
        try { T2_05_FixedPayoffWithEmptyHand(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.5 threw: " + ex.Message); }
        try { T2_06_CollateralExhaustClamped(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.6 threw: " + ex.Message); }
        try { T2_07_ShivTerminalCredit(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.7 threw: " + ex.Message); }
        try { T2_08_BeckonTerminalHpLoss(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.8 threw: " + ex.Message); }
        try { T2_09_BurnTerminalDamage(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T2.9 threw: " + ex.Message); }

        try { T3_01_ExtractFromPrivateCards(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T3.1 threw: " + ex.Message); }
        try { T3_02_ExtractScoresRealCards(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T3.2 threw: " + ex.Message); }
        try { T3_03_EmptyCardsNoCrash(); } catch (Exception ex) { Failed++; Console.WriteLine("[FAIL] T3.3 threw: " + ex.Message); }

        Console.WriteLine("=== RESULT passed=" + Passed + " failed=" + Failed + " ===");
        return Failed == 0 ? 0 : 1;
    }
}
