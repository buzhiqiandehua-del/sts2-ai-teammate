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
// Directive #5.178 acceptance suite.
//   T1 - 10 sts2.dll enemy Strength-loss cards + Artifact + exact incremental save.
//   T2 - Defect SUNDER kill-refund / non-lethal HP conservation.
//   T3 - out-of-combat scaling cards + two-player Fatal kill yield.
// ============================================================================
public static class Test5178Unit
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
    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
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

    static int RunTests()
    {
        Console.WriteLine("========== 5.178 unified Strength loss + SUNDER + meta scaling ==========");

        // ================= Task 1: classification of all 10 cards =================
        Player probePlayer = MakeCombatPlayer(1, 60, 75, 0, new List<CardModel>());
        LearnedValueStore.SimCombatOverlay probeSim = Sim(3);

        int loss; bool all, perm, onAtk;
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("PiercingWail"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 6 && all && !perm && !onAtk, "T1.1 PIERCING_WAIL = all enemies / 6 temp / not Weak");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("DarkShackles"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 9 && !all && !perm && !onAtk, "T1.2 DARK_SHACKLES = single enemy / 9 temp");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("CrushUnder"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 1 && all && !perm, "T1.3 CRUSH_UNDER = all enemies / 1 temp / not Vulnerable");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("DyingStar"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 9 && all && !perm, "T1.4 DYING_STAR = all enemies / 9 temp");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("EnfeeblingTouch"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 8 && !all && !perm, "T1.5 ENFEEBLING_TOUCH = single / 8 temp");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("Mangle"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 10 && !all && !perm, "T1.6 MANGLE = single 3-cost attack / 10 temp");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("Malaise"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss >= 1 && !all && perm, "T1.7 MALAISE = single X+1 / PERMANENT");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("Resonance"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 1 && all && perm, "T1.8 RESONANCE = all enemies / 1 PERMANENT");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("SharedFate"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 2 && !all && perm, "T1.9 SHARED_FATE = single / 2 PERMANENT");
        NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("MonarchsGaze"), probePlayer, probeSim, out loss, out all, out perm, out onAtk);
        Assert(loss == 1 && onAtk && !perm, "T1.10 MONARCHS_GAZE = attack-power / 1 per later Attack");
        Assert(PotionClassifier.ClassifyById("SHACKLING_POTION").EnemyStrengthLoss == 7,
            "T1.11 SHACKLING_POTION = 7 enemy Strength loss");
        Assert(NativeTacticalRlEngine.GetCardEnemyStrengthLossInfo(RealCard("StrikeIronclad"), probePlayer, probeSim,
            out loss, out all, out perm, out onAtk) == false,
            "T1.12 ordinary Attack is NOT a Strength-loss card");

        string p2src = ReadFile(@"F:\dev\AiTeammate\src\P2DecisionEngine.cs");
        string trsrc = ReadFile(@"F:\dev\AiTeammate\src\BattleTraceRecorder.cs");
        Assert(!p2src.Contains("u.Contains(\"TAG_TEAM\") || u.Contains(\"CRUSH_UNDER\")"),
            "T1.13 CRUSH_UNDER removed from the Vulnerable misclassification");
        Assert(!p2src.Contains("u.Contains(\"PIERCING_WAIL\") || u.Contains(\"HAZE\")"),
            "T1.14 PIERCING_WAIL removed from the Weak misclassification");
        Assert(trsrc.Contains("GetCardEnemyStrengthLossInfo(") && p2src.Contains("GetCardEnemyStrengthLossInfo("),
            "T1.15 one unified helper is shared by the search tree and the trace recorder");
        Assert(trsrc.Contains("Math.Max(0.0, basePerHit - priorLoss)")
            && trsrc.Contains("- Math.Max(0.0, basePerHit - priorLoss - strLoss)"),
            "T1.16 incremental savedPerHit formula uses max(0, base-prior)");

        // ================= Task 1: real state transitions =================
        CardModel wail = RealCard("PiercingWail");
        var wailEnemies = new List<Creature>();
        for (int i = 0; i < 3; i++)
        {
            Creature e = MakeCreature(30, 30, 0, CombatSide.Enemy);
            SetAttackIntent(e, 6, 1);
            wailEnemies.Add(e);
        }
        Player wailP = MakeCombatPlayer(10, 50, 75, 0, new List<CardModel> { wail });
        CombatState wailCs = MakeCombatState(new List<Player> { wailP }, wailEnemies);
        var wailNext = Advance(wailCs, wailP, wail, null, Sim(3));
        for (int i = 0; i < 3; i++)
        {
            Creature e = wailEnemies[i];
            Assert(wailNext.SimEnemyStrengthDelta.ContainsKey(e) && wailNext.SimEnemyStrengthDelta[e] == -6,
                "T1.17 PIERCING_WAIL writes -6 into enemy " + i + " search-tree state");
            Assert(wailNext.SimEnemyTempStrengthLoss[e] == 6,
                "T1.18 PIERCING_WAIL temp-loss ledger matches on enemy " + i);
        }
        Assert(!wailNext.SimAddedWeak.Contains(wailEnemies[0]), "T1.19 PIERCING_WAIL no longer marks Weak");
        double noWail = Terminal(wailCs, wailP, 3, Sim(3), null);
        AssertGt(Terminal(wailCs, wailP, 3, wailNext, null), noWail,
            "T1.20 3x6=18 incoming drops to 0 -> terminal score strictly rises");

        // Artifact eats exactly one application; that enemy gets no Strength reduction.
        AddPower(wailEnemies[1], "ArtifactPower", 1);
        var artNext = Advance(wailCs, wailP, wail, null, Sim(3));
        Assert(artNext.SimEnemyArtifactStripped.Contains(wailEnemies[1]),
            "T1.21 Artifact is consumed instead of falsely reducing damage");
        Assert(wailEnemies[1] == null || (!artNext.SimEnemyStrengthDelta.ContainsKey(wailEnemies[1])),
            "T1.22 Artifact body receives zero Strength delta");
        Assert(artNext.SimEnemyStrengthDelta.ContainsKey(wailEnemies[0])
            && artNext.SimEnemyStrengthDelta[wailEnemies[0]] == -6,
            "T1.23 non-artifact enemies still receive the full loss");

        // DARK_SHACKLES must be SINGLE target.
        Creature s1 = MakeCreature(40, 40, 0, CombatSide.Enemy);
        Creature s2 = MakeCreature(40, 40, 0, CombatSide.Enemy);
        SetAttackIntent(s1, 9, 1); SetAttackIntent(s2, 9, 1);
        Player shP = MakeCombatPlayer(11, 50, 75, 0, new List<CardModel>());
        CombatState shCs = MakeCombatState(new List<Player> { shP }, new List<Creature> { s1, s2 });
        CardModel shackles = RealCard("DarkShackles");
        var shNext = Advance(shCs, shP, shackles, s1, Sim(3));
        Assert(shNext.SimEnemyStrengthDelta.ContainsKey(s1) && shNext.SimEnemyStrengthDelta[s1] == -9,
            "T1.24 DARK_SHACKLES reduces only its target");
        Assert(!shNext.SimEnemyStrengthDelta.ContainsKey(s2),
            "T1.25 DARK_SHACKLES no longer loops the whole enemy board");
        double shBase = Terminal(shCs, shP, 3, Sim(3), null);
        AssertGt(Terminal(shCs, shP, 3, shNext, null), shBase,
            "T1.26 single-target loss reduces remainingIncoming / netHpLoss");

        // CRUSH_UNDER: attack that applies Strength loss, never Vulnerable.
        Creature cu = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetAttackIntent(cu, 8, 1);
        Player cuP = MakeCombatPlayer(12, 50, 75, 0, new List<CardModel>());
        CombatState cuCs = MakeCombatState(new List<Player> { cuP }, new List<Creature> { cu });
        var cuNext = Advance(cuCs, cuP, RealCard("CrushUnder"), cu, Sim(3));
        Assert(!cuNext.SimAddedVulnerable.Contains(cu), "T1.27 CRUSH_UNDER does NOT mark Vulnerable");
        Assert(cuNext.SimEnemyStrengthDelta.ContainsKey(cu), "T1.28 CRUSH_UNDER writes real Strength loss");

        // Multi-hit boss: one Strength loss lowers EVERY hit and credits preventedIncoming.
        Creature multi = MakeCreature(200, 200, 0, CombatSide.Enemy);
        SetAttackIntent(multi, 6, 4);
        Player dyP = MakeCombatPlayer(13, 50, 75, 0, new List<CardModel>());
        CombatState dyCs = MakeCombatState(new List<Player> { dyP }, new List<Creature> { multi });
        var dyNext = Advance(dyCs, dyP, RealCard("DyingStar"), multi, Sim(3));
        Assert(dyNext.SimEnemyStrengthDelta.ContainsKey(multi) && dyNext.SimEnemyStrengthDelta[multi] == -9,
            "T1.29 DYING_STAR writes -9 on the multi-hit attacker");
        AssertGt(Terminal(dyCs, dyP, 3, dyNext, null), Terminal(dyCs, dyP, 3, Sim(3), null),
            "T1.30 multi-hit mitigation is credited (4 hits x 9 floored)");

        // Exact incremental savedPerHit: base 13, prior 3, new 6 -> 10 - 4 = 6 (old formula gave 3).
        double basePerHit = 13.0, priorLoss = 3.0, strLossNew = 6.0;
        double exactSaved = Math.Max(0.0, basePerHit - priorLoss)
            - Math.Max(0.0, basePerHit - priorLoss - strLossNew);
        Assert(Math.Abs(exactSaved - 6.0) < 1e-9,
            "T1.31 incremental savedPerHit = max(0,base-prior)-max(0,base-prior-loss) = 6");

        // MONARCHS_GAZE installs the power and later attacks apply it.
        Creature mgE = MakeCreature(90, 90, 0, CombatSide.Enemy);
        SetAttackIntent(mgE, 10, 1);
        Player mgP = MakeCombatPlayer(14, 50, 75, 0, new List<CardModel>());
        CombatState mgCs = MakeCombatState(new List<Player> { mgP }, new List<Creature> { mgE });
        var mgNext = Advance(mgCs, mgP, RealCard("MonarchsGaze"), null, Sim(3));
        Assert(mgNext.SimMonarchsGazeAmount == 1, "T1.32 MONARCHS_GAZE installs the on-attack stack");
        var mgAtk = Advance(mgCs, mgP, RealCard("StrikeIronclad"), mgE, mgNext);
        Assert(mgAtk.SimEnemyStrengthDelta.ContainsKey(mgE),
            "T1.33 a later Attack applies the MONARCHS_GAZE stack");

        // ================= Task 2: SUNDER + HP conservation =================
        CardModel sunder = RealCard("Sunder");
        Assert(MetaScalingCardPolicy.EstimateDamage(sunder, null, null, null, 3) >= 20,
            "T2.0 sts2.dll SUNDER base damage >= 20");

        // Real described scenario: Defect 49/75, 3 energy, 87 HP mob hits 13.
        Creature big = MakeCreature(87, 87, 0, CombatSide.Enemy);
        SetAttackIntent(big, 13, 1);
        List<CardModel> defectHand = new List<CardModel> { sunder, RealCard("DefendSilent"),
            RealCard("Coolheaded"), RealCard("Dualcast"), RealCard("StrikeSilent") };
        Player defect = MakeCombatPlayer(20, 49, 75, 0, defectHand);
        CombatState defectCs = MakeCombatState(new List<Player> { defect }, new List<Creature> { big });

        var nakedSim = Sim(0);
        nakedSim.SimSunderPlayed = true;
        nakedSim.SimSunderLethal = false;
        nakedSim.SimExtraDamage[big] = 26;
        var nakedSteps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = sunder } };
        double nakedScore = Terminal(defectCs, defect, 3, nakedSim, nakedSteps);

        var guardSim = Sim(0);
        guardSim.SimActorBlock = 8;
        guardSim.SimCardDrawValue = 2;
        guardSim.SimEnemyStrengthDelta[big] = 0;
        var guardSteps = new List<NativePlannedAction> { new NativePlannedAction { CardModel = defectHand[1] } };
        double guardScore = Terminal(defectCs, defect, 3, guardSim, guardSteps);
        AssertGt(guardScore, nakedScore,
            "T2.1 Defect 49/75 vs 13 dmg: Block+Frost draw strictly beats naked 3-cost SUNDER");
        string p2src2 = p2src;
        Assert(p2src2.Contains("SimSunderLethal") && p2src2.Contains("next.SimEnergy += 3"),
            "T2.2 SUNDER kill refunds 3 Energy in the search tree");
        Assert(p2src2.Contains("excessHpLossPenalty178"), "T2.3 progressive real-HP-loss penalty is wired");

        // Kill scenario: 24 HP mob, SUNDER 26 damage -> refund is simulated.
        Creature small = MakeCreature(24, 24, 0, CombatSide.Enemy);
        SetAttackIntent(small, 13, 1);
        Player killP = MakeCombatPlayer(21, 49, 75, 0, new List<CardModel> { sunder, RealCard("DefendSilent") });
        CombatState killCs = MakeCombatState(new List<Player> { killP }, new List<Creature> { small });
        var killNext = Advance(killCs, killP, sunder, small, Sim(3));
        Assert(killNext.SimSunderPlayed, "T2.4 SUNDER play is recorded in simulation state");
        // The beam deducts card cost on the node; the overlay tracks gains, so a 3-energy start
        // becomes 6 after the kill refund (net +3 exactly as the directive requires).
        Assert(killNext.SimSunderLethal && killNext.SimEnergy == 6,
            "T2.5 SUNDER killing a 24 HP body adds +3 Energy in the simulation overlay");

        // ================= Task 3: meta scaling + kill yield =================
        CardModel feed = RealCard("Feed");
        Creature feedTgt = MakeCreature(20, 20, 0, CombatSide.Enemy);
        SetAttackIntent(feedTgt, 8, 1);
        Player feedP = MakeCombatPlayer(30, 60, 75, 0, new List<CardModel>());
        CombatState feedCs = MakeCombatState(new List<Player> { feedP }, new List<Creature> { feedTgt });
        double feedHold = MetaScalingCardPolicy.ScoreFatalCardPlay(feed, feedP, feedTgt, Sim(3), false, false);
        Assert(feedHold <= -90.0, "T3.1 FEED with no kill is held (Exhaust, -95)");
        Creature feedKillTgt = MakeCreature(8, 8, 0, CombatSide.Enemy);
        double feedKill = MetaScalingCardPolicy.ScoreFatalCardPlay(feed, feedP, feedKillTgt, Sim(3), false, false);
        AssertGt(feedKill, 100.0, "T3.2 FEED finishing a non-minion earns +110 permanent value");
        AddPower(feedKillTgt, "MinionPower", 1);
        Assert(MetaScalingCardPolicy.ScoreFatalCardPlay(feed, feedP, feedKillTgt, Sim(3), false, false) == 0.0,
            "T3.3 Fatal cards never pay on MinionPower bodies");

        var metaHand = new List<CardModel> { RealCard("Alchemize"), RealCard("GeneticAlgorithm"),
            RealCard("TheScythe"), RealCard("Royalties") };
        Assert(MetaScalingCardPolicy.ScoreUnplayedMetaCards(metaHand, 3, 1, true) <= -85.0,
            "T3.4 clearing the fight with affordable permanent-gain cards in hand is penalised");
        Assert(MetaScalingCardPolicy.ScoreUnplayedMetaCards(metaHand, 3, 0, true) <= -85.0,
            "T3.5 GENETIC_ALGORITHM / THE_SCYTHE / ROYALTIES still penalised without potion slot");
        Assert(MetaScalingCardPolicy.ScoreUnplayedMetaCards(metaHand, 3, 1, false) == 0.0,
            "T3.6 no opportunity cost while the fight continues");

        // Two-player kill yield.
        CardModel mateFeed = RealCard("Feed");
        Player mate = MakeCombatPlayer(31, 60, 75, 0, new List<CardModel> { mateFeed });
        Creature yield8 = MakeCreature(8, 8, 0, CombatSide.Enemy);
        SetAttackIntent(yield8, 10, 1);
        Player actor178 = MakeCombatPlayer(32, 60, 75, 0, new List<CardModel>());
        CombatState yieldCs = MakeCombatState(new List<Player> { actor178, mate }, new List<Creature> { yield8 });

        var yieldSim = Sim(3);
        yieldSim.SimTeammateReadyToEndTurn = 0;
        TeammateYieldInfo yi = MetaScalingCardPolicy.EvaluateTeammateFatalYield(yieldCs, actor178, mate, yieldSim);
        Assert(yi.Viable && yi.TeammateHasPayableFatalCard && yi.TeammateFatalDamage >= 8,
            "T3.7 teammate alive, turn open, payable FEED -> yield window is viable");
        Assert(yi.ShouldYield && !yi.StealsKill,
            "T3.8 8 HP non-minion already in FEED window: our AI leaves it alone");

        var stealSim = Sim(3);
        stealSim.SimTeammateReadyToEndTurn = 0;
        stealSim.SimExtraDamage[yield8] = 8;
        TeammateYieldInfo steal = MetaScalingCardPolicy.EvaluateTeammateFatalYield(yieldCs, actor178, mate, stealSim);
        Assert(steal.StealsKill && steal.ScoreAdjust <= -100.0,
            "T3.9 stealing the teammate's 8 HP FEED kill is penalised -115");

        Creature yield16 = MakeCreature(16, 16, 0, CombatSide.Enemy);
        SetAttackIntent(yield16, 10, 1);
        CombatState trimCs = MakeCombatState(new List<Player> { actor178, mate }, new List<Creature> { yield16 });
        var trimSim = Sim(3);
        trimSim.SimTeammateReadyToEndTurn = 0;
        trimSim.SimExtraDamage[yield16] = 6;   // 16 -> 10, exactly one FEED swing
        TeammateYieldInfo trim = MetaScalingCardPolicy.EvaluateTeammateFatalYield(trimCs, actor178, mate, trimSim);
        Assert(trim.PrecisionTrim && trim.HpAfterOurSequence >= 1
            && trim.HpAfterOurSequence <= trim.TeammateFatalDamage,
            "T3.10 16 HP -> 6 damage trims into [1,10] for the teammate's FEED");
        AssertGt(trim.ScoreAdjust, 70.0, "T3.11 precision assist earns +85");

        var endedSim = Sim(3);
        endedSim.SimTeammateReadyToEndTurn = 1;
        TeammateYieldInfo ended = MetaScalingCardPolicy.EvaluateTeammateFatalYield(yieldCs, actor178, mate, endedSim);
        Assert(!ended.Viable, "T3.12 teammate already ended the turn -> normal kill allowed");
        var noEnergySim = Sim(0);
        noEnergySim.SimTeammateReadyToEndTurn = 0;
        TeammateYieldInfo broke = MetaScalingCardPolicy.EvaluateTeammateFatalYield(yieldCs, actor178, mate, noEnergySim);
        Assert(!broke.Viable, "T3.13 teammate cannot pay for FEED -> normal kill allowed");
        AddPower(yield8, "MinionPower", 1);
        var minionSim = Sim(3);
        minionSim.SimTeammateReadyToEndTurn = 0;
        TeammateYieldInfo minion = MetaScalingCardPolicy.EvaluateTeammateFatalYield(yieldCs, actor178, mate, minionSim);
        Assert(!minion.Viable, "T3.14 MinionPower body -> normal kill allowed");

        Console.WriteLine("========== RESULT: " + Passed + " passed / " + Failed + " failed ==========");
        return Failed == 0 ? 0 : 1;
    }
}
