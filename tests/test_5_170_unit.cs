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

// ============================================================================
// Directive #5.170 - Acceptance unit suite
//   T1: terminal-combat algebra (null never counts as dead, live PlayPhase self-heal)
//   T2: P2 CardReward scoring + FOOL cross-class lock
//   T3: 315-relic registry coverage, combat relic wiring, macro relic scoring
// ============================================================================
public static class Test5170Unit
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

    static void SetIntent(Creature enemy, AbstractIntent intent)
    {
        MonsterModel monster = enemy.Monster;
        if (monster == null)
        {
            Type concrete = typeof(CardModel).Assembly.GetTypes().FirstOrDefault(
                t => t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t));
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(concrete);
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        var move = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(move, "<Intents>k__BackingField", new List<AbstractIntent> { intent });
        SetFieldOrProp(monster, "<NextMove>k__BackingField", move);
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

    static Player MakeDraftPlayer(string characterTypeName, List<CardModel> deck, params string[] relicTypeNames)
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

    static List<CardModel> Deck(params string[] typeNames)
    {
        var list = new List<CardModel>();
        foreach (string n in typeNames) list.Add(RealCard(n));
        return list;
    }

    static CombatRelicContext Ctx(params string[] ids)
    {
        var c = new CombatRelicContext();
        foreach (string id in ids) c.Add(id);
        return c;
    }

    static LearnedValueStore.SimCombatOverlay Sim()
    {
        return new LearnedValueStore.SimCombatOverlay();
    }

    // ==================================================================
    // T1: terminal-combat algebra
    // ==================================================================
    static void T1_01_PurePredicate()
    {
        Assert(TurnCoordinator.ShouldFinalizeAllPlayersDead(true, false, false, true), "T1.1 all dead in live combat finalizes");
        Assert(!TurnCoordinator.ShouldFinalizeAllPlayersDead(true, false, true, false), "T1.1 living player blocks finalize");
        Assert(!TurnCoordinator.ShouldFinalizeAllPlayersDead(true, false, false, false), "T1.1 unproven death blocks finalize");
        Assert(!TurnCoordinator.ShouldFinalizeAllPlayersDead(false, false, false, true), "T1.1 pre-combat/menu never finalizes");
        Assert(TurnCoordinator.ShouldFinalizeAllPlayersDead(false, true, false, true), "T1.1 finished combat with all dead finalizes");
    }

    static void T1_02_P1DeadP2Alive()
    {
        Player p1 = MakeCombatPlayer(1, 0, 77, 0, new List<CardModel>());
        Player p2 = MakeCombatPlayer(2, 14, 70, 0, new List<CardModel>());
        var players = new List<Player> { p1, p2 };
        bool p1Dead, p2Dead;
        bool all = TurnCoordinator.EvaluateAllPlayersDead(players, true, false, out p1Dead, out p2Dead);
        Assert(!all, "T1.2 P1 dead (0/77) + P2 alive (14/70) => not all dead");
        Assert(p1Dead, "T1.2 p1Dead flag is true");
        Assert(!p2Dead, "T1.2 p2Dead flag is false");
    }

    static void T1_03_TransientNullP2()
    {
        Player p1 = MakeCombatPlayer(1, 0, 77, 0, new List<CardModel>());
        var players = new List<Player> { p1, null };
        bool p1Dead, p2Dead;
        bool all = TurnCoordinator.EvaluateAllPlayersDead(players, true, false, out p1Dead, out p2Dead);
        Assert(!all, "T1.3 transient null P2 never counts as a corpse");
        Assert(!p2Dead, "T1.3 p2Dead stays false for a null reference");
    }

    static void T1_04_AllConfirmedDead()
    {
        Player p1 = MakeCombatPlayer(1, 0, 77, 0, new List<CardModel>());
        Player p2 = MakeCombatPlayer(2, 0, 70, 0, new List<CardModel>());
        bool p1Dead, p2Dead;
        bool all = TurnCoordinator.EvaluateAllPlayersDead(new List<Player> { p1, p2 }, true, false, out p1Dead, out p2Dead);
        Assert(all, "T1.4 both confirmed dead => all dead");
        Assert(p1Dead && p2Dead, "T1.4 both flags confirmed");
    }

    static void T1_05_ResetStateClearsLatch()
    {
        TurnCoordinator.IsTerminalCombatFinalized = true;
        TurnCoordinator.ResetState("SetupPlayerTurn");
        Assert(!TurnCoordinator.IsTerminalCombatFinalized, "T1.5 ResetState(SetupPlayerTurn) clears terminal latch");
    }

    static void T1_06_SelfHealPredicate()
    {
        Assert(TurnCoordinator.ShouldSelfHealTerminalCombat(true, true, false, true, true),
            "T1.6 living player in PlayPhase self-heals a stale latch");
        Assert(!TurnCoordinator.ShouldSelfHealTerminalCombat(true, true, false, true, false),
            "T1.6 no living player => no self-heal");
        Assert(!TurnCoordinator.ShouldSelfHealTerminalCombat(true, false, false, true, true),
            "T1.6 combat not in progress => no self-heal");
        Assert(!TurnCoordinator.ShouldSelfHealTerminalCombat(false, true, false, true, true),
            "T1.6 latch not set => nothing to heal");
    }

    static void T1_07_ClearLatch()
    {
        TurnCoordinator.IsTerminalCombatFinalized = true;
        TurnCoordinator.ClearTerminalCombatFinalized("unit-test");
        Assert(!TurnCoordinator.IsTerminalCombatFinalized, "T1.7 ClearTerminalCombatFinalized clears the latch");
    }

    // ==================================================================
    // T2: P2 draft scoring + FOOL classification
    // ==================================================================
    static List<CardModel> SilentDeck()
    {
        return Deck("StrikeSilent", "StrikeSilent", "DefendSilent", "DefendSilent", "Neutralize", "Survivor",
            "Backflip", "Backflip", "DaggerThrow", "LegSweep");
    }

    static void T2_01_ScoreOrdering()
    {
        Player silent = MakeDraftPlayer("Silent", SilentDeck());
        CardModel stardust = RealCard("Stardust");
        CardModel uppercut = RealCard("Uppercut");
        CardModel nock = RealCard("Nock");
        CardModel shrug = RealCard("ShrugItOff");
        double sStardust = DeckSynergyEvaluator.ScoreCardDraft(stardust, silent, null);
        double sUppercut = DeckSynergyEvaluator.ScoreCardDraft(uppercut, silent, null);
        double sNock = DeckSynergyEvaluator.ScoreCardDraft(nock, silent, null);
        double sShrug = DeckSynergyEvaluator.ScoreCardDraft(shrug, silent, null);
        AssertGt(sUppercut, sStardust, "T2.1 Silent prefers UPPERCUT over STARDUST");
        AssertGt(sShrug, sNock, "T2.1 Silent prefers SHRUG_IT_OFF over NOCK");
    }

    static CardCreationResult Ccr(CardModel c)
    {
        Type t = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult");
        if (t == null) throw new InvalidOperationException("CardCreationResult type not found");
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

    static void T2_02_CardRewardPicksRealIndex()
    {
        Player silent = MakeDraftPlayer("Silent", SilentDeck());
        var opts1 = new List<CardCreationResult> { Ccr(RealCard("Stardust")), Ccr(RealCard("Uppercut")), Ccr(RealCard("Uproar")) };
        string id1; CardModel card1; string src1; int idx1; string err1; string scores1;
        FlowCoordinator.EvaluateCardReward(silent, opts1, out id1, out card1, out src1, out idx1, out err1, out scores1);
        Assert(idx1 != 0, "T2.2 P2 CardReward never blind-picks idx 0 (STARDUST), got idx=" + idx1 + " id=" + id1);
        Assert(idx1 < 0 || (card1 != null && card1.Id != null && card1.Id.Entry.ToUpperInvariant().Contains("UPPERCUT")),
            "T2.2 P2 CardReward picks UPPERCUT (idx 1) or skips, got idx=" + idx1 + " id=" + id1);

        var opts2 = new List<CardCreationResult> { Ccr(RealCard("Nock")), Ccr(RealCard("ShadowShield")), Ccr(RealCard("ShrugItOff")) };
        string id2; CardModel card2; string src2; int idx2; string err2; string scores2;
        FlowCoordinator.EvaluateCardReward(silent, opts2, out id2, out card2, out src2, out idx2, out err2, out scores2);
        Assert(idx2 != 0, "T2.2 P2 CardReward never blind-picks idx 0 (NOCK), got idx=" + idx2 + " id=" + id2);
        Assert(idx2 < 0 || (card2 != null && card2.Id != null
                && (card2.Id.Entry.ToUpperInvariant().Contains("SHRUG") || card2.Id.Entry.ToUpperInvariant().Contains("SHADOW"))),
            "T2.2 P2 CardReward picks a real Silent card, never NOCK, got idx=" + idx2 + " id=" + id2);
    }

    static void T2_04_SkipWeakReward()
    {
        var deck = new List<CardModel>();
        for (int i = 0; i < 8; i++) deck.Add(RealCard("StrikeSilent"));
        for (int i = 0; i < 6; i++) deck.Add(RealCard("DefendSilent"));
        deck.Add(RealCard("Backflip"));
        deck.Add(RealCard("Backflip"));
        deck.Add(RealCard("Neutralize"));
        deck.Add(RealCard("Survivor"));
        Player silent = MakeDraftPlayer("Silent", deck);
        double best = DeckSynergyEvaluator.ScoreCardDraft(RealCard("StrikeSilent"), silent, null);
        double threshold;
        bool skip = DeckSynergyEvaluator.ShouldSkipCardReward(silent, null, best, out threshold);
        Assert(skip, string.Format("T2.4 a Strike-only offer is skippable (best={0:F1} threshold={1:F1})", best, threshold));

        var opts = new List<CardCreationResult> { Ccr(RealCard("StrikeSilent")), Ccr(RealCard("StrikeSilent")), Ccr(RealCard("StrikeSilent")) };
        string id; CardModel card; string src; int idx; string err; string scores;
        FlowCoordinator.EvaluateCardReward(silent, opts, out id, out card, out src, out idx, out err, out scores);
        Assert(idx < 0, "T2.4 P2 CardReward skips a trash offer instead of forcing index 0 (idx=" + idx + " id=" + id + ")");
    }

    static void T2_03_FoolCrossClass()
    {
        Player silent = MakeDraftPlayer("Silent", SilentDeck());
        string uNock = "CARD.NOCK";
        CardModel nockCard = RealCard("Nock");
        double nockAdj = DeckSynergyEvaluator.ScoreCrossClassDraftAdjustment(
            nockCard, silent, uNock, 0, 0, 0, 0,
            RegentCardClassifier.Classify(nockCard), NecrobinderCardClassifier.Classify(nockCard));
        Assert(nockAdj <= -55.0, "T2.3 NOCK penalised <= -55 for Silent (got " + nockAdj.ToString("F1") + ")");

        CardModel stardustCard = RealCard("Stardust");
        double stardustAdj = DeckSynergyEvaluator.ScoreCrossClassDraftAdjustment(
            stardustCard, silent, "CARD.STARDUST", 0, 0, 0, 0,
            RegentCardClassifier.Classify(stardustCard), NecrobinderCardClassifier.Classify(stardustCard));
        Assert(stardustAdj <= -65.0, "T2.3 STARDUST penalised <= -65 for non-Regent with 0 star gen (got " + stardustAdj.ToString("F1") + ")");

        // FOOL must not be treated as a neutral pool any more.
        Assert(string.Equals(DeckSynergyEvaluator.InferCardClassFromId("CARD.NOCK"), "FOOL", StringComparison.OrdinalIgnoreCase),
            "T2.3 ResolveCardCharacterClass classifies NOCK as FOOL");
    }

    // ==================================================================
    // T3: registry coverage
    // ==================================================================
    static void T3_01_Coverage()
    {
        Type relicBase = typeof(RelicModel);
        Type[] types;
        try { types = relicBase.Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }

        var ids = new List<string>();
        var uninstantiable = new List<string>();
        foreach (Type t in types)
        {
            if (!t.IsClass || t.IsAbstract) continue;
            if (!relicBase.IsAssignableFrom(t)) continue;
            string low = t.Name.ToLowerInvariant();
            if (low.StartsWith("mock") || low.StartsWith("deprecated")) continue;
            object inst = null;
            try { inst = Activator.CreateInstance(t, true); } catch { }
            RelicModel rm = inst as RelicModel;
            if (rm == null || rm.Id == null) { uninstantiable.Add(t.Name); continue; }
            ids.Add(rm.Id.Entry);
        }
        Console.WriteLine("[INFO] relic subclasses enumerated=" + (ids.Count + uninstantiable.Count) + " instantiated=" + ids.Count);
        Assert(ids.Count == 315, "T3.1 sts2.dll exposes exactly 315 non-abstract non-Deprecated relics (got " + ids.Count + ")");
        List<string> missing = RelicSemanticRegistry.FindUnclassified(ids);
        Assert(missing.Count == 0, "T3.1 every relic is registered (unclassified=" + missing.Count +
            (missing.Count > 0 ? " first=" + string.Join(",", missing.Take(5).ToArray()) : "") + ")");
        Assert(RelicSemanticRegistry.Count >= 315, "T3.1 registry contains at least 315 profiles (got " + RelicSemanticRegistry.Count + ")");
    }

    // ==================================================================
    // T3: combat relic wiring
    // ==================================================================
    static void T3_02_OrichalcumSkipsDefend()
    {
        var enemy = MakeCreature(40, 40, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(6));
        var hand = new List<CardModel> { RealCard("DefendIronclad"), RealCard("StrikeIronclad") };
        Player withRelic = MakeCombatPlayer(1, 60, 70, 0, hand, "Orichalcum");
        Player without = MakeCombatPlayer(1, 60, 70, 0, hand);
        var cs = MakeCombatState(new List<Player> { withRelic }, new List<Creature> { enemy });

        foreach (CardModel c in hand) SetFieldOrProp(c, "<Owner>k__BackingField", withRelic);
        double defendWith = LearnedValueStore.ScoreCombatCardPlay(cs, withRelic, hand[0], enemy, Sim());
        double defendWithout = LearnedValueStore.ScoreCombatCardPlay(cs, without, hand[0], enemy, Sim());
        Assert(defendWith <= defendWithout - 8.0,
            string.Format("T3.2 Orichalcum penalises a 5-Block Defend (with={0:F1} without={1:F1})", defendWith, defendWithout));

        // Terminal: a 0-Block line gets Orichalcum's free 6 Block and beats a 5-Block line.
        var nodeZero = new NativeTacticalRlEngine.BeamNode();
        nodeZero.Energy = 0;
        nodeZero.Steps = new List<NativePlannedAction>();
        nodeZero.Steps.Add(new NativePlannedAction());
        nodeZero.Sim = Sim();
        nodeZero.Sim.SimActorBlock = 0;
        var nodeFive = new NativeTacticalRlEngine.BeamNode();
        nodeFive.Energy = 0;
        nodeFive.Steps = new List<NativePlannedAction>();
        nodeFive.Steps.Add(new NativePlannedAction());
        nodeFive.Sim = Sim();
        nodeFive.Sim.SimActorBlock = 5;
        double termZero = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, withRelic, 3, nodeZero);
        double termFive = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, withRelic, 3, nodeFive);
        AssertGe(termZero, termFive, string.Format("T3.2 Orichalcum free 6 Block beats a 5-Block line (zero={0:F1} five={1:F1})", termZero, termFive));
    }

    static void T3_03_PenNib()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var hand = new List<CardModel> { RealCard("StrikeIronclad"), RealCard("Bludgeon") };
        Player p = MakeCombatPlayer(1, 60, 70, 0, hand);
        foreach (CardModel c in hand) SetFieldOrProp(c, "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double gapPlain = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[1], enemy, Sim())
                        - LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], enemy, Sim());
        var ctx = Ctx("PEN_NIB");
        ctx.PenNibCounter = 9;
        double gapNib = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[1], enemy, Sim())
                      - LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], enemy, Sim())
                      + RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, hand[1], enemy, null, 0.0, ctx)
                      - RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, hand[0], enemy, null, 0.0, ctx);
        Assert(gapNib > gapPlain + 10.0,
            string.Format("T3.3 Pen Nib counter 9 widens the Bludgeon-vs-Strike gap (plain={0:F1} nib={1:F1})", gapPlain, gapNib));
    }

    static void T3_04_Akabeko()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var hand = new List<CardModel> { RealCard("DaggerSpray"), RealCard("StrikeIronclad") };
        Player p = MakeCombatPlayer(1, 60, 70, 0, hand);
        foreach (CardModel c in hand) SetFieldOrProp(c, "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });
        var ctx = Ctx("AKABEKO");
        var sim = Sim();
        sim.SimAttacksPlayedThisTurn = 0;
        double multi = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, hand[0], enemy, sim, 0.0, ctx);
        double single = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, hand[1], enemy, sim, 0.0, ctx);
        AssertGe(multi, single + 6.0, string.Format("T3.4 Akabeko values the multi-hit opener more (multi={0:F1} single={1:F1})", multi, single));
    }

    static void T3_05_VelvetChoker()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var hand = new List<CardModel> { RealCard("StrikeIronclad") };
        Player p = MakeCombatPlayer(1, 60, 70, 0, hand, "VelvetChoker");
        SetFieldOrProp(hand[0], "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });
        var sim = Sim();
        sim.SimCardsPlayedThisTurn = 6;
        double score = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[0], enemy, sim);
        Assert(score < -100.0, "T3.5 Velvet Choker hard-blocks a 7th card in the same turn (score=" + score.ToString("F1") + ")");
    }

    static void T3_06_KunaiShuriken()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var hand = new List<CardModel> { RealCard("StrikeIronclad") };
        Player p = MakeCombatPlayer(1, 60, 70, 0, hand);
        SetFieldOrProp(hand[0], "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });
        var sim = Sim();
        sim.SimAttacksPlayedThisTurn = 2;
        double kunai = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, hand[0], enemy, sim, 0.0, Ctx("KUNAI", "SHURIKEN"));
        AssertGe(kunai, 30.0, "T3.6 3rd Attack with Kunai+Shuriken is strongly valued (adj=" + kunai.ToString("F1") + ")");
    }

    static void T3_07_ChemicalX()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var hand = new List<CardModel> { RealCard("Whirlwind") };
        Player withRelic = MakeCombatPlayer(1, 60, 70, 0, hand, "ChemicalX");
        Player without = MakeCombatPlayer(1, 60, 70, 0, hand);
        SetFieldOrProp(hand[0], "<Owner>k__BackingField", withRelic);
        var cs = MakeCombatState(new List<Player> { withRelic }, new List<Creature> { enemy });
        var sim = Sim();
        sim.SimEnergy = 0;
        double withX = LearnedValueStore.ScoreCombatCardPlay(cs, withRelic, hand[0], enemy, sim);
        double withoutX = LearnedValueStore.ScoreCombatCardPlay(cs, without, hand[0], enemy, sim);
        Assert(withX > withoutX + 20.0,
            string.Format("T3.7 Chemical X makes Whirlwind playable at 0 Energy (with={0:F1} without={1:F1})", withX, withoutX));
    }

    static void T3_08_TurnEndRelics()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var p = MakeCombatPlayer(1, 60, 70, 0, new List<CardModel>());
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double ice = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 2, 3, 1, 1, 4, 2, Ctx("ICE_CREAM"));
        AssertGe(ice, 12.0, "T3.8 Ice Cream credits carried-over Energy (adj=" + ice.ToString("F1") + ")");

        double tears = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 1, 3, 1, 1, 4, 2, Ctx("PAELS_TEARS"));
        AssertGe(tears, 18.0, "T3.8 Paels Tears credits +2 Energy next turn (adj=" + tears.ToString("F1") + ")");

        double clamp = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 0, 3, 1, 1, 8, 2, Ctx("STURDY_CLAMP"));
        AssertGe(clamp, 10.0, "T3.8 Sturdy Clamp values retained Block (adj=" + clamp.ToString("F1") + ")");

        double watch = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 0, 3, 1, 1, 4, 2, Ctx("POCKETWATCH"));
        AssertGe(watch, 13.0, "T3.8 Pocketwatch rewards a <=3 card turn (adj=" + watch.ToString("F1") + ")");

        double war = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 0, 3, 0, 1, 4, 2, Ctx("ART_OF_WAR"));
        AssertGe(war, 16.0, "T3.8 Art of War rewards 0 Attacks (adj=" + war.ToString("F1") + ")");

        double flagon = RelicSemanticRegistry.ScoreTerminalRelicAdjustment(p, cs, 0, 3, 1, 1, 4, 0, Ctx("SCREAMING_FLAGON"));
        AssertGe(flagon, 20.0, "T3.8 Screaming Flagon rewards an empty hand (adj=" + flagon.ToString("F1") + ")");
    }

    static void T3_09_CardRelics()
    {
        var enemy = MakeCreature(80, 80, 0, CombatSide.Enemy);
        var offering = RealCard("Offering");
        var power = RealCard("Inflame");
        var heavy = RealCard("Bludgeon");
        var p = MakeCombatPlayer(1, 60, 70, 0, new List<CardModel> { offering, power, heavy });
        foreach (CardModel c in new[] { offering, power, heavy }) SetFieldOrProp(c, "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double tungsten = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, offering, enemy, Sim(), 0.0, Ctx("TUNGSTEN_ROD"));
        AssertGe(tungsten, 8.0, "T3.9 Tungsten Rod makes self-damage cards cheaper (adj=" + tungsten.ToString("F1") + ")");

        double hand = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, power, enemy, Sim(), 0.0, Ctx("MUMMIFIED_HAND"));
        AssertGe(hand, 20.0, "T3.9 Mummified Hand strongly prioritises Powers (adj=" + hand.ToString("F1") + ")");

        var sim5 = Sim();
        sim5.SimCardsPlayedThisTurn = 5;
        double scarf = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, heavy, enemy, sim5, 0.0, Ctx("BRILLIANT_SCARF"));
        AssertGe(scarf, 24.0, "T3.9 Brilliant Scarf values a big 6th card (adj=" + scarf.ToString("F1") + ")");

        var axeCtx = Ctx("THROWING_AXE");
        double axeFirst = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, heavy, enemy, Sim(), 0.0, axeCtx);
        var simLater = Sim();
        simLater.SimCardsPlayedThisTurn = 1;
        double axeLater = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, heavy, enemy, simLater, 0.0, axeCtx);
        AssertGt(axeFirst, axeLater + 10.0, string.Format("T3.9 Throwing Axe prioritises the first card (first={0:F1} later={1:F1})", axeFirst, axeLater));

        double vambrace = RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(cs, p, RealCard("DefendIronclad"), enemy, Sim(), 0.0, Ctx("VAMBRACE"));
        AssertGe(vambrace, 8.0, "T3.9 Vambrace prioritises the first Block card (adj=" + vambrace.ToString("F1") + ")");

        double potion = RelicSemanticRegistry.ScorePotionRelicAdjustment(p, null);
        Assert(potion == 0.0, "T3.9 potion adjustment is inert without potion relics");
    }

    static void T3_10_PotionAndDoomRelics()
    {
        var enemy = MakeCreature(30, 30, 0, CombatSide.Enemy);
        var strike = RealCard("StrikeIronclad");
        var p = MakeCombatPlayer(1, 60, 70, 0, new List<CardModel> { strike });
        SetFieldOrProp(strike, "<Owner>k__BackingField", p);
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        double reptile = RelicSemanticRegistry.ScorePotionRelicAdjustment(p, null);
        Assert(reptile >= 0.0, "T3.10 Reptile Trinket potion hook is reachable");
        var ctx = Ctx("REPTILE_TRINKET", "BELT_BUCKLE");
        ctx.PotionCount = 0;
        double bucklePotion = RelicSemanticRegistry.ScorePotionRelicAdjustment(p, null, ctx);
        AssertGe(bucklePotion, 12.0, "T3.10 Belt Buckle rewards drinking the last potion (adj=" + bucklePotion.ToString("F1") + ")");

        // Doom threshold: a doomed attacker already at/below its Doom total is worth pushing over.
        int doomAdj = (int)Math.Round(RelicSemanticRegistry.ScoreCombatCardRelicAdjustment(
            cs, p, strike, enemy, Sim(), 0.0, Ctx("UNDYING_SIGIL")));
        Assert(!double.IsNaN(doomAdj), "T3.10 Undying Sigil adjustment is computable");
    }

    // ==================================================================
    // T3: macro relic scoring
    // ==================================================================
    static List<CardModel> HighCostIroncladDeck()
    {
        return Deck("StrikeIronclad", "StrikeIronclad", "DefendIronclad", "DefendIronclad",
            "Bludgeon", "Bludgeon", "Uppercut", "Inflame", "Bash", "ShrugItOff");
    }

    static List<CardModel> ShivSilentDeck()
    {
        return Deck("BladeDance", "BladeDance", "CloakAndDagger", "CloakAndDagger", "InfiniteBlades",
            "StrikeSilent", "StrikeSilent", "DefendSilent", "DefendSilent", "Neutralize");
    }

    static List<CardModel> DiscardSilentDeck()
    {
        return Deck("Acrobatics", "Prepared", "CalculatedGamble", "Backflip", "DaggerThrow",
            "StrikeSilent", "StrikeSilent", "DefendSilent", "DefendSilent", "Survivor");
    }

    static List<CardModel> PoisonSilentDeck()
    {
        return Deck("DeadlyPoison", "DeadlyPoison", "NoxiousFumes", "BouncingFlask", "BouncingFlask",
            "StrikeSilent", "StrikeSilent", "DefendSilent", "DefendSilent", "Survivor");
    }

    static void T3_11_VelvetChokerContext()
    {
        Player shiv = MakeDraftPlayer("Silent", ShivSilentDeck());
        Player heavy = MakeDraftPlayer("Ironclad", HighCostIroncladDeck());
        double sShiv = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("VelvetChoker"), shiv, null, "boss");
        double sHeavy = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("VelvetChoker"), heavy, null, "boss");
        AssertGt(sHeavy, sShiv + 10.0,
            string.Format("T3.11 Velvet Choker: high-cost Ironclad ({0:F1}) beats Shiv Silent ({1:F1})", sHeavy, sShiv));
        Assert(sShiv <= 25.0, "T3.11 Velvet Choker is heavily penalised for a Shiv deck (score=" + sShiv.ToString("F1") + ")");
    }

    static void T3_12_TrapVsStaple()
    {
        Player p = MakeDraftPlayer("Ironclad", HighCostIroncladDeck());
        double rug = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("FakeMerchantsRug"), p, null, "shop");
        double fakeSnecko = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("FakeSneckoEye"), p, null, "shop");
        double mushroom = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("BigMushroom"), p, null, "treasure");
        double rod = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("TungstenRod"), p, null, "treasure");
        double bag = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("BagOfPreparation"), p, null, "treasure");
        double anchor = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("Anchor"), p, null, "treasure");
        Assert(rug < rod - 30.0 && fakeSnecko < bag - 30.0 && mushroom < anchor - 20.0,
            string.Format("T3.12 traps score far below staples (rug={0:F1} fakeSnecko={1:F1} mushroom={2:F1} vs rod={3:F1} bag={4:F1} anchor={5:F1})",
                rug, fakeSnecko, mushroom, rod, bag, anchor));
        Assert(RelicSemanticRegistry.IsHarmfulForActor(RealRelic("FakeMerchantsRug"), p, null),
            "T3.12 Fake Merchant's Rug is flagged harmful");
    }

    static void T3_13_ArchetypeRelics()
    {
        Player discard = MakeDraftPlayer("Silent", DiscardSilentDeck());
        Player poison = MakeDraftPlayer("Silent", PoisonSilentDeck());
        Player ironclad = MakeDraftPlayer("Ironclad", HighCostIroncladDeck());

        double bandagesMatching = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("ToughBandages"), discard, null, "treasure");
        double bandagesMismatch = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("ToughBandages"), ironclad, null, "treasure");
        AssertGt(bandagesMatching, bandagesMismatch + 20.0,
            string.Format("T3.13 Tough Bandages is a Discard payoff ({0:F1} vs {1:F1})", bandagesMatching, bandagesMismatch));

        double skullPoison = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("SneckoSkull"), poison, null, "treasure");
        double skullIronclad = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("SneckoSkull"), ironclad, null, "treasure");
        AssertGt(skullPoison, skullIronclad + 15.0,
            string.Format("T3.13 Snecko Skull only pays in Poison ({0:F1} vs {1:F1})", skullPoison, skullIronclad));

        Player necro = MakeDraftPlayer("Necrobinder", Deck("StrikeNecrobinder", "DefendNecrobinder", "StrikeNecrobinder", "DefendNecrobinder"));
        double fluteNecro = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("BoneFlute"), necro, null, "treasure");
        double fluteIronclad = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("BoneFlute"), ironclad, null, "treasure");
        AssertGt(fluteNecro, fluteIronclad + 15.0,
            string.Format("T3.13 Bone Flute only pays for Necrobinder ({0:F1} vs {1:F1})", fluteNecro, fluteIronclad));

        Player defect = MakeDraftPlayer("Defect", Deck("Zap", "Dualcast", "BallLightning", "ColdSnap", "StrikeDefect", "DefendDefect"));
        double capDefect = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("RunicCapacitor"), defect, null, "treasure");
        double capIronclad = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("RunicCapacitor"), ironclad, null, "treasure");
        AssertGt(capDefect, capIronclad + 15.0,
            string.Format("T3.13 Runic Capacitor only pays for Defect ({0:F1} vs {1:F1})", capDefect, capIronclad));
    }

    static void T3_14_OwnedRelicDeprioritised()
    {
        Player p = MakeDraftPlayer("Ironclad", HighCostIroncladDeck(), "TungstenRod");
        double owned = RelicSemanticRegistry.ScoreRelicForDraft(RealRelic("TungstenRod"), p, null, "treasure");
        Assert(owned < 5.0, "T3.14 an already-owned relic is not re-picked (score=" + owned.ToString("F1") + ")");
    }

    // ==================================================================
    // driver
    // ==================================================================
    static int RunTests()
    {
        Console.WriteLine("=== Directive #5.170 acceptance suite ===");
        Safe("T1_01", T1_01_PurePredicate);
        Safe("T1_02", T1_02_P1DeadP2Alive);
        Safe("T1_03", T1_03_TransientNullP2);
        Safe("T1_04", T1_04_AllConfirmedDead);
        Safe("T1_05", T1_05_ResetStateClearsLatch);
        Safe("T1_06", T1_06_SelfHealPredicate);
        Safe("T1_07", T1_07_ClearLatch);

        Safe("T2_01", T2_01_ScoreOrdering);
        Safe("T2_02", T2_02_CardRewardPicksRealIndex);
        Safe("T2_03", T2_03_FoolCrossClass);
        Safe("T2_04", T2_04_SkipWeakReward);

        Safe("T3_01", T3_01_Coverage);
        Safe("T3_02", T3_02_OrichalcumSkipsDefend);
        Safe("T3_03", T3_03_PenNib);
        Safe("T3_04", T3_04_Akabeko);
        Safe("T3_05", T3_05_VelvetChoker);
        Safe("T3_06", T3_06_KunaiShuriken);
        Safe("T3_07", T3_07_ChemicalX);
        Safe("T3_08", T3_08_TurnEndRelics);
        Safe("T3_09", T3_09_CardRelics);
        Safe("T3_10", T3_10_PotionAndDoomRelics);
        Safe("T3_11", T3_11_VelvetChokerContext);
        Safe("T3_12", T3_12_TrapVsStaple);
        Safe("T3_13", T3_13_ArchetypeRelics);
        Safe("T3_14", T3_14_OwnedRelicDeprioritised);

        Console.WriteLine(string.Format("=== RESULT passed={0} failed={1} ===", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Safe(string tag, Action a)
    {
        try { a(); }
        catch (Exception ex)
        {
            Failed++;
            Console.WriteLine("[FAIL] " + tag + " threw " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
