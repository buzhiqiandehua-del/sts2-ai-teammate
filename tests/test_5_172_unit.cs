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
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

// ============================================================================
// Directive #5.172 — Acceptance unit suite
//   T1: full Silent 91-card + reaction-power combat simulation, SerpentForm /
//       Strangle / Panache / Gravity per-card-play engine, per-Skill ordering
//       (Pinpoint / Pounce / PreciseCut / Anticipate / Expose / TheHunt)
//   T2: AllEnemies `target == null` parity (FLICK_FLACK vs STRIKE_SILENT) and
//       stale discard-engine suppression
//   T3: PowerImpactRegistry (133 CardType.Power) + strategic HP-for-Power
//       horizon valuation (healthy / lethal / short-fight / sustain)
// ============================================================================
public static class Test5172Unit
{
    static int Passed = 0;
    static int Failed = 0;

    static readonly MethodInfo _advance = typeof(NativeTacticalRlEngine).GetMethod(
        "AdvanceSimStateWithUsed", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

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

    // ------------------------------------------------------------------ infrastructure
    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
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

    static void AddPower(Creature c, string typeName, int amount)
    {
        try
        {
            var list = c.Powers as List<PowerModel>;
            if (list != null) list.Add(RealPower(typeName, amount));
        }
        catch { }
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
        var exhaust = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(exhaust, "_cards", new List<CardModel>());
        SetFieldOrProp(exhaust, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<ExhaustPile>k__BackingField", exhaust);
        SetFieldOrProp(pcs, "_exhaustPile", exhaust);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        var relics = new List<RelicModel>();
        if (relicTypeNames != null)
        {
            foreach (string rn in relicTypeNames) relics.Add(RealRelic(rn));
        }
        SetFieldOrProp(p, "_relics", relics);
        SetFieldOrProp(p, "<Relics>k__BackingField", relics);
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

    static Player Setup(out CombatState cs, int enemyHp, int enemyIntent, List<CardModel> hand, params string[] relics)
    {
        return SetupMulti(out cs, new int[] { enemyHp }, enemyIntent, hand, relics);
    }

    static Player SetupMulti(out CombatState cs, int[] enemyHps, int enemyIntent, List<CardModel> hand, params string[] relics)
    {
        Player p = MakeCombatPlayer(2, 60, 70, 0, hand, relics);
        var enemies = new List<Creature>();
        foreach (int hp in enemyHps)
        {
            Creature e = MakeCreature(hp, hp, 0, CombatSide.Enemy);
            if (enemyIntent > 0) SetAttackIntent(e, enemyIntent);
            enemies.Add(e);
        }
        cs = MakeCombatState(new List<Player> { p }, enemies);
        return p;
    }

    static LearnedValueStore.SimCombatOverlay Sim()
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = 3;
        return sim;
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

    static string PlanHead(List<NativePlannedAction> plan)
    {
        if (plan == null || plan.Count == 0) return "<empty>";
        var a = plan[0];
        if (a == null) return "<null>";
        if (a.Action != null && a.Action.Kind == "end_turn") return "end_turn";
        if (a.CardModel != null && a.CardModel.Id != null) return a.CardModel.Id.Entry;
        return "<unknown>";
    }

    // ==================================================================
    // T1: Silent 91-card + reaction power semantics
    // ==================================================================
    static void T1_01_SilentPoolFullyClassified()
    {
        int n = SilentCardClassifier.SilentPoolCardIds.Length;
        Assert(n == 91, "T1.1 SilentCardPool roster holds exactly 91 cards, got " + n);
        var missing = SilentCardClassifier.FindUnclassified(SilentCardClassifier.SilentPoolCardIds);
        Assert(missing.Count == 0, "T1.1 unclassified Silent cards == 0 (missing=" + string.Join(",", missing.ToArray()) + ")");
    }

    static void T1_02_SerpentFormPlaysBlockSkills()
    {
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var hand = new List<CardModel> { RealCard("DefendSilent"), RealCard("Deflect"), RealCard("Backflip") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, hand);        // enemy NOT attacking
        AddPower(p.Creature, "SerpentFormPower", 4);
        var plan = Plan(cs, p);
        string head = PlanHead(plan);
        Console.WriteLine("  serpent-form plan head: " + head);
        Assert(head != "end_turn" && head != "<empty>",
            "T1.2 SERPENT_FORM active + enemy idle: AI plays a Skill for 4 damage instead of ending the turn (" + head + ")");
        bool isHandSkill = false;
        if (plan.Count > 0 && plan[0].CardModel != null)
        {
            foreach (var h in hand) if (h == plan[0].CardModel) isHandSkill = true;
        }
        Assert(isHandSkill, "T1.2 the played card is one of DEFEND_SILENT / DEFLECT / BACKFLIP");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    static void T1_03_SerpentFormReactionValue()
    {
        var hand = new List<CardModel> { RealCard("DefendSilent"), RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, hand);
        double before = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[0], cs.Enemies[0], Sim(), 5.0);
        AddPower(p.Creature, "SerpentFormPower", 4);
        double after = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[0], cs.Enemies[0], Sim(), 5.0);
        Console.WriteLine("  reaction value before=" + before.ToString("F2") + " after=" + after.ToString("F2"));
        AssertGt(after, before + 4.0, "T1.3 SERPENT_FORM adds real per-card-play reaction value");
        // And the sim actually books the damage on the enemy.
        var sim = Advance(cs, p, hand[0], null, Sim());
        int booked = sim.SimExtraDamage.ContainsKey(cs.Enemies[0]) ? sim.SimExtraDamage[cs.Enemies[0]] : 0;
        Assert(booked >= 4, "T1.3 beam sim books >=4 SerpentForm damage on a Defend play, got " + booked);
    }

    static void T1_04_StrangleReaction()
    {
        var hand = new List<CardModel> { RealCard("DefendSilent"), RealCard("Deflect") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, hand);
        double none = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[0], cs.Enemies[0], Sim(), 5.0);
        AddPower(cs.Enemies[0], "StranglePower", 3);
        double strangled = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[0], cs.Enemies[0], Sim(), 5.0);
        Console.WriteLine("  strangle reaction none=" + none.ToString("F2") + " strangled=" + strangled.ToString("F2"));
        AssertGt(strangled, none + 3.0, "T1.4 STRANGLE_POWER on the enemy makes every card play bleed real HP");
        var sim = Advance(cs, p, hand[1], null, Sim());
        int booked = sim.SimExtraDamage.ContainsKey(cs.Enemies[0]) ? sim.SimExtraDamage[cs.Enemies[0]] : 0;
        Assert(booked >= 3, "T1.4 beam sim books the Strangle chip damage, got " + booked);
    }

    static void T1_05_StrangleOrdering()
    {
        var strangle = RealCard("Strangle");
        var shiv = RealCard("Shiv");
        var hand = new List<CardModel> { strangle, shiv, RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        double sStrangle = LearnedValueStore.ScoreCombatCardPlay(cs, p, strangle, cs.Enemies[0], Sim());
        double sShiv = LearnedValueStore.ScoreCombatCardPlay(cs, p, shiv, cs.Enemies[0], Sim());
        Console.WriteLine("  strangle=" + sStrangle.ToString("F1") + " shiv=" + sShiv.ToString("F1"));
        AssertGt(sStrangle, sShiv, "T1.5 STRANGLE outranks a cheap Shiv (play Strangle BEFORE the cheap cards)");
    }

    static void T1_06_PinpointCostDrop()
    {
        var pinpoint = RealCard("Pinpoint");
        var hand = new List<CardModel> { pinpoint, RealCard("DefendSilent"), RealCard("Deflect") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        var sim0 = Sim();
        int cost0 = LearnedValueStore.GetEffectiveCardEnergyCost(pinpoint, p, sim0);
        var sim2 = Sim();
        sim2.SimCardsPlayedThisTurn = 2;
        sim2.SimSkillsPlayedThisTurn = 2;
        int cost2 = LearnedValueStore.GetEffectiveCardEnergyCost(pinpoint, p, sim2);
        Console.WriteLine("  pinpoint cost 0 skills=" + cost0 + " 2 skills=" + cost2);
        Assert(cost0 == 3, "T1.6 PINPOINT printed cost is 3 with no prior card, got " + cost0);
        Assert(cost2 == 1, "T1.6 PINPOINT cost drops to 1 after two cards played, got " + cost2);
    }

    static void T1_07_PounceGrantsFreeSkill()
    {
        var pounce = RealCard("Pounce");
        var nightmare = RealCard("Nightmare");
        var hand = new List<CardModel> { pounce, nightmare, RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        var sim = Advance(cs, p, pounce, cs.Enemies[0], Sim());
        Assert(sim.SimFreeSkill, "T1.7 POUNCE sets SimFreeSkill so the NEXT Skill costs 0");
        int nightCost = LearnedValueStore.GetEffectiveCardEnergyCost(nightmare, p, sim);
        Assert(nightCost == 0, "T1.7 NIGHTMARE (3 cost) becomes free after Pounce, got " + nightCost);
    }

    static void T1_08_PreciseCutLast()
    {
        var precise = RealCard("PreciseCut");
        var hand = new List<CardModel> { precise, RealCard("DefendSilent"), RealCard("Deflect"), RealCard("Backflip") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        var simEarly = Sim();
        double dmgEarly = LearnedValueStore.EstimateCardEffectiveDamage(precise, p, cs.Enemies[0], 1, simEarly, 3);
        var simLate = Sim();
        simLate.SimCardsPlayedThisTurn = 3;
        double dmgLate = LearnedValueStore.EstimateCardEffectiveDamage(precise, p, cs.Enemies[0], 1, simLate, 3);
        Console.WriteLine("  precise cut early=" + dmgEarly.ToString("F1") + " late=" + dmgLate.ToString("F1"));
        AssertGt(dmgLate, dmgEarly + 2.0, "T1.8 PRECISE_CUT hits harder with a smaller remaining hand (play it LAST)");
    }

    static void T1_09_AnticipateBeforeBlock()
    {
        var defend = RealCard("DefendSilent");
        var hand = new List<CardModel> { RealCard("Anticipate"), defend };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        double plain = LearnedValueStore.EstimateCardEffectiveBlock(defend, p, Sim());
        var simDex = Sim();
        simDex.SimDexterityDelta = 2;
        double boosted = LearnedValueStore.EstimateCardEffectiveBlock(defend, p, simDex);
        Console.WriteLine("  defend block plain=" + plain.ToString("F1") + " after Anticipate=" + boosted.ToString("F1"));
        AssertGt(boosted, plain + 1.5, "T1.9 ANTICIPATE's +2 Dexterity makes the following Block card strictly bigger");
        var advanced = Advance(cs, p, hand[0], null, Sim());
        Assert(advanced.SimDexterityDelta >= 2, "T1.9 playing ANTICIPATE books +2 SimDexterityDelta, got " + advanced.SimDexterityDelta);
    }

    static void T1_10_ExposeBeforeAttacks()
    {
        var expose = RealCard("Expose");
        var hand = new List<CardModel> { expose, RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        SetFieldOrProp(cs.Enemies[0], "_block", 14);
        SetFieldOrProp(cs.Enemies[0], "<Block>k__BackingField", 14);
        Console.WriteLine("  debug target.Block=" + cs.Enemies[0].Block);
        double intoBlock = LearnedValueStore.ScoreCombatCardPlay(cs, p, expose, cs.Enemies[0], Sim());
        SetFieldOrProp(cs.Enemies[0], "_block", 0);
        SetFieldOrProp(cs.Enemies[0], "<Block>k__BackingField", 0);
        double noBlock = LearnedValueStore.ScoreCombatCardPlay(cs, p, expose, cs.Enemies[0], Sim());
        Console.WriteLine("  expose into 14 block=" + intoBlock.ToString("F1") + " no block=" + noBlock.ToString("F1"));
        AssertGt(intoBlock, noBlock + 8.0, "T1.10 EXPOSE is prioritized when the target carries Block");
    }

    static void T1_11_TheHuntFatalBonus()
    {
        var hunt = RealCard("TheHunt");
        var hand = new List<CardModel> { hunt, RealCard("StrikeSilent") };
        CombatState cs;
        Player p = Setup(out cs, 8, 8, hand);            // 10-damage Hunt is a clean kill
        double fatal = LearnedValueStore.ScoreCombatCardPlay(cs, p, hunt, cs.Enemies[0], Sim());
        SetFieldOrProp(cs.Enemies[0], "_currentHp", 120);
        double plain = LearnedValueStore.ScoreCombatCardPlay(cs, p, hunt, cs.Enemies[0], Sim());
        Console.WriteLine("  the hunt fatal=" + fatal.ToString("F1") + " plain=" + plain.ToString("F1"));
        AssertGt(fatal, plain + 40.0, "T1.11 THE_HUNT earns its +45 fatal-finisher bonus on a kill");
    }

    static void T1_12_PanacheAndGravity()
    {
        var defend = RealCard("DefendSilent");
        var hand = new List<CardModel> { defend, RealCard("Deflect") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, hand);
        var sim = Sim();
        sim.SimCardsPlayedThisTurn = 4;                 // this play is the 5th card
        double noPanache = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, defend, cs.Enemies[0], sim, 5.0);
        AddPower(p.Creature, "PanachePower", 10);
        double withPanache = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, defend, cs.Enemies[0], sim, 5.0);
        Console.WriteLine("  panache 5th-card value no=" + noPanache.ToString("F2") + " yes=" + withPanache.ToString("F2"));
        AssertGt(withPanache, noPanache + 10.0, "T1.12 PANACHE pays out on the 5th card played");

        var simG = Sim();
        double noGravity = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, defend, cs.Enemies[0], simG, 5.0);
        AddPower(p.Creature, "GravityPower", 3);
        double withGravity = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, defend, cs.Enemies[0], simG, 5.0);
        AssertGt(withGravity, noGravity + 3.0, "T1.12 GRAVITY_POWER adds per-card-play AoE value");
    }

    static void T1_13_AfterimageAndJuggernaut()
    {
        var defend = RealCard("DefendSilent");
        var hand = new List<CardModel> { defend, RealCard("Deflect") };
        CombatState cs;
        Player p = Setup(out cs, 200, 8, hand);
        double baseVal = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[1], cs.Enemies[0], Sim(), 0.0);
        AddPower(p.Creature, "AfterimagePower", 1);
        double afterVal = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, hand[1], cs.Enemies[0], Sim(), 0.0);
        AssertGt(afterVal, baseVal + 1.0, "T1.13 AFTERIMAGE credits Block on every card played");
        AddPower(p.Creature, "JuggernautPower", 6);
        double juggVal = LearnedValueStore.ComputeCardPlayReactionValue(cs, p, defend, cs.Enemies[0], Sim(), 5.0);
        AssertGt(juggVal, afterVal + 5.0, "T1.13 JUGGERNAUT credits damage on a Block gain");
    }

    // ==================================================================
    // T2: AllEnemies target-null parity + stale discard-engine suppression
    // ==================================================================
    static void T2_01_FlickFlackBeatsStrikeOneEnemy()
    {
        var flick = RealCard("FlickFlack");
        var strike = RealCard("StrikeSilent");
        var hand = new List<CardModel> { flick, strike, RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        double sFlick = LearnedValueStore.ScoreCombatCardPlay(cs, p, flick, null, Sim());
        double sStrike = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, cs.Enemies[0], Sim());
        Console.WriteLine("  1 enemy: FLICK_FLACK=" + sFlick.ToString("F2") + " STRIKE=" + sStrike.ToString("F2"));
        AssertGt(sFlick, sStrike, "T2.1 with NO discard engine, 7-dmg AoE FLICK_FLACK strictly outscores 6-dmg STRIKE");
    }

    static void T2_02_FlickFlackBeatsStrikeVulnerable()
    {
        var flick = RealCard("FlickFlack");
        var strike = RealCard("StrikeSilent");
        var hand = new List<CardModel> { flick, strike, RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        AddPower(cs.Enemies[0], "VulnerablePower", 2);
        double sFlick = LearnedValueStore.ScoreCombatCardPlay(cs, p, flick, null, Sim());
        double sStrike = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, cs.Enemies[0], Sim());
        Console.WriteLine("  vulnerable: FLICK_FLACK=" + sFlick.ToString("F2") + " STRIKE=" + sStrike.ToString("F2"));
        AssertGt(sFlick, sStrike, "T2.2 the AoE keeps the target's Vulnerable multiplier (target == null parity)");
        double dmgFlick = LearnedValueStore.EstimateCardEffectiveDamage(flick, p, null, 1, Sim(), 3, cs);
        double dmgStrike = LearnedValueStore.EstimateCardEffectiveDamage(strike, p, cs.Enemies[0], 1, Sim(), 3, cs);
        Console.WriteLine("  vulnerable damage: flick=" + dmgFlick.ToString("F2") + " strike=" + dmgStrike.ToString("F2"));
        AssertGt(dmgFlick, dmgStrike, "T2.2 AoE damage estimate applies the per-enemy Vulnerable (7*1.5=10.5 > 9)");
    }

    static void T2_03_FlickFlackTwoEnemies()
    {
        var flick = RealCard("FlickFlack");
        var strike = RealCard("StrikeSilent");
        var hand = new List<CardModel> { flick, strike, RealCard("DefendSilent") };
        CombatState cs;
        Player p = SetupMulti(out cs, new int[] { 120, 120 }, 8, hand);
        double sFlick = LearnedValueStore.ScoreCombatCardPlay(cs, p, flick, null, Sim());
        double sStrike = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, cs.Enemies[0], Sim());
        Console.WriteLine("  2 enemies: FLICK_FLACK=" + sFlick.ToString("F2") + " STRIKE=" + sStrike.ToString("F2"));
        AssertGt(sFlick, sStrike + 15.0, "T2.3 against 2 enemies FLICK_FLACK wins by a wide margin");
    }

    static void T2_04_DiscardEngineSuppression()
    {
        var flick = RealCard("FlickFlack");
        var strike = RealCard("StrikeSilent");
        var survivor = RealCard("Survivor");
        var hand = new List<CardModel> { flick, strike, survivor };
        CombatState cs;
        Player p = Setup(out cs, 120, 8, hand);
        var simHeld = Sim();
        int engines = LearnedValueStore.CountPlayableDiscardEnginesInHand(cs, p, simHeld, flick, 3);
        double sHeld = LearnedValueStore.ScoreCombatCardPlay(cs, p, flick, null, simHeld);
        Console.WriteLine("  with SURVIVOR in hand: engines=" + engines + " FLICK_FLACK=" + sHeld.ToString("F2"));
        Assert(engines == 1, "T2.4 SURVIVOR counts as a live discard engine, got " + engines);
        Assert(sHeld < LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, cs.Enemies[0], simHeld),
            "T2.4 while SURVIVOR is live, FLICK_FLACK is held to be discarded for free");

        var simSpent = Sim();
        simSpent.SimPlayedCards.Add(survivor);
        int enginesAfter = LearnedValueStore.CountPlayableDiscardEnginesInHand(cs, p, simSpent, flick, 0);
        Assert(enginesAfter == 0, "T2.4 SURVIVOR already played -> 0 live engines, got " + enginesAfter);
        double sAfter = LearnedValueStore.ScoreCombatCardPlay(cs, p, flick, null, simSpent);
        Console.WriteLine("  after SURVIVOR spent: FLICK_FLACK=" + sAfter.ToString("F2"));
        AssertGt(sAfter, sHeld + 40.0, "T2.4 once SURVIVOR is spent, FLICK_FLACK is no longer suppressed");
    }

    static void T2_05_BeamPrefersAoE()
    {
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var flick = RealCard("FlickFlack");
        var strike = RealCard("StrikeSilent");
        var hand = new List<CardModel> { flick, strike };
        CombatState cs;
        Player p = SetupMulti(out cs, new int[] { 130, 130 }, 8, hand);
        var plan = Plan(cs, p);
        string head = PlanHead(plan);
        Console.WriteLine("  beam head vs 2 enemies: " + head);
        Assert(head == "FLICK_FLACK", "T2.5 beam search plays FLICK_FLACK over STRIKE against 2 enemies (" + head + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    // ==================================================================
    // T3: PowerImpactRegistry + strategic HP-for-Power valuation
    // ==================================================================
    /// <summary>Every instantiating CardType.Power card id in sts2.dll (133 real + MOCK).</summary>
    static List<string> AllPowerIds()
    {
        var ids = new List<string>();
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        foreach (Type t in types)
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!typeof(CardModel).IsAssignableFrom(t)) continue;
            string low = t.Name.ToLowerInvariant();
            if (low.StartsWith("deprecated")) continue;
            CardModel c;
            try { c = (CardModel)Activator.CreateInstance(t, true); }
            catch { continue; }
            if (c == null || c.Id == null) continue;
            if (c.Type == CardType.Power) ids.Add(c.Id.Entry);
        }
        return ids;
    }

    static void T3_01_RegistryCoversAllPowers()
    {
        var ids = AllPowerIds();
        Console.WriteLine("  CardType.Power cards in sts2.dll = " + ids.Count);
        Assert(ids.Count == 134, "T3.1 sts2.dll instantiates 134 Power cards (133 real + MOCK_POWER_CARD), got " + ids.Count);
        var missing = PowerImpactRegistry.FindUnclassified(ids);
        Assert(missing.Count == 0, "T3.1 every Power card is registered, unclassified=" + missing.Count
            + (missing.Count > 0 ? " (" + string.Join(",", missing.ToArray()) + ")" : ""));
        Assert(PowerImpactRegistry.Get("SERPENT_FORM").Tier == PowerImpactTier.S, "T3.1 SERPENT_FORM is Tier S");
        Assert(PowerImpactRegistry.Get("ECHO_FORM").Tier == PowerImpactTier.S, "T3.1 ECHO_FORM is Tier S");
        Assert(PowerImpactRegistry.Get("DEMON_FORM").Tier == PowerImpactTier.S, "T3.1 DEMON_FORM is Tier S");
    }

    /// <summary>Builds the "tank the hit for SERPENT_FORM" node and the "full block" node.</summary>
    static double[] PowerVsBlock(Player p, CombatState cs, CardModel power, params CardModel[] blocks)
    {
        var rootSim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        var simPower = Advance(cs, p, power, null, rootSim);
        var nodePower = new NativeTacticalRlEngine.BeamNode
        {
            Energy = 3 - 3,
            Sim = simPower,
            Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = power } },
            TotalScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, power, null, rootSim)
        };
        double termPower = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodePower);

        var simBlock = rootSim.Clone();
        var stepsBlock = new List<NativePlannedAction>();
        double blockScore = 0.0;
        foreach (var b in blocks)
        {
            blockScore += LearnedValueStore.ScoreCombatCardPlay(cs, p, b, null, simBlock);
            simBlock = Advance(cs, p, b, null, simBlock);
            stepsBlock.Add(new NativePlannedAction { CardModel = b });
        }
        var nodeBlock = new NativeTacticalRlEngine.BeamNode
        {
            Energy = 0,
            Sim = simBlock,
            Steps = stepsBlock,
            TotalScore = blockScore
        };
        double termBlock = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeBlock);
        return new double[] { termPower, termBlock };
    }

    static void T3_02_HealthyTanksForSerpentForm()
    {
        var power = RealCard("SerpentForm");
        var hand = new List<CardModel> { power, RealCard("DefendSilent"), RealCard("DefendSilent"), RealCard("DefendSilent") };
        CombatState cs;
        Player p = MakeCombatPlayer(2, 65, 70, 0, hand);
        Creature boss = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetAttackIntent(boss, 12);
        cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });
        double[] r = PowerVsBlock(p, cs, power, hand[1], hand[2], hand[3]);
        Console.WriteLine("  SERPENT_FORM terminal=" + r[0].ToString("F1") + " full-block terminal=" + r[1].ToString("F1"));
        AssertGt(r[0], r[1], "T3.2 healthy 65/70 vs 220HP boss: tanking 12 HP for SERPENT_FORM BEATS full blocking");
    }

    static void T3_03_HealthyTanksForEchoAndDemon()
    {
        string[] powers = new string[] { "EchoForm", "DemonForm" };
        foreach (string pn in powers)
        {
            var power = RealCard(pn);
            var hand = new List<CardModel> { power, RealCard("DefendSilent"), RealCard("DefendSilent"), RealCard("DefendSilent") };
            CombatState cs;
            Player p = MakeCombatPlayer(2, 65, 70, 0, hand);
            Creature boss = MakeCreature(220, 220, 0, CombatSide.Enemy);
            SetAttackIntent(boss, 12);
            cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });
            double[] r = PowerVsBlock(p, cs, power, hand[1], hand[2], hand[3]);
            Console.WriteLine("  " + pn + " terminal=" + r[0].ToString("F1") + " block=" + r[1].ToString("F1"));
            AssertGt(r[0], r[1], "T3.3 tanking for " + pn + " beats full blocking at healthy HP");
        }
    }

    static void T3_04_AfterimageTradesSmallHp()
    {
        var power = RealCard("Afterimage");
        var hand = new List<CardModel> { power, RealCard("DefendSilent"), RealCard("DefendSilent") };
        CombatState cs;
        Player p = MakeCombatPlayer(2, 65, 70, 0, hand);
        Creature boss = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetAttackIntent(boss, 10);
        cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });
        var rootSim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        var simPower = Advance(cs, p, power, null, rootSim);
        var nodePower = new NativeTacticalRlEngine.BeamNode
        {
            Energy = 2,
            Sim = simPower,
            Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = power } },
            TotalScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, power, null, rootSim)
        };
        double termPower = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodePower);
        var simBlock = rootSim.Clone();
        var steps = new List<NativePlannedAction>();
        double bs = 0.0;
        for (int i = 1; i <= 2; i++)
        {
            bs += LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[i], null, simBlock);
            simBlock = Advance(cs, p, hand[i], null, simBlock);
            steps.Add(new NativePlannedAction { CardModel = hand[i] });
        }
        var nodeBlock = new NativeTacticalRlEngine.BeamNode { Energy = 1, Sim = simBlock, Steps = steps, TotalScore = bs };
        double termBlock = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeBlock);
        Console.WriteLine("  AFTERIMAGE terminal=" + termPower.ToString("F1") + " 2xDefend=" + termBlock.ToString("F1"));
        AssertGt(termPower, termBlock, "T3.4 AFTERIMAGE (1 cost) is worth trading 5 HP for");
    }

    static void T3_05_LethalGuardBlocks()
    {
        string[] powers = new string[] { "SerpentForm", "EchoForm" };
        foreach (string pn in powers)
        {
            var power = RealCard(pn);
            var hand = new List<CardModel> { power, RealCard("DefendSilent"), RealCard("DefendSilent"), RealCard("DefendSilent") };
            CombatState cs;
            Player p = MakeCombatPlayer(2, 11, 70, 0, hand);       // 12 incoming is LETHAL
            Creature boss = MakeCreature(220, 220, 0, CombatSide.Enemy);
            SetAttackIntent(boss, 12);
            cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });
            double[] r = PowerVsBlock(p, cs, power, hand[1], hand[2], hand[3]);
            Console.WriteLine("  " + pn + " at 11/70: power=" + r[0].ToString("F1") + " block=" + r[1].ToString("F1"));
            AssertGt(r[1], r[0], "T3.5 at 11 HP facing 12 lethal, BLOCKING strictly beats dying for " + pn);
        }
    }

    static void T3_06_ShortFightGuard()
    {
        string[] powers = new string[] { "DemonForm", "SerpentForm" };
        foreach (string pn in powers)
        {
            var power = RealCard(pn);
            var hand = new List<CardModel> { power, RealCard("StrikeSilent"), RealCard("DefendSilent") };
            CombatState cs;
            Player p = MakeCombatPlayer(2, 65, 70, 0, hand);
            Creature mob = MakeCreature(6, 6, 0, CombatSide.Enemy);
            SetAttackIntent(mob, 12);
            cs = MakeCombatState(new List<Player> { p }, new List<Creature> { mob });
            var rootSim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
            var simPower = Advance(cs, p, power, null, rootSim);
            var nodePower = new NativeTacticalRlEngine.BeamNode
            {
                Energy = 0,
                Sim = simPower,
                Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = power } },
                TotalScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, power, null, rootSim)
            };
            double termPower = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodePower);
            // Kill line: Strike the 10 HP mob.
            var simKill = Advance(cs, p, hand[1], mob, rootSim);
            var nodeKill = new NativeTacticalRlEngine.BeamNode
            {
                Energy = 2,
                Sim = simKill,
                Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = hand[1], TargetCreature = mob } },
                TotalScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, hand[1], mob, rootSim)
            };
            double termKill = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, 3, nodeKill);
            Console.WriteLine("  short fight " + pn + " power=" + termPower.ToString("F1") + " kill=" + termKill.ToString("F1"));
            AssertGt(termKill, termPower, "T3.6 vs a 6 HP mob (1-turn fight), killing strictly beats tanking 12 HP for " + pn);
        }
    }

    static void T3_07_SustainRelief()
    {
        var power = RealCard("SerpentForm");
        var hand = new List<CardModel> { power, RealCard("DefendSilent") };
        CombatState csPlain;
        Player pPlain = MakeCombatPlayer(2, 65, 70, 0, hand);
        Creature b1 = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetAttackIntent(b1, 12);
        csPlain = MakeCombatState(new List<Player> { pPlain }, new List<Creature> { b1 });
        var hand2 = new List<CardModel> { RealCard("SerpentForm"), RealCard("DefendSilent") };
        CombatState csSustain;
        Player pSustain = MakeCombatPlayer(2, 65, 70, 0, hand2, "BurningBlood");
        Creature b2 = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetAttackIntent(b2, 12);
        csSustain = MakeCombatState(new List<Player> { pSustain }, new List<Creature> { b2 });

        var simA = Advance(csPlain, pPlain, hand[0], null, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        var nodeA = new NativeTacticalRlEngine.BeamNode { Energy = 0, Sim = simA, Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = hand[0] } } };
        double termA = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csPlain, pPlain, 3, nodeA);
        var simB = Advance(csSustain, pSustain, hand2[0], null, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 });
        var nodeB = new NativeTacticalRlEngine.BeamNode { Energy = 0, Sim = simB, Steps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = hand2[0] } } };
        double termB = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csSustain, pSustain, 3, nodeB);
        Console.WriteLine("  sustain: plain=" + termA.ToString("F1") + " BurningBlood=" + termB.ToString("F1"));
        AssertGt(termB, termA + 5.0, "T3.7 guaranteed sustain (BURNING_BLOOD) makes the same Power trade strictly cheaper");
    }

    static void T3_08_BeamPlaysSerpentForm()
    {
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        NativeTacticalRlEngine.ResetForNewBattle();
        var power = RealCard("SerpentForm");
        var hand = new List<CardModel> { power, RealCard("DefendSilent"), RealCard("DefendSilent"), RealCard("DefendSilent") };
        CombatState cs;
        Player p = MakeCombatPlayer(2, 65, 70, 0, hand);
        Creature boss = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetAttackIntent(boss, 12);
        cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });
        var plan = Plan(cs, p);
        string head = PlanHead(plan);
        Console.WriteLine("  beam head (healthy boss): " + head);
        Assert(head == "SERPENT_FORM", "T3.8 beam search opens with SERPENT_FORM instead of 3x Defend (" + head + ")");
        NativeTacticalRlEngine.TestPlayableOverride = null;
    }

    // ==================================================================
    // T1 (cont.): Shiv bookkeeping, delayed Block/Energy, exact AoE riders
    // ==================================================================
    static void T1_14_ShivCreationAndFanOfKnives()
    {
        var fan = RealCard("FanOfKnives");
        var dance = RealCard("BladeDance");
        var hand = new List<CardModel> { fan, dance, RealCard("DefendSilent") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, hand);
        var afterFan = Advance(cs, p, fan, null, Sim());
        Console.WriteLine("  FAN_OF_KNIVES SimShivsAreAoe=" + afterFan.SimShivsAreAoe);
        Assert(afterFan.SimShivsAreAoe, "T1.14 FAN_OF_KNIVES turns every later Shiv into an AoE hit");
        var afterDance = Advance(cs, p, dance, null, Sim());
        Console.WriteLine("  BLADE_DANCE SimShivsCreatedThisTurn=" + afterDance.SimShivsCreatedThisTurn);
        Assert(afterDance.SimShivsCreatedThisTurn >= 3,
            "T1.14 BLADE_DANCE books the Shivs it creates (got " + afterDance.SimShivsCreatedThisTurn + ")");
    }

    static void T1_15_BlurAndSidestep()
    {
        var blur = RealCard("Blur");
        var sidestep = RealCard("Sidestep");
        var hand = new List<CardModel> { blur, sidestep };
        CombatState cs;
        Player p = Setup(out cs, 200, 9, hand);
        var afterBlur = Advance(cs, p, blur, null, Sim());
        Assert(afterBlur.SimNextTurnBlock > 0,
            "T1.15 BLUR banks its Block into the next turn (got " + afterBlur.SimNextTurnBlock + ")");
        var afterStep = Advance(cs, p, sidestep, null, Sim());
        Console.WriteLine("  SIDESTEP SimNextTurnEnergy=" + afterStep.SimNextTurnEnergy);
        Assert(afterStep.SimNextTurnEnergy > 0,
            "T1.15 SIDESTEP banks next-turn Energy (got " + afterStep.SimNextTurnEnergy + ")");
    }

    static void T1_16_PiercingWailMirageAndEchoingSlash()
    {
        var wail = RealCard("PiercingWail");
        var mirage = RealCard("Mirage");
        var slash = RealCard("EchoingSlash");
        var hand = new List<CardModel> { wail, mirage, slash };
        CombatState cs;
        Player p = SetupMulti(out cs, new int[] { 200, 200 }, 10, hand);

        var afterWail = Advance(cs, p, wail, null, Sim());
        int wailDelta = afterWail.SimEnemyStrengthDelta.ContainsKey(cs.Enemies[0])
            ? afterWail.SimEnemyStrengthDelta[cs.Enemies[0]] : 0;
        Console.WriteLine("  PIERCING_WAIL enemy strength delta=" + wailDelta);
        Assert(wailDelta <= -6, "T1.16 PIERCING_WAIL books -6 Strength on every enemy (got " + wailDelta + ")");

        var poisonSim = Sim();
        poisonSim.SimPoisonAdded[cs.Enemies[0]] = 9;
        poisonSim.SimPoisonAdded[cs.Enemies[1]] = 5;
        var afterMirage = Advance(cs, p, mirage, null, poisonSim);
        Console.WriteLine("  MIRAGE SimActorBlock=" + afterMirage.SimActorBlock);
        Assert(afterMirage.SimActorBlock >= 14,
            "T1.16 MIRAGE converts TOTAL poison (9+5) into Block (got " + afterMirage.SimActorBlock + ")");

        SetFieldOrProp(cs.Enemies[0], "_currentHp", 1);
        var afterSlash = Advance(cs, p, slash, null, Sim());
        int extra = afterSlash.SimExtraDamage.ContainsKey(cs.Enemies[1]) ? afterSlash.SimExtraDamage[cs.Enemies[1]] : 0;
        Console.WriteLine("  ECHOING_SLASH repeat damage on the survivor=" + extra);
        Assert(extra > 0, "T1.16 ECHOING_SLASH repeats its hit for every enemy it kills (got " + extra + ")");
    }

    static void T1_17_FlechettesScalesWithHandSkills()
    {
        var fl = new List<CardModel> { RealCard("Flechettes"), RealCard("DefendSilent"), RealCard("Backflip"), RealCard("Anticipate") };
        CombatState cs;
        Player p = Setup(out cs, 200, 0, fl);
        double withThreeSkills = LearnedValueStore.EstimateCardEffectiveDamage(fl[0], p, cs.Enemies[0], 1, Sim(), 3);
        var thin = new List<CardModel> { fl[0], RealCard("StrikeSilent") };
        CombatState cs2;
        Player p2 = Setup(out cs2, 200, 0, thin);
        double withOneSkill = LearnedValueStore.EstimateCardEffectiveDamage(fl[0], p2, cs2.Enemies[0], 1, Sim(), 3);
        Console.WriteLine("  FLECHETTES dmg 3 skills=" + withThreeSkills.ToString("F1") + " 1 skill=" + withOneSkill.ToString("F1"));
        AssertGt(withThreeSkills, withOneSkill + 4.0,
            "T1.17 FLECHETTES damage scales with Skills still in hand (play it before spending them)");
    }

    static void T1_18_WellLaidPlansTier()
    {
        PowerImpactEntry wlp = PowerImpactRegistry.Get("WELL_LAID_PLANS");
        Assert(wlp != null, "T1.18 WELL_LAID_PLANS is registered in PowerImpactRegistry");
        if (wlp != null)
        {
            Console.WriteLine("  WELL_LAID_PLANS tier=" + wlp.Tier + " perTurn=" + wlp.BasePerTurnValue.ToString("F1"));
            Assert(wlp.Tier == PowerImpactTier.S, "T1.18 WELL_LAID_PLANS is Tier S (hand retention is not a minor Power)");
            Assert(wlp.BasePerTurnValue >= 50.0, "T1.18 WELL_LAID_PLANS per-turn value is top-of-scale (" + wlp.BasePerTurnValue.ToString("F1") + ")");
        }
        int unclassified = PowerImpactRegistry.FindUnclassified(AllPowerIds()).Count;
        Assert(unclassified == 0, "T1.18 every CardType.Power card is still classified (unclassified=" + unclassified + ")");
    }

    // ==================================================================
    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.172 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");
        NativeTacticalRlEngine.ResetForNewBattle();

        T1_01_SilentPoolFullyClassified();
        T1_02_SerpentFormPlaysBlockSkills();
        T1_03_SerpentFormReactionValue();
        T1_04_StrangleReaction();
        T1_05_StrangleOrdering();
        T1_06_PinpointCostDrop();
        T1_07_PounceGrantsFreeSkill();
        T1_08_PreciseCutLast();
        T1_09_AnticipateBeforeBlock();
        T1_10_ExposeBeforeAttacks();
        T1_11_TheHuntFatalBonus();
        T1_12_PanacheAndGravity();
        T1_13_AfterimageAndJuggernaut();
        T1_14_ShivCreationAndFanOfKnives();
        T1_15_BlurAndSidestep();
        T1_16_PiercingWailMirageAndEchoingSlash();
        T1_17_FlechettesScalesWithHandSkills();
        T1_18_WellLaidPlansTier();

        T2_01_FlickFlackBeatsStrikeOneEnemy();
        T2_02_FlickFlackBeatsStrikeVulnerable();
        T2_03_FlickFlackTwoEnemies();
        T2_04_DiscardEngineSuppression();
        T2_05_BeamPrefersAoE();

        T3_01_RegistryCoversAllPowers();
        T3_02_HealthyTanksForSerpentForm();
        T3_03_HealthyTanksForEchoAndDemon();
        T3_04_AfterimageTradesSmallHp();
        T3_05_LethalGuardBlocks();
        T3_06_ShortFightGuard();
        T3_07_SustainRelief();
        T3_08_BeamPlaysSerpentForm();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.172 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }
}
