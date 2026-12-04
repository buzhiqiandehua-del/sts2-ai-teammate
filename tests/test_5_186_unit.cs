using System;
using System.Collections;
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
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

// ============================================================================
// Directive #5.186 acceptance suite.
//   T1 - ALCHEMIZE (and the other PermanentGain cards) must be a real play on a
//        NON-lethal turn whenever a potion slot is empty; still suppressed on a
//        full belt and still yields to Block when the turn is lethal.
//   T2 - RestSite Heal-vs-Smith recalibration (stop over-sleeping at 35-45 HP).
// ============================================================================
public static class Test5186Unit
{
    static int Passed = 0;
    static int Failed = 0;
    const string Repo = @"F:\dev\AiTeammate";

    static readonly MethodInfo _expand = typeof(NativeTacticalRlEngine).GetMethod(
        "ExpandCandidates", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\dev\AiTeammate\scratch\bin",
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
        RunTests();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }

    // ---------------------------------------------------------------- helpers
    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { try { if (f.FieldType.IsInstanceOfType(val) || val == null) f.SetValue(obj, val); } catch { } return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { try { p.SetValue(obj, val, null); } catch { } return; }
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

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        var fAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fAlive != null) fAlive.SetValue(c, hp > 0);
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        var powers = new List<PowerModel>();
        SetFieldOrProp(c, "<Powers>k__BackingField", powers);
        SetFieldOrProp(c, "_powers", powers);
        return c;
    }

    static void SetAttackIntent(Creature enemy, int dmg, int repeats)
    {
        MonsterModel monster = enemy.Monster;
        if (monster == null)
        {
            Type[] all;
            try { all = typeof(MonsterModel).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { all = ex.Types.Where(x => x != null).ToArray(); }
            Type mType = all.FirstOrDefault(t => t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t));
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(mType);
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        AbstractIntent intent = repeats > 1
            ? (AbstractIntent)new MultiAttackIntent(dmg, repeats)
            : (AbstractIntent)new SingleAttackIntent(dmg);
        var intents = new List<AbstractIntent> { intent };
        var moveState = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(moveState, "<Intents>k__BackingField", intents);
        SetFieldOrProp(monster, "<NextMove>k__BackingField", moveState);
    }

    static CardModel MakeCard(string typeName, string id, CardType cardType, int cost)
    {
        Type t = TypeByName(typeof(CardModel), typeName);
        // Prefer the REAL card instance (real block/damage/keywords); the manual path is only a
        // fallback for models whose ctor cannot run in a standalone process.
        try
        {
            CardModel real = (CardModel)Activator.CreateInstance(t, true);
            if (real != null && real.Id != null && real.Id.Entry != null && real.Id.Entry.Length > 0) return real;
        }
        catch { }
        var card = (CardModel)FormatterServices.GetUninitializedObject(t);
        SetModelId(card, id);
        SetCardType(card, cardType);
        SetCardEnergyCost(card, cost);
        return card;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int energy, List<CardModel> hand)
    {
        var c = MakeCreature(hp, maxHp, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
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
        SetFieldOrProp(p, "_relics", new List<RelicModel>());
        SetFieldOrProp(p, "<Relics>k__BackingField", new List<RelicModel>());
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

    /// <summary>filled[i] == true -> slot i holds a potion, false -> empty slot.</summary>
    static void SetPotionSlots(Player p, params bool[] filled)
    {
        Type elem = typeof(PotionModel);
        PropertyInfo prop = typeof(Player).GetProperty("PotionSlots", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (prop != null && prop.PropertyType.IsGenericType && prop.PropertyType.GetGenericArguments().Length == 1)
            elem = prop.PropertyType.GetGenericArguments()[0];
        Type impl = elem;
        if (elem.IsAbstract || elem.IsInterface)
        {
            Type[] all;
            try { all = elem.Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { all = ex.Types.Where(x => x != null).ToArray(); }
            impl = all.FirstOrDefault(t => t.IsClass && !t.IsAbstract && elem.IsAssignableFrom(t)) ?? elem;
        }
        IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elem));
        for (int i = 0; i < filled.Length; i++)
            list.Add(filled[i] ? FormatterServices.GetUninitializedObject(impl) : null);
        SetFieldOrProp(p, "<PotionSlots>k__BackingField", list);
        SetFieldOrProp(p, "_potionSlots", list);
    }

    static LearnedValueStore.SimCombatOverlay Sim(int energy)
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = energy;
        return sim;
    }

    static double Score(CombatState cs, Player p, CardModel c, Creature tgt, LearnedValueStore.SimCombatOverlay sim)
    {
        return LearnedValueStore.ScoreCombatCardPlay(cs, p, c, tgt, sim);
    }

    // ================================================================== tests
    static void RunTests()
    {
        Console.WriteLine("========== 5.186 Task 1: ALCHEMIZE non-lethal turn play priority ==========");

        // ---- 1.1 pure policy helper: tiers, full belt, lethal ------------------
        CardModel alchProbe = MakeCard("Alchemize", "ALCHEMIZE", CardType.Skill, 1);
        Assert(MetaScalingCardPolicy.CountEmptyPotionSlots(null) == 0,
            "T1.1 CountEmptyPotionSlots(null) == 0 (fails safe)");
        double alchSafe = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 0, false, 1);
        double alchLight = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 8, false, 1);
        double alchMod = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 12, false, 1);
        double alchHeavy = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 15, false, 1);
        double alchFatal = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 30, true, 1);
        double alchNoSlot = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(alchProbe, null, 0, false, 0);
        Console.WriteLine(string.Format("  alchemize turn-play: safe={0:F1} light={1:F1} moderate={2:F1} heavy={3:F1} fatal={4:F1} noSlot={5:F1}",
            alchSafe, alchLight, alchMod, alchHeavy, alchFatal, alchNoSlot));
        Assert(alchSafe >= 70.0, "T1.2 ALCHEMIZE with an empty slot on a safe turn scores >= +70 (got " + alchSafe.ToString("F1") + ")");
        Assert(alchLight >= 55.0 && alchLight < alchSafe, "T1.3 chip damage keeps a strong (+58) but smaller ALCHEMIZE score");
        Assert(alchMod > 0.0 && alchMod < alchLight, "T1.4 moderate pressure still positive (+22 band)");
        Assert(alchHeavy == 0.0, "T1.5 unblocked >= 14 disables the scaling play (survive first)");
        Assert(alchFatal == 0.0, "T1.6 lethal incoming disables the scaling play");
        Assert(alchNoSlot == 0.0, "T1.7 full potion belt gives ALCHEMIZE no play value");
        var alchInfo = MetaScalingCardPolicy.Classify(alchProbe, null, null, null);
        Assert(alchInfo.Kind == MetaScalingCardKind.PermanentGain && alchInfo.NeedsEmptyPotionSlot,
            "T1.8 ALCHEMIZE classified as PermanentGain + NeedsEmptyPotionSlot");

        // ---- 1.9 the other PermanentGain cards get non-lethal play value too --
        string[] gainCards = { "GeneticAlgorithm", "Royalties", "ForbiddenGrimoire", "MadScience" };
        string[] gainIds = { "GENETIC_ALGORITHM", "ROYALTIES", "FORBIDDEN_GRIMOIRE", "MAD_SCIENCE" };
        for (int i = 0; i < gainCards.Length; i++)
        {
            CardModel g = MakeCard(gainCards[i], gainIds[i], CardType.Skill, 1);
            double gv = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(g, null, 0, false, 0);
            double gvHeavy = MetaScalingCardPolicy.ScorePermanentGainTurnPlay(g, null, 16, false, 0);
            Console.WriteLine(string.Format("  {0}: safe={1:F1} heavy={2:F1}", gainIds[i], gv, gvHeavy));
            Assert(gv > 0.0, "T1.9 " + gainIds[i] + " gets positive non-lethal turn play value (got " + gv.ToString("F1") + ")");
            Assert(gvHeavy == 0.0, "T1.10 " + gainIds[i] + " stands down under heavy pressure");
        }

        // ---- 1.11 end-to-end card scores: ALCHEMIZE vs Strike/Defend ----------
        CardModel alchemize = MakeCard("Alchemize", "ALCHEMIZE", CardType.Skill, 1);
        CardModel strike = MakeCard("StrikeSilent", "STRIKE_SILENT", CardType.Attack, 1);
        CardModel defend = MakeCard("DefendSilent", "DEFEND_SILENT", CardType.Skill, 1);

        Creature idle = MakeCreature(60, 60, 0, CombatSide.Enemy);   // no attack intent: safe turn
        Player safeP = MakePlayer(1UL, 60, 75, 3, new List<CardModel> { alchemize, strike, defend });
        SetPotionSlots(safeP, false, true, true);                    // slot 0 empty
        CombatState safeCs = MakeCombatState(new List<Player> { safeP }, new List<Creature> { idle });
        var safeSim = Sim(3);

        Assert(MetaScalingCardPolicy.CountEmptyPotionSlots(safeP) == 1,
            "T1.11 empty potion slot detected on the live Player.PotionSlots list");
        double scAlch = Score(safeCs, safeP, alchemize, idle, safeSim);
        double scStrike = Score(safeCs, safeP, strike, idle, safeSim);
        double scDefend = Score(safeCs, safeP, defend, idle, safeSim);
        Console.WriteLine(string.Format("  turn-1 scores: ALCHEMIZE={0:F1} STRIKE={1:F1} DEFEND={2:F1}", scAlch, scStrike, scDefend));
        AssertGt(scAlch, scStrike, "T1.12 ALCHEMIZE beats STRIKE on a safe non-lethal turn");
        AssertGt(scAlch, scDefend, "T1.13 ALCHEMIZE beats DEFEND on a safe non-lethal turn");
        Assert(scAlch >= 40.0, "T1.14 ALCHEMIZE score is decisively positive (got " + scAlch.ToString("F1") + ")");

        // ---- 1.15 beam candidate ordering picks ALCHEMIZE ---------------------
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        if (_expand != null)
        {
            var cands = (List<NativePlannedAction>)_expand.Invoke(null, new object[]
            {
                safeCs, safeP, safeSim, new HashSet<CardModel>(), new HashSet<int>(), 0
            });
            Assert(cands != null && cands.Count > 0, "T1.15 beam candidate expansion returns candidates");
            string bestId = "";
            double bestSc = double.MinValue;
            int alchCands = 0;
            if (cands != null)
            {
                foreach (var c in cands)
                {
                    if (c == null || c.CardModel == null) continue;
                    string id = c.CardModel.Id != null ? c.CardModel.Id.Entry : "";
                    if (id == "ALCHEMIZE") alchCands++;
                    double s = Score(safeCs, safeP, c.CardModel, c.TargetCreature, safeSim);
                    if (s > bestSc) { bestSc = s; bestId = id; }
                }
            }
            Console.WriteLine("  beam best candidate = " + bestId + " (" + bestSc.ToString("F1") + "), alchemize branches=" + alchCands);
            Assert(alchCands >= 1, "T1.16 ALCHEMIZE is a live beam branch (not filtered out)");
            Assert(bestId == "ALCHEMIZE", "T1.17 beam scores ALCHEMIZE highest on Turn 1 (picked=" + bestId + ")");
        }
        else
        {
            Assert(false, "T1.15 ExpandCandidates not found via reflection");
        }

        // ---- 1.18 full belt -> suppressed -------------------------------------
        Player fullP = MakePlayer(2UL, 60, 75, 3, new List<CardModel> { alchemize, strike });
        SetPotionSlots(fullP, true, true, true);
        CombatState fullCs = MakeCombatState(new List<Player> { fullP }, new List<Creature> { MakeCreature(60, 60, 0, CombatSide.Enemy) });
        double scFull = Score(fullCs, fullP, alchemize, null, Sim(3));
        Console.WriteLine("  full belt ALCHEMIZE score = " + scFull.ToString("F1"));
        Assert(scFull <= -40.0, "T1.18 full belt + no Exhaust synergy keeps the -45 suppression (got " + scFull.ToString("F1") + ")");

        // ---- 1.19 lethal turn -> Block first ----------------------------------
        Creature hitter = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetAttackIntent(hitter, 30, 1);
        Player dyingP = MakePlayer(3UL, 28, 75, 3, new List<CardModel> { alchemize, defend });
        SetPotionSlots(dyingP, false, true, true);
        CombatState dyingCs = MakeCombatState(new List<Player> { dyingP }, new List<Creature> { hitter });
        double scAlchLethal = Score(dyingCs, dyingP, alchemize, hitter, Sim(3));
        double scDefendLethal = Score(dyingCs, dyingP, defend, hitter, Sim(3));
        double defendBlock = LearnedValueStore.EstimateCardEffectiveBlock(defend, dyingP, null);
        Console.WriteLine(string.Format("  lethal turn: ALCHEMIZE={0:F1} DEFEND={1:F1} defendBlock={2:F1}",
            scAlchLethal, scDefendLethal, defendBlock));
        Assert(defendBlock >= 5.0, "T1.19 the Defend used here is a real 5-Block card (got " + defendBlock.ToString("F1") + ")");
        Assert(scAlchLethal <= 0.0, "T1.20 ALCHEMIZE is never a positive play while the hit is lethal");
        Assert(scAlch - scAlchLethal >= 90.0,
            "T1.21 the lethal hit drops ALCHEMIZE by >= 90 points (safe=" + scAlch.ToString("F1") + " lethal=" + scAlchLethal.ToString("F1") + ")");

        // ---- 1.22 the suppression is threat-calibrated, not blanket ------------
        Creature chipped = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetAttackIntent(chipped, 8, 1);
        Player chippedP = MakePlayer(5UL, 55, 75, 3, new List<CardModel> { alchemize, defend });
        SetPotionSlots(chippedP, false, true, true);
        CombatState chippedCs = MakeCombatState(new List<Player> { chippedP }, new List<Creature> { chipped });
        double scChipped = Score(chippedCs, chippedP, alchemize, chipped, Sim(3));
        Console.WriteLine("  8 incoming ALCHEMIZE score = " + scChipped.ToString("F1"));
        AssertGt(scChipped, 0.0, "T1.22 8 incoming chip damage still allows the +58 ALCHEMIZE play");

        Creature heavy = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetAttackIntent(heavy, 16, 1);
        Player heavyP = MakePlayer(6UL, 55, 75, 3, new List<CardModel> { alchemize, defend });
        SetPotionSlots(heavyP, false, true, true);
        CombatState heavyCs = MakeCombatState(new List<Player> { heavyP }, new List<Creature> { heavy });
        double scHeavy = Score(heavyCs, heavyP, alchemize, heavy, Sim(3));
        Console.WriteLine("  16 incoming ALCHEMIZE score = " + scHeavy.ToString("F1"));
        Assert(scHeavy < 0.0, "T1.23 >= 14 unblocked damage suppresses ALCHEMIZE (survive first, got " + scHeavy.ToString("F1") + ")");

        // ---- 1.21 GENETIC_ALGORITHM is a real play on a free turn -------------
        CardModel genetic = MakeCard("GeneticAlgorithm", "GENETIC_ALGORITHM", CardType.Skill, 1);
        Player genP = MakePlayer(4UL, 60, 75, 3, new List<CardModel> { genetic });
        SetPotionSlots(genP, true, true, true);
        CombatState genCs = MakeCombatState(new List<Player> { genP }, new List<Creature> { MakeCreature(60, 60, 0, CombatSide.Enemy) });
        double scGenetic = Score(genCs, genP, genetic, null, Sim(3));
        Assert(scGenetic > 0.0, "T1.21 GENETIC_ALGORITHM scores positive on a safe non-lethal turn (got " + scGenetic.ToString("F1") + ")");

        Console.WriteLine("\n========== 5.186 Task 2: RestSite Heal vs Smith recalibration ==========");
        stringQuestSourceChecks();
        double healAt46 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.46, 0.80, 3, 10.0);
        // The score carries the learned EMA rider, which #5.186 clamps to +-3 for heal/smith.
        // Live runs keep refreshing learned_values.json, so the structural bound must be asserted
        // on the rider-free value; the absolute number would drift by up to 3 points batch to batch.
        double healRiderAt46 = Math.Min(3.0, Math.Max(-3.0, LearnedValueStore.GetRestOptionBonus(0.46, "heal")));
        double healBaseAt46 = healAt46 - healRiderAt46;
        Assert(healBaseAt46 < 68.0, "T2.1 Heal stays below 68 once HP is above 45% (base=" + healBaseAt46.ToString("F1")
            + " rider=" + healRiderAt46.ToString("F1") + " total=" + healAt46.ToString("F1") + ")");
        Assert(healAt46 < 71.0, "T2.1b Heal total stays within the +-3 learned rider of the structural bound (got "
            + healAt46.ToString("F1") + ")");

        // 45% (36/80) + strong upgrade (25) -> smith
        double smith45 = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.45, 0.80, 5, 25.0);
        double heal45 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.45, 0.80, 5, 25.0);
        Console.WriteLine(string.Format("  36/80 strong upgrade: smith={0:F1} heal={1:F1}", smith45, heal45));
        AssertGt(smith45, heal45, "T2.2 at 45% HP with a strong (25) upgrade SMITH wins");

        // 55% (44/80) normal upgrade (15) -> smith
        double smith55 = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.55, 0.80, 5, 15.0);
        double heal55 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.55, 0.80, 5, 15.0);
        Console.WriteLine(string.Format("  44/80 normal upgrade: smith={0:F1} heal={1:F1}", smith55, heal55));
        AssertGt(smith55, heal55, "T2.3 at 55% HP with a normal (15) upgrade SMITH wins");

        // 28% (22/80) -> heal, decisively
        double smith28 = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 22.0 / 80.0, 0.80, 5, 25.0);
        double heal28 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 22.0 / 80.0, 0.80, 5, 25.0);
        Console.WriteLine(string.Format("  22/80 emergency: smith={0:F1} heal={1:F1}", smith28, heal28));
        AssertGt(heal28, smith28, "T2.4 at 28% HP HEAL beats SMITH (emergency survival intact)");
        Assert(heal28 >= 125.0, "T2.5 emergency Heal scores >= 125 (got " + heal28.ToString("F1") + ")");

        // 0.34 -> a real transformation upgrade still wins, but a mediocre one does not
        double heal34 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.34, 0.80, 5, 22.0);
        double smith34Hi = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.34, 0.80, 5, 22.0);
        double smith34Lo = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.34, 0.80, 5, 8.0);
        Console.WriteLine(string.Format("  0.34: heal={0:F1} smith(S-tier 22)={1:F1} smith(mediocre 8)={2:F1}", heal34, smith34Hi, smith34Lo));
        AssertGt(smith34Hi, heal34, "T2.6 at 34% HP an S-tier upgrade still beats Heal");
        AssertGt(heal34, smith34Lo, "T2.7 at 34% HP a mediocre Strike/Defend upgrade yields to Heal");

        // 0.44 -> mediocre smith still wins (band 0.38..0.45)
        double heal44 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.44, 0.80, 5, 8.0);
        double smith44Lo = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.44, 0.80, 5, 8.0);
        Console.WriteLine(string.Format("  0.44 mediocre: heal={0:F1} smith={1:F1}", heal44, smith44Lo));
        AssertGt(smith44Lo, heal44, "T2.8 at 44% HP even a mediocre upgrade beats Heal");

        // Before boss: 40% (32/80) with a normal upgrade -> heal
        double smithBoss40 = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.40, 0.80, 5, 15.0, true, 32);
        double healBoss40 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.40, 0.80, 5, 15.0, true, 32);
        Console.WriteLine(string.Format("  pre-boss 32/80: smith={0:F1} heal={1:F1}", smithBoss40, healBoss40));
        AssertGt(healBoss40, smithBoss40, "T2.9 right before the boss, Heal beats an ordinary Smith at 40% HP");

        // Before boss: 35% -> heal beats even the S-tier smith
        double healBoss35 = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.35, 0.80, 5, 30.0, true, 28);
        double smithBoss35 = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", null, null, null, 0.35, 0.80, 5, 30.0, true, 28);
        Console.WriteLine(string.Format("  pre-boss 0.35 S-tier: smith={0:F1} heal={1:F1}", smithBoss35, healBoss35));
        AssertGt(healBoss35, smithBoss35, "T2.10 right before the boss at 35% HP Heal beats even an S-tier Smith");

        // Absolute-HP emergency: 22/100 (ratio 0.22) already covered, 22/80 covered by ratio;
        // verify the explicit HP parameter alone can trigger the emergency band.
        double healByHp = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", null, null, null, 0.20, 0.80, 5, 30.0, false, 22);
        Assert(healByHp >= 125.0, "T2.11 absolute HP <= 22 triggers the emergency Heal band (got " + healByHp.ToString("F1") + ")");

        // Boss detection fails closed.
        Assert(!RestSiteDecisionEvaluator.IsBossAhead(null), "T2.12 IsBossAhead(null) fails closed (false)");

        // Team rest-heal bias matches the new campfire evaluator.
        bool preferLow = LocalDuoHost.ShouldPreferTeamRestHeal(0.90, 0.35);
        bool preferMid = LocalDuoHost.ShouldPreferTeamRestHeal(0.90, 0.45);
        bool preferOk = LocalDuoHost.ShouldPreferTeamRestHeal(0.85, 0.72);
        bool preferMin = LocalDuoHost.ShouldPreferTeamRestHeal(0.40, 0.85);
        Console.WriteLine(string.Format("  ShouldPreferTeamRestHeal: p2=0.35 -> {0}, p2=0.45 -> {1}, healthy -> {2}, min=0.40 -> {3}",
            preferLow, preferMid, preferOk, preferMin));
        Assert(preferLow && !preferMid && !preferOk && preferMin,
            "T2.13 ShouldPreferTeamRestHeal uses the tightened 0.42 / 0.38 gates");

        // Selection level: the picker actually returns smith at 45% HP with a strong upgrade.
        var candsP = new List<RestSiteOptionCandidate>
        {
            new RestSiteOptionCandidate(0, "heal", true),
            new RestSiteOptionCandidate(1, "smith", true)
        };
        string pick;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(candsP, null, null, null, 0.45, 0.80, 5, 25.0, out pick);
        Assert(idx == 1 && pick == "smith", "T2.14 SelectBestIndex returns SMITH at 45% HP with a 25-value upgrade (got " + pick + ")");
        int idxBoss = RestSiteDecisionEvaluator.SelectBestIndex(candsP, null, null, null, 0.42, 0.80, 5, 12.0, out pick, true, 34);
        Assert(idxBoss == 0 && pick == "heal", "T2.15 SelectBestIndex returns HEAL right before the boss at 42% HP (got " + pick + ")");
    }

    static void stringQuestSourceChecks()
    {
        string quest = File.ReadAllText(Path.Combine(Repo, "src/QuestSemantics.cs"));
        string mod = File.ReadAllText(Path.Combine(Repo, "src/AiTeammateMod.cs"));
        string trace = File.ReadAllText(Path.Combine(Repo, "src/BattleTraceRecorder.cs"));
        string meta = File.ReadAllText(Path.Combine(Repo, "src/MetaScalingCardPolicy.cs"));
        Assert(!quest.Contains("(1.0 - selfHpRatio) * 90.0"),
            "T2.16 legacy heal slope (1-hp)*90 + flat +45 is gone");
        Assert(!quest.Contains("if (selfHpRatio <= 0.45) s += 45.0"),
            "T2.17 legacy >45-point jump at 45% HP is gone");
        Assert(quest.Contains("(1.0 - selfHpRatio) * 60.0"),
            "T2.18 heal curve recalibrated to (1-hp)*60 + 34 base");
        Assert(mod.Contains("bool preferHeal = (hpRatio <= 0.42);"),
            "T2.19 P2 rest fallback gate tightened to 0.42");
        Assert(trace.Contains("MetaScalingCardPolicy.ScorePermanentGainTurnPlay"),
            "T1.24 BattleTraceRecorder wires the permanent-gain turn play policy");
        Assert(meta.Contains("AlchemizeSuppressWhenFull"),
            "T1.25 full-belt -45 suppression is a named constant");
    }
}
