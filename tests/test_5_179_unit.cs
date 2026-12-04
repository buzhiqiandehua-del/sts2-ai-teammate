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
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

// ============================================================================
// Directive #5.179 acceptance suite.
//   Task 1 - RandomEnemy reflect, unblocked gating removal, Thorns suicide veto,
//            registry override ordering, Last Stand mid-sequence death, retrieval.
//   Task 2 - 304/304 real PowerModel catalog + 14 monster-effect integrations.
// ============================================================================
public static class Test5179Unit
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

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }
    static void AssertEq(double a, double b, string name)
    {
        Assert(Math.Abs(a - b) < 0.001, string.Format("{0} (got={1:F3} want={2:F3})", name, a, b));
    }
    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }
    static void AssertLt(double a, double b, string name)
    {
        Assert(a < b, string.Format("{0} (left={1:F2} < right={2:F2})", name, a, b));
    }
    static string ReadFile(string p)
    {
        try { return File.ReadAllText(p); } catch { return ""; }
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

    static Player MakeCombatPlayer(ulong netId, int hp, int maxHp, int block, List<CardModel> hand)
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

    static LearnedValueStore.SimCombatOverlay Sim(int energy)
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = energy;
        return sim;
    }

    static LearnedValueStore.SimCombatOverlay Advance(CombatState cs, Player p, CardModel c,
        Creature target, LearnedValueStore.SimCombatOverlay sim)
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

    static double Terminal(CombatState cs, Player p, int startEnergy, LearnedValueStore.SimCombatOverlay sim,
        List<NativePlannedAction> steps)
    {
        var node = new NativeTacticalRlEngine.BeamNode();
        node.Sim = sim;
        node.Energy = sim != null ? sim.SimEnergy : 0;
        node.Steps = steps ?? new List<NativePlannedAction>();
        node.TotalScore = 0.0;
        return NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p, startEnergy, node);
    }

    static NativePlannedAction Step(CardModel c, Creature tgt)
    {
        return new NativePlannedAction
        {
            CardModel = c,
            TargetCreature = tgt,
            Action = new EngineAction { Kind = "play_card", Card = c.Id != null ? c.Id.Entry : "", Tgt = 0, Ord = 0 }
        };
    }

    // ------------------------------------------------------------------ boards

    /// <summary>#5.179 Task 1 regression board: N HP, B Block, enemy attacking for ATK, with THORNS.</summary>
    static CombatState ThornsBoard(int playerHp, int playerBlock, int enemyHp, int enemyAtk,
        int thorns, int repeats, List<CardModel> hand, out Player player, out Creature enemy)
    {
        enemy = MakeCreature(enemyHp, enemyHp, 0, CombatSide.Enemy);
        AddPower(enemy, "ThornsPower", thorns);
        SetAttackIntent(enemy, enemyAtk, repeats);
        player = MakeCombatPlayer(90, playerHp, playerHp, playerBlock, hand);
        return MakeCombatState(new List<Player> { player }, new List<Creature> { enemy });
    }

    static int RunTests()
    {
        Console.WriteLine("========== 5.179 random-target thorns + PowerModel 304/304 + monster effects ==========");
        string trsrc = ReadFile(@"F:\dev\AiTeammate\src\BattleTraceRecorder.cs");
        string p2src = ReadFile(@"F:\dev\AiTeammate\src\P2DecisionEngine.cs");

        // =====================================================================================
        // T1.1-T1.5  RandomEnemy expected reflect
        // =====================================================================================
        {
            Player p; Creature e;
            CombatState cs = ThornsBoard(60, 0, 200, 10, 5, 1, new List<CardModel>(), out p, out e);
            CardModel ricochet = RealCard("Ricochet");
            Assert(ricochet.TargetType == TargetType.RandomEnemy, "T1.0 RICOCHET really is TargetType.RandomEnemy");
            int hits = LearnedValueStore.GetCardHitCount(ricochet, p, null, 3);
            Assert(hits == 4, "T1.1 RICOCHET resolves 4 hits (sts2 HitCount=4), got " + hits);
            int carriers;
            int reflect = LearnedValueStore.EstimateTotalAttackReflectHp(ricochet, cs, null, hits, 3.0, null, out carriers);
            AssertEq(reflect, 20, "T1.2 4 x RICOCHET into one 5-Thorns SpinyToad = 4x5 = 20 reflect (was 0!)");
            Assert(carriers == 1, "T1.3 one reflect carrier counted, got " + carriers);
        }
        {
            // Two living bodies: 5 Thorns + 0 Thorns -> each hit picks uniformly, EV = ceil(20/2) = 10.
            Creature tank = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(tank, "ThornsPower", 5);
            Creature plain = MakeCreature(200, 200, 0, CombatSide.Enemy);
            Player p = MakeCombatPlayer(91, 60, 60, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { tank, plain });
            int carriers;
            int reflect = LearnedValueStore.EstimateTotalAttackReflectHp(RealCard("Ricochet"), cs, null, 4, 3.0, null, out carriers);
            AssertEq(reflect, 10, "T1.4 two-body RandomEnemy expected reflect = ceil(4x5/2) = 10");
            Assert(carriers == 1, "T1.5 only the thorned body counts as a carrier");
        }
        {
            // A body the sequence already killed must not keep paying Thorns.
            Creature tank = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(tank, "ThornsPower", 5);
            Creature dead = MakeCreature(10, 10, 0, CombatSide.Enemy);
            AddPower(dead, "ThornsPower", 5);
            Player p = MakeCombatPlayer(92, 60, 60, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { tank, dead });
            var sim = Sim(3);
            sim.SimExtraDamage[dead] = 50;
            int carriers;
            int reflect = LearnedValueStore.EstimateTotalAttackReflectHp(RealCard("Ricochet"), cs, null, 4, 3.0, sim, out carriers);
            AssertEq(reflect, 20, "T1.6 a corpse simulated dead stops contributing Thorns (only the survivor pays)");
        }
        {
            // AoE keeps its old per-body semantics.
            Creature a = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(a, "ThornsPower", 5);
            Creature b = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(b, "ThornsPower", 3);
            Player p = MakeCombatPlayer(93, 60, 60, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { a, b });
            CardModel aoe = RealCard("Whirlwind");
            int carriers;
            int reflect = LearnedValueStore.EstimateTotalAttackReflectHp(aoe, cs, null, 2, 5.0, null, out carriers);
            AssertEq(reflect, 16, "T1.7 AoE still eats every body's Thorns (2x5 + 2x3 = 16)");
        }

        // =====================================================================================
        // T1.8-T1.12  15 HP / 12 Block / 22 ATK / 5 Thorns / DINGY_DAGGER hard veto
        // =====================================================================================
        {
            CardModel dagger = RealCard("DingyDagger");
            List<CardModel> hand = new List<CardModel> { dagger };
            Player p; Creature e;
            CombatState cs = ThornsBoard(15, 12, 60, 22, 5, 1, hand, out p, out e);
            double daggerScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, dagger, e, Sim(3));
            AssertEq(daggerScore, -950.0, "T1.8 15HP/12Block vs 22ATK+5Thorns: DINGY_DAGGER is hard-vetoed (-950)");
            Assert(LearnedValueStore.EstimateThornsReflect(dagger, e, 1) == 5, "T1.9 single-hit reflect = 5");
        }
        {
            // Same board WITHOUT Thorns: the dagger must be a normal (positive) play.
            Creature e = MakeCreature(60, 60, 0, CombatSide.Enemy);
            SetAttackIntent(e, 22, 1);
            var dagger = RealCard("DingyDagger");
            Player p = MakeCombatPlayer(94, 15, 15, 12, new List<CardModel> { dagger });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            double clean = LearnedValueStore.ScoreCombatCardPlay(cs, p, dagger, e, Sim(3));
            Assert(clean > -900.0, "T1.10 without Thorns the same DINGY_DAGGER is not vetoed (score=" + clean.ToString("F1") + ")");
        }
        {
            // 15 HP / 0 Block / 5 Thorns / NO attack intent: the chip is 5 REAL HP for 7 damage.
            Creature e = MakeCreature(60, 60, 0, CombatSide.Enemy);
            AddPower(e, "ThornsPower", 5);
            var dagger = RealCard("DingyDagger");
            Player p = MakeCombatPlayer(95, 15, 15, 0, new List<CardModel> { dagger });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            double s = LearnedValueStore.ScoreCombatCardPlay(cs, p, dagger, e, Sim(3));
            Assert(s < -30.0, "T1.11 no attack intent + 0 Block, 5 Thorns still suppresses the naked chip (score=" + s.ToString("F1") + ")");
        }

        // =====================================================================================
        // T1.13-T1.16  unblockedDamage == 0 gate removed
        // =====================================================================================
        {
            // No attack intent at all, 0 Block, 4-hit 12-damage chip into 5 Thorns = 20 real HP.
            Creature e = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(e, "ThornsPower", 5);
            var ricochet = RealCard("Ricochet");
            Player p = MakeCombatPlayer(96, 60, 60, 0, new List<CardModel> { ricochet });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            double withThorns = LearnedValueStore.ScoreCombatCardPlay(cs, p, ricochet, null, Sim(3));

            Creature e2 = MakeCreature(200, 200, 0, CombatSide.Enemy);
            Player p2 = MakeCombatPlayer(97, 60, 60, 0, new List<CardModel> { RealCard("Ricochet") });
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { e2 });
            double clean = LearnedValueStore.ScoreCombatCardPlay(cs2, p2, RealCard("Ricochet"), null, Sim(3));
            AssertLt(withThorns, clean - 90.0, "T1.12 zero incoming + 0 Block: 4x chip into 5 Thorns is still suppressed");
            Assert(withThorns < 0.0, "T1.13 suppressed RICOCHET scores below End Turn");
        }
        Assert(!trsrc.Contains("&& !killEndsFight && !lethalAvailableThisTurn && unblockedDamage > 0)"),
            "T1.14 the `unblockedDamage > 0` gate is gone from the Thorns block");
        Assert(trsrc.Contains("TargetType.RandomEnemy") && trsrc.Contains("CollectLivingReflectTargets"),
            "T1.15 RandomEnemy expected-value branch wired into the reflect estimator");

        // =====================================================================================
        // T1.17-T1.18  registry override ordering
        // =====================================================================================
        {
            int idxSuppress = trsrc.IndexOf("thornsSuppressAmount > 0.0 && !unavoidablyDoomed179");
            int idxMeta = trsrc.IndexOf("MetaScalingCardPolicy.ScoreFatalCardPlay");
            int idxHive = trsrc.IndexOf("Act2HiveSemantics.ScorePlayAdjustment");
            int idxSpecial = trsrc.IndexOf("SpecialCardSemanticRegistry.ScorePlay");
            Assert(idxSuppress > idxMeta && idxSuppress > idxHive && idxSuppress > idxSpecial,
                "T1.16 Thorns suppression runs AFTER SpecialCard / Act2Hive / MetaScaling overrides");
        }

        // =====================================================================================
        // T1.19-T1.20  Last Stand: never die on the spikes before the rest of the hand
        // =====================================================================================
        {
            Creature e = MakeCreature(200, 200, 0, CombatSide.Enemy);
            AddPower(e, "ThornsPower", 5);
            SetAttackIntent(e, 1, 1);
            var ricochet = RealCard("Ricochet");
            var defend = RealCard("DefendSilent");
            Player p = MakeCombatPlayer(98, 1, 75, 0, new List<CardModel> { ricochet, defend });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            var sim = Sim(3);

            var attackFirst = new List<NativePlannedAction> { Step(ricochet, e), Step(defend, null) };
            var supportFirst = new List<NativePlannedAction> { Step(defend, null), Step(ricochet, e) };

            var nodeA = new NativeTacticalRlEngine.BeamNode
            { Sim = sim, Energy = 0, Steps = attackFirst, TotalScore = 0.0 };
            double sA = NativeTacticalRlEngine.EvaluateLastStandBeamScore(cs, p, 3, nodeA);
            var nodeB = new NativeTacticalRlEngine.BeamNode
            { Sim = sim, Energy = 0, Steps = supportFirst, TotalScore = 0.0 };
            double sB = NativeTacticalRlEngine.EvaluateLastStandBeamScore(cs, p, 3, nodeB);
            AssertGt(sB, sA, "T1.17 1 HP + 5 Thorns: play the non-attack card FIRST, eat the spikes last");
            Assert(sA <= -24000.0, "T1.18 dying mid-sequence with cards still queued is rejected (score=" + sA.ToString("F0") + ")");
        }

        // =====================================================================================
        // T1.21-T1.22  retrieval (HOLOGRAM-style add_to_hand) must not fetch a suicide attack
        // =====================================================================================
        {
            var dagger = RealCard("DingyDagger");
            Player p; Creature e;
            CombatState cs = ThornsBoard(15, 12, 60, 22, 5, 1, new List<CardModel> { dagger }, out p, out e);
            double thornsPick = LearnedValueStore.ScoreInCombatCardChoice(cs, p, dagger, "add_to_hand", 0);

            Creature e2 = MakeCreature(60, 60, 0, CombatSide.Enemy);
            SetAttackIntent(e2, 22, 1);
            var dagger2 = RealCard("DingyDagger");
            Player p2 = MakeCombatPlayer(99, 15, 15, 12, new List<CardModel> { dagger2 });
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { e2 });
            double cleanPick = LearnedValueStore.ScoreInCombatCardChoice(cs2, p2, dagger2, "add_to_hand", 0);
            AssertLt(thornsPick, cleanPick - 300.0, "T1.19 retrieval ranks a spike-suicide attack far below the same card on a clean board");
            Assert(thornsPick < 0.0, "T1.20 suicide retrieval is net negative, so a 0-cost Block wins");
        }

        // =====================================================================================
        // T2.1-T2.4  304/304 PowerModel catalog
        // =====================================================================================
        {
            List<Type> real = PowerFullRegistry.EnumerateRealPowerTypes();
            Assert(real.Count == 304, "T2.1 sts2.dll exposes exactly 304 real PowerModel subclasses (got " + real.Count + ")");
            List<string> missing = PowerFullRegistry.FindUnclassifiedRealPowerTypes();
            Assert(missing.Count == 0, "T2.2 zero unclassified real PowerModel (304/304), missing=" + missing.Count);
            var reg = LearnedValueStore.PowerSemanticsRegistry;
            Assert(reg.ContainsKey("ThornsPower") && reg.ContainsKey("VulnerablePower")
                && reg.ContainsKey("StrengthPower") && reg.ContainsKey("PoisonPower"),
                "T2.3 fundamental powers are now in PowerSemanticsRegistry");
            Assert(reg["ThornsPower"].ZhTitle.Length > 0 && reg["DampenPower"].ZhDesc.Length > 0,
                "T2.4 added entries carry a real zh title / description");
        }

        // =====================================================================================
        // T2.5  every monster-effect power the simulation prices is classified
        // =====================================================================================
        {
            string[] monsterPowers = new string[]
            {
                // Act 2 (Hive) — Act2HiveSemantics.HivePowers
                "HardToKillPower", "FlutterPower", "BurrowedPower", "CurlUpPower", "ImbalancedPower",
                "TenderPower", "PersonalHivePower", "VitalSparkPower", "SurroundedPower",
                "BackAttackLeftPower", "BackAttackRightPower", "IllusionPower", "MinionPower",
                "ReattachPower", "HatchPower", "SlumberPower", "SwipePower", "EscapeArtistPower",
                "TaintedPower", "InfestedPower", "CrabRagePower", "ThornsPower", "TemporaryThornsPower",
                "ArtifactPower", "PlatingPower",
                // Act 1 / Act 3 bosses, elites and the directive's dedicated list
                "RitualPower", "TerritorialPower", "HighVoltagePower", "RampartPower", "DampenPower",
                "NemesisPower", "AdaptablePower", "StockPower", "PossessStrengthPower", "PossessSpeedPower",
                "WitheringPresencePower", "BattlewornDummyTimeLimitPower", "PaperCutsPower", "PainfulStabsPower",
                "SoarPower", "PlowPower", "GuardedPower", "CoveredPower", "ShriekPower", "RavenousPower",
                "ThieveryPower", "SandpitPower", "SteamEruptionPower", "CrabRagePower", "SkittishPower",
                "SlipperyPower", "ImpaledPower", "ConstrictPower", "DisintegrationPower", "StranglePower",
                "RegenPower", "SlowPower", "ShrinkPower", "DoomPower", "HexPower", "EnragePower",
                "AngerPower", "CuriosityPower", "PainfulStabsPower", "EscapeArtistPower", "MetallicizePower",
                "SharpHidePower", "AngryPower"
            };
            var reg = LearnedValueStore.PowerSemanticsRegistry;
            // Only judge names that really exist as a PowerModel in THIS build (some legacy code
            // comments still mention helpers such as TemporaryThornsPower that are not shipped).
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<Type> realTypes = PowerFullRegistry.EnumerateRealPowerTypes();
            for (int i = 0; i < realTypes.Count; i++) live.Add(realTypes[i].Name);
            var unclassified = new List<string>();
            var unlabeled = new List<string>();
            int judged = 0;
            for (int i = 0; i < monsterPowers.Length; i++)
            {
                string mp = monsterPowers[i];
                if (!live.Contains(mp)) continue;
                judged++;
                if (!reg.ContainsKey(mp)) unclassified.Add(mp);
                else if (string.IsNullOrEmpty(reg[mp].ZhTitle)) unlabeled.Add(mp);
            }
            Assert(judged >= 60, "T2.5 monster-effect catalog covers >=60 live sts2 powers (judged=" + judged + ")");
            Assert(unclassified.Count == 0, "T2.6 every live monster-effect power is classified (unknown=" + string.Join(",", unclassified.ToArray()) + ")");
            Assert(unlabeled.Count == 0, "T2.7 every monster-effect power carries a zh label (" + string.Join(",", unlabeled.ToArray()) + ")");
        }

        // =====================================================================================
        // T2.7  PaperCutsPower — permanent MaxHP loss must dominate chip damage
        // =====================================================================================
        {
            Creature e = MakeCreature(120, 120, 0, CombatSide.Enemy);
            AddPower(e, "PaperCutsPower", 2);
            SetAttackIntent(e, 10, 1);
            Player p = MakeCombatPlayer(100, 50, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            double withPaper = Terminal(cs, p, 3, Sim(3), null);

            Creature e2 = MakeCreature(120, 120, 0, CombatSide.Enemy);
            SetAttackIntent(e2, 10, 1);
            Player p2 = MakeCombatPlayer(101, 50, 75, 0, new List<CardModel>());
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { e2 });
            double clean = Terminal(cs2, p2, 3, Sim(3), null);
            AssertLt(withPaper, clean - 40.0, "T2.7 PaperCuts: taking the hit costs a permanent MaxHP scar (-45/segment)");
        }

        // =====================================================================================
        // T2.8  PainfulStabsPower — every unblocked hit shuffles a Wound
        // =====================================================================================
        {
            Creature e = MakeCreature(120, 120, 0, CombatSide.Enemy);
            AddPower(e, "PainfulStabsPower", 1);
            SetAttackIntent(e, 9, 1);
            Player p = MakeCombatPlayer(102, 50, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e });
            double withStabs = Terminal(cs, p, 3, Sim(3), null);

            Creature e2 = MakeCreature(120, 120, 0, CombatSide.Enemy);
            SetAttackIntent(e2, 9, 1);
            Player p2 = MakeCombatPlayer(103, 50, 75, 0, new List<CardModel>());
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { e2 });
            double clean = Terminal(cs2, p2, 3, Sim(3), null);
            AssertLt(withStabs, clean - 12.0, "T2.8 PainfulStabs: the Wound pollution is charged per pierced segment");
        }

        // =====================================================================================
        // T2.9  SoarPower — attack damage taken is exactly halved
        // =====================================================================================
        {
            var strike = RealCard("StrikeSilent");
            Creature plain = MakeCreature(100, 100, 0, CombatSide.Enemy);
            Player p = MakeCombatPlayer(104, 50, 75, 0, new List<CardModel> { strike });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { plain });
            double dmgPlain = LearnedValueStore.EstimateCardEffectiveDamage(strike, p, plain, 1, null, 3, cs);

            Creature soar = MakeCreature(100, 100, 0, CombatSide.Enemy);
            AddPower(soar, "SoarPower", 1);
            Player p2 = MakeCombatPlayer(105, 50, 75, 0, new List<CardModel> { RealCard("StrikeSilent") });
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { soar });
            double dmgSoar = LearnedValueStore.EstimateCardEffectiveDamage(RealCard("StrikeSilent"), p2, soar, 1, null, 3, cs2);
            AssertEq(dmgSoar, dmgPlain * 0.5, "T2.9 SoarPower halves attack damage taken (" + dmgPlain.ToString("F1") + " -> " + dmgSoar.ToString("F1") + ")");
        }

        // =====================================================================================
        // T2.10-T2.11  Adaptable / Stock never allow a false board-clear
        // =====================================================================================
        {
            Creature adapt = MakeCreature(40, 40, 0, CombatSide.Enemy);
            AddPower(adapt, "AdaptablePower", 1);
            Player p = MakeCombatPlayer(106, 50, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { adapt });
            bool bdk, seb; double extra;
            LearnedValueStore.EvaluatePowerDeathImpact(cs, adapt, null, out bdk, out seb, out extra);
            Assert(bdk && seb && extra < 0.0, "T2.10 AdaptablePower: death is NOT a clear (blocksDeathKill + extra body)");

            Creature stock = MakeCreature(40, 40, 0, CombatSide.Enemy);
            AddPower(stock, "StockPower", 2);
            Player p2 = MakeCombatPlayer(107, 50, 75, 0, new List<CardModel>());
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { stock });
            LearnedValueStore.EvaluatePowerDeathImpact(cs2, stock, null, out bdk, out seb, out extra);
            Assert(bdk && seb, "T2.11 StockPower: killing the body spawns another one (no false clear)");
        }

        // =====================================================================================
        // T2.12-T2.15  focus-fire premiums
        // =====================================================================================
        {
            var strike = RealCard("StrikeSilent");
            Creature plain = MakeCreature(60, 60, 0, CombatSide.Enemy);
            SetAttackIntent(plain, 5, 1);
            Player p = MakeCombatPlayer(108, 50, 75, 0, new List<CardModel> { strike });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { plain });
            double baseScore = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, plain, Sim(3));

            Creature dampen = MakeCreature(60, 60, 0, CombatSide.Enemy);
            AddPower(dampen, "DampenPower", 1);
            SetAttackIntent(dampen, 5, 1);
            Player p2 = MakeCombatPlayer(109, 50, 75, 0, new List<CardModel> { RealCard("StrikeSilent") });
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { dampen });
            double dampenScore = LearnedValueStore.ScoreCombatCardPlay(cs2, p2, RealCard("StrikeSilent"), dampen, Sim(3));
            Assert(dampenScore >= baseScore + 50.0, "T2.12 DampenPower (deck-wide downgrade) gets the highest kill priority (+55)");

            Creature rampart = MakeCreature(60, 60, 0, CombatSide.Enemy);
            AddPower(rampart, "RampartPower", 25);
            SetAttackIntent(rampart, 5, 1);
            Player p3 = MakeCombatPlayer(110, 50, 75, 0, new List<CardModel> { RealCard("StrikeSilent") });
            CombatState cs3 = MakeCombatState(new List<Player> { p3 }, new List<Creature> { rampart });
            double rampartScore = LearnedValueStore.ScoreCombatCardPlay(cs3, p3, RealCard("StrikeSilent"), rampart, Sim(3));
            Assert(rampartScore >= baseScore + 30.0, "T2.13 RampartPower shield wall is broken first (+34)");

            Creature highV = MakeCreature(60, 60, 0, CombatSide.Enemy);
            AddPower(highV, "HighVoltagePower", 2);
            Assert(LearnedValueStore.HasScalingThreatPower(highV), "T2.14 HighVoltagePower counts as a scaling threat");
            Assert(LearnedValueStore.IsPriorityFocusPower(highV) && LearnedValueStore.IsPriorityFocusPower(rampart),
                "T2.15 Rampart / HighVoltage are flagged as priority focus targets");
        }
        {
            // Nemesis: burst on material turns, hold on intangible turns.
            var strike = RealCard("StrikeSilent");
            Creature nem = MakeCreature(60, 60, 0, CombatSide.Enemy);
            AddPower(nem, "NemesisPower", 1);
            SetAttackIntent(nem, 5, 1);
            Player p = MakeCombatPlayer(111, 50, 75, 0, new List<CardModel> { strike });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { nem });
            CombatState csPlain = MakeCombatState(new List<Player> { p },
                new List<Creature> { MakeCreature(60, 60, 0, CombatSide.Enemy) });
            SetAttackIntent(csPlain.Enemies[0], 5, 1);
            double material = LearnedValueStore.ScoreCombatCardPlay(cs, p, strike, nem, Sim(3));
            double baseline = LearnedValueStore.ScoreCombatCardPlay(csPlain, p, RealCard("StrikeSilent"), csPlain.Enemies[0], Sim(3));
            AssertGt(material, baseline + 10.0, "T2.16 Nemesis on a material turn earns a burst window bonus");
        }

        // =====================================================================================
        // T2.17-T2.18  WitheringPresence: 6th card boundary
        // =====================================================================================
        {
            Creature aeonglass = MakeCreature(300, 300, 0, CombatSide.Enemy);
            AddPower(aeonglass, "WitheringPresencePower", 1);
            SetAttackIntent(aeonglass, 10, 1);
            var strike = RealCard("StrikeSilent");
            Player p = MakeCombatPlayer(112, 50, 75, 0, new List<CardModel> { strike });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { aeonglass });

            var sim5 = Sim(3);
            sim5.SimCardsPlayedThisTurn = 5;
            var after6 = Advance(cs, p, strike, aeonglass, sim5);
            Assert(after6.SimGeneratedStatuses >= 1, "T2.17 the 6th card under WitheringPresence injects a Wither (tracked)");

            int sixthPenaltyBoard = LearnedValueStore.GetWitheringPresenceAmount(cs);
            Assert(sixthPenaltyBoard == 1, "T2.18 WitheringPresence amount is discoverable from the board");

            var sim0 = Sim(3);
            var after1 = Advance(cs, p, RealCard("StrikeSilent"), aeonglass, sim0);
            Assert(after1.SimGeneratedStatuses == 0, "T2.19 cards 1-5 do not cross the Wither boundary");
        }

        // =====================================================================================
        // T2.20  BattlewornDummyTimeLimit: race the countdown
        // =====================================================================================
        {
            Creature dummy = MakeCreature(90, 90, 0, CombatSide.Enemy);
            AddPower(dummy, "BattlewornDummyTimeLimitPower", 1);
            Player p = MakeCombatPlayer(113, 50, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { dummy });
            double urgent = Terminal(cs, p, 3, Sim(3), null);

            Creature calm = MakeCreature(90, 90, 0, CombatSide.Enemy);
            AddPower(calm, "BattlewornDummyTimeLimitPower", 5);
            Player p2 = MakeCombatPlayer(114, 50, 75, 0, new List<CardModel>());
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { calm });
            double relaxed = Terminal(cs2, p2, 3, Sim(3), null);
            AssertGt(urgent, relaxed + 30.0, "T2.20 one turn left on the timed dummy raises the damage urgency");
        }

        // =====================================================================================
        // T2.21-T2.23  Guarded / Covered (player side)
        // =====================================================================================
        {
            Player p = MakeCombatPlayer(115, 40, 75, 0, new List<CardModel>());
            Creature pc = p.Creature;
            bool covPlain = false;
            int plain = LearnedValueStore.ApplyPlayerDamageCoverage(pc, null, 20, out covPlain);
            Assert(plain == 20 && !covPlain, "T2.21 no coverage powers -> full 20 damage");

            AddPower(pc, "GuardedPower", 1);
            bool covG = false;
            int guarded = LearnedValueStore.ApplyPlayerDamageCoverage(pc, null, 20, out covG);
            Assert(guarded == 10, "T2.22 GuardedPower halves incoming damage (20 -> " + guarded + ")");

            // Covered needs a living teammate.
            Player mate = MakeCombatPlayer(116, 40, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p, mate }, new List<Creature>
            {
                MakeCreature(50, 50, 0, CombatSide.Enemy)
            });
            AddPower(pc, "CoveredPower", 1);
            bool covC = false;
            int covered = LearnedValueStore.ApplyPlayerDamageCoverage(pc, cs, 20, out covC);
            Assert(covered == 0 && covC, "T2.23 CoveredPower transfers the hit to the coverer (0 reaches us)");
        }

        // =====================================================================================
        // T2.24  PlowPower threshold -> stun clears the turn's damage
        // =====================================================================================
        {
            Creature beast = MakeCreature(160, 160, 0, CombatSide.Enemy);
            AddPower(beast, "PlowPower", 150);
            SetAttackIntent(beast, 30, 1);
            CardModel bludgeon = RealCard("Bludgeon");
            Player p = MakeCombatPlayer(117, 75, 75, 0, new List<CardModel> { bludgeon });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { beast });
            var next = Advance(cs, p, bludgeon, beast, Sim(3));
            Assert(next.SimPlowStunned.Contains(beast), "T2.24 crossing the Plow threshold is recorded");
            Assert(next.SimEnemyStunned.Contains(beast), "T2.25 crossing the Plow threshold STUNS: this turn's damage is cancelled");
        }

        // =====================================================================================
        // T2.26  Possess: killing the carrier hands the stolen stat back
        // =====================================================================================
        {
            Creature lost = MakeCreature(30, 30, 0, CombatSide.Enemy);
            AddPower(lost, "PossessStrengthPower", 3);
            Player p = MakeCombatPlayer(118, 50, 75, 0, new List<CardModel>());
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { lost });
            bool bdk, seb; double extra;
            LearnedValueStore.EvaluatePowerDeathImpact(cs, lost, null, out bdk, out seb, out extra);
            Assert(extra >= 45.0, "T2.26 possess-Strength kill is worth far more than its HP bar (extra=" + extra.ToString("F1") + ")");
        }

        // =====================================================================================
        // Report
        // =====================================================================================
        Console.WriteLine("========== RESULT: " + Passed + " passed / " + Failed + " failed ==========");
        return Failed == 0 ? 0 : 1;
    }
}
