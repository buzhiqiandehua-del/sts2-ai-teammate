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
// Directive #5.180 acceptance suite.
//   Task 1 - SlipperyBridge / event-key P0: CanonOptionKey suffix stripping, per-option
//            EventDecisionContext isolation, HOLD_ON reroll cap, anti-loop exit guard.
//   Task 2 - Act 3 (Glory) 18/18 encounter + 27/27 monster reflection audit and the
//            tactical scorers for every encounter family.
// ============================================================================
public static class Test5180Unit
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

    // ------------------------------------------------------------------ reflection helpers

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

    /// <summary>
    /// A card with a KNOWN CardType. In the test process ModelDb has already been bootstrapped by the
    /// Act-3 audit, so Activator.CreateInstance on a card can throw and RealCard falls back to an
    /// uninitialised object whose virtual Type reads `None`. Force the backing field so the type-based
    /// rules under test are actually exercised.
    /// </summary>
    static CardModel Typed(string typeName, CardType type)
    {
        CardModel c = RealCard(typeName);
        try { if (c.Type != type) SetFieldOrProp(c, "<Type>k__BackingField", type); }
        catch { }
        return c;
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

    /// <summary>Creature carrying a REAL MonsterModel, so Act-3 name-based rules can fire.</summary>
    static Creature MakeMonster(string typeName, int hp, int block)
    {
        Creature c = MakeCreature(hp, hp, block, CombatSide.Enemy);
        Type mt = TypeByName(typeof(MonsterModel), typeName);
        object m;
        try { m = Activator.CreateInstance(mt, true); }
        catch { m = FormatterServices.GetUninitializedObject(mt); }
        SetFieldOrProp(c, "<Monster>k__BackingField", m);
        return c;
    }

    static object MonsterOf(Creature c)
    {
        FieldInfo f = typeof(Creature).GetField("<Monster>k__BackingField",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return f != null ? f.GetValue(c) : null;
    }

    static void SetMonsterInt(Creature c, string field, int value)
    {
        object m = MonsterOf(c);
        if (m == null) return;
        SetFieldOrProp(m, field, value);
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
        if (monster == null) return;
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

    // ------------------------------------------------------------------ event helpers

    static EventDecisionContext SemCtx(int hp, int maxHp, int initialMaxHp)
    {
        var c = new EventDecisionContext();
        c.CurrentHp = hp;
        c.MaxHp = maxHp;
        c.InitialMaxHp = initialMaxHp > 0 ? initialMaxHp : maxHp;
        c.HpRatio = maxHp > 0 ? (double)hp / maxHp : 1.0;
        c.MinTeamHpRatio = c.HpRatio;
        c.TeammateHpRatio = c.HpRatio;
        c.Gold = 100;
        c.DeckSize = 20;
        c.UnupgradedKeyCount = 4;
        return c;
    }

    static LocalDuoHost.EventOptionProbe Probe(string entryKey, bool willKill, EventDecisionContext semCtx)
    {
        var p = new LocalDuoHost.EventOptionProbe();
        p.Key = "opt";
        p.EntryKey = entryKey;
        p.Text = "";
        p.WillKill = willKill;
        p.LearnedScore = 50.0;
        p.SemanticCtx = semCtx;
        return p;
    }

    static LocalDuoHost.EventOptionContext EventCtx(int hp, int maxHp, string evName, EventDecisionContext sem)
    {
        var c = new LocalDuoHost.EventOptionContext();
        c.CurrentHp = hp;
        c.MaxHp = Math.Max(1, maxHp);
        c.HpRatio = Math.Max(1, maxHp) > 0 ? (double)hp / Math.Max(1, maxHp) : 1.0;
        c.MinTeamHpRatio = sem != null ? sem.MinTeamHpRatio : c.HpRatio;
        c.UseEventSemantics = true;
        c.EventTypeName = evName;
        c.SemanticContext = sem;
        return c;
    }

    // =========================================================================================
    public static int RunTests()
    {
        Console.WriteLine("===== Directive #5.180 acceptance suite =====");

        // =====================================================================================
        // Task 1.1  CanonOptionKey suffix stripping
        // =====================================================================================
        {
            Assert(EventDecisionEvaluator.CanonOptionKey(
                "SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME.title") == "OVERCOME",
                "T1.1 OVERCOME.title -> OVERCOME");

            Assert(EventDecisionEvaluator.CanonOptionKey(
                "SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.HOLD_ON_LOOP.title") == "HOLD_ON_LOOP",
                "T1.2 HOLD_ON_LOOP.title -> HOLD_ON_LOOP");

            Assert(EventDecisionEvaluator.CanonOptionKey(
                "SLIPPERY_BRIDGE.pages.INITIAL.options.HOLD_ON_0") == "HOLD_ON",
                "T1.3 HOLD_ON_0 (no suffix) -> HOLD_ON");

            Assert(EventDecisionEvaluator.CanonOptionKey(
                "SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME.description") == "OVERCOME",
                "T1.4 .description suffix -> OVERCOME");

            Assert(EventDecisionEvaluator.CanonOptionKey(
                "TABLET_OF_TRUTH.pages.INITIAL.options.DECIPHER_2_LOCKED.title") == "DECIPHER",
                "T1.5 DECIPHER_2_LOCKED.title -> DECIPHER");

            Assert(LocalDuoHost.NormalizeEventOptionToken(
                "ABYSSAL_BATHS.pages.INITIAL.options.EXIT_BATHS.title") == "EXIT_BATHS",
                "T1.6 P1 token normaliser uses the same canon (EXIT_BATHS)");
        }

        // =====================================================================================
        // Task 1.3  SlipperyBridge outcome maths (no double-charged HpLoss)
        // =====================================================================================
        {
            EventDecisionContext c = SemCtx(19, 66, 66);
            c.HoldOnCount = 7;
            c.SetDyn("HpLoss", 19);
            EventOptionOutcome over = EventDecisionEvaluator.OutcomeFor("SlipperyBridge",
                "SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME.title", c);
            Assert(over.HpLoss == 0 && !over.IsFatalOrAbandon
                && over.GetRisk(c) == EventRiskClass.Safe,
                "T1.7 OVERCOME is always Safe with 0 HP loss (hp=0 fatal=" + over.IsFatalOrAbandon + ")");

            EventOptionOutcome hold = EventDecisionEvaluator.OutcomeFor("SlipperyBridge",
                "SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.HOLD_ON_LOOP.title", c);
            Assert(hold.HpLoss == 19,
                "T1.8 HOLD_ON uses DynamicVars[HpLoss] as-is (got " + hold.HpLoss + ", double-add would be 33)");
            Assert(hold.GetRisk(c) != EventRiskClass.Safe,
                "T1.9 HOLD_ON at 19/66 with 19 HP loss is not Safe");

            EventDecisionContext c2 = SemCtx(50, 66, 66);
            c2.HoldOnCount = 7;                       // no custom DynamicVars -> 3 + 7 = 10
            EventOptionOutcome hold2 = EventOptionOutcomeAt("SlipperyBridge",
                "SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.HOLD_ON_LOOP.title", c2);
            Assert(hold2.HpLoss == 10,
                "T1.10 HOLD_ON falls back to 3 + HoldOnCount (got " + hold2.HpLoss + ")");
        }

        // =====================================================================================
        // Task 1.3  The live bug: 19/66, repeat=7 -> MUST pick OVERCOME (index 0)
        // =====================================================================================
        {
            string reason;
            int idx = RunSlipperyBridge(19, 66, 7, 7, out reason);
            Assert(idx == 0, "T1.11 SLIPPERY_BRIDGE 19/66 repeat=7 picks OVERCOME (idx=" + idx + ")");
            Assert(reason != "all_options_lethal",
                "T1.12 ... and never reports all_options_lethal (reason=" + reason + ")");

            int idx1 = RunSlipperyBridge(1, 66, 7, 7, out reason);
            Assert(idx1 == 0, "T1.13 SLIPPERY_BRIDGE 1/66 repeat=7 picks OVERCOME (idx=" + idx1 + ")");
            Assert(reason != "all_options_lethal",
                "T1.14 ... 1/66 never reports all_options_lethal (reason=" + reason + ")");

            // 110 identical clicks feed back through lastChosenIndex/sameOptionRepeat exactly like
            // the live host does: HOLD_ON_LOOP must never be picked even once.
            int last = -1, same = 0, holdPicks = 0, overPicks = 0;
            for (int i = 0; i < 110; i++)
            {
                int pick = RunSlipperyBridge(1, 66, 7, same, out reason);
                if (pick == 1) holdPicks++;
                if (pick == 0) overPicks++;
                if (pick == last) same++;
                else { last = pick; same = 1; }
            }
            Assert(holdPicks == 0,
                "T1.15 110-click simulation never re-enters HOLD_ON_LOOP (holdPicks=" + holdPicks + ")");
            Assert(overPicks == 110, "T1.16 ... it exits via OVERCOME every time (" + overPicks + "/110)");
        }

        // =====================================================================================
        // Task 1.3  Per-option context isolation (HOLD_ON WillKill must not bleed into OVERCOME)
        // =====================================================================================
        {
            EventDecisionContext shared = SemCtx(19, 66, 66);
            shared.HoldOnCount = 7;
            shared.SetDyn("HpLoss", 19);
            var opts = new List<LocalDuoHost.EventOptionProbe>();
            opts.Add(Probe("SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME.title", false, shared));
            opts.Add(Probe("SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.HOLD_ON_LOOP.title", true, shared));
            string reason;
            int idx = LocalDuoHost.DecideEventOptionIndex("SLIPPERY_BRIDGE", opts,
                EventCtx(19, 66, "SlipperyBridge", shared), false, -1, 1, 7, out reason);
            Assert(idx == 0, "T1.17 option-1 WillKillPlayer does not bleed into option 0 (idx=" + idx + ")");
            Assert(opts[0].SemanticScore > -9000.0,
                "T1.18 option 0 semantic score is not a fake lethal (" + opts[0].SemanticScore.ToString("F1") + ")");
            Assert(shared.WillKillPlayer == false,
                "T1.19 the shared context is never mutated by a WillKill option");
        }

        // =====================================================================================
        // Task 1.3  AbyssalBaths / TabletOfTruth safe-exit regression
        // =====================================================================================
        {
            EventDecisionContext b = SemCtx(12, 66, 66);
            b.LingerCount = 3;
            var opts = new List<LocalDuoHost.EventOptionProbe>();
            opts.Add(Probe("ABYSSAL_BATHS.pages.LINGER.options.LINGER.title", false, b));
            opts.Add(Probe("ABYSSAL_BATHS.pages.LINGER.options.EXIT_BATHS.title", false, b));
            string reason;
            int idx = LocalDuoHost.DecideEventOptionIndex("AbyssalBaths", opts,
                EventCtx(12, 66, "AbyssalBaths", b), false, -1, -1, 0, out reason);
            Assert(idx == 1, "T1.20 AbyssalBaths at 12/66 picks EXIT_BATHS over LINGER (idx=" + idx + ")");
        }
        {
            EventDecisionContext t = SemCtx(39, 39, 70);
            t.DecipherCount = 1;
            var opts = new List<LocalDuoHost.EventOptionProbe>();
            opts.Add(Probe("TABLET_OF_TRUTH.pages.INITIAL.options.DECIPHER.title", false, t));
            opts.Add(Probe("TABLET_OF_TRUTH.pages.INITIAL.options.GIVE_UP.title", false, t));
            string reason;
            int idx = LocalDuoHost.DecideEventOptionIndex("TabletOfTruth", opts,
                EventCtx(39, 39, "TabletOfTruth", t), false, -1, -1, 0, out reason);
            Assert(idx == 1, "T1.21 TabletOfTruth at the MaxHP floor picks GIVE_UP (idx=" + idx + ")");
        }

        // =====================================================================================
        // Task 1.3  Anti-loop on a generic repeatable non-exit option
        // =====================================================================================
        {
            EventDecisionContext c = SemCtx(60, 66, 66);
            var opts = new List<LocalDuoHost.EventOptionProbe>();
            opts.Add(Probe("SOME_EVENT.pages.P.options.DIG.title", false, c));
            opts.Add(Probe("SOME_EVENT.pages.P.options.LEAVE.title", false, c));
            string reason;
            int idx = LocalDuoHost.DecideEventOptionIndex("SlipperyBridge", opts,
                EventCtx(60, 66, "SlipperyBridge", c), false, -1, 0, 4, out reason);
            Assert(idx == 1, "T1.22 a non-exit option repeated 4x is rotated away (idx=" + idx + ")");
        }

        // =====================================================================================
        // Task 2.1  Act-3 reflection audit against sts2.dll
        // =====================================================================================
        string[] unclassified180, missing180;
        Act3GloryMonsterRegistry.FindUnclassifiedGloryMonsters(out unclassified180, out missing180);
        {
            GloryAuditResult r = Act3GloryMonsterRegistry.LastAudit;
            Assert(r != null && string.IsNullOrEmpty(r.Error), "T2.1 Glory audit ran (" + (r != null ? r.Error : "null") + ")");
            Assert(r.LiveEncounterCount == 18, "T2.2 LiveEncounterCount == 18 (got " + r.LiveEncounterCount + ")");
            Assert(r.LiveMonsterCount == 27, "T2.3 LiveMonsterCount == 27 (got " + r.LiveMonsterCount + ")");
            Assert(r.Unclassified.Count == 0,
                "T2.4 Unclassified == 0 (" + string.Join(",", r.Unclassified.ToArray()) + ")");
            Assert(r.Missing.Count == 0, "T2.5 Missing == 0 (" + string.Join(",", r.Missing.ToArray()) + ")");
            Assert(r.EncounterMismatch.Count == 0,
                "T2.6 EncounterMismatch == 0 (" + string.Join(",", r.EncounterMismatch.ToArray()) + ")");
            Assert(Act3GloryMonsterRegistry.EncounterCount == 18, "T2.7 registry holds 18 encounters");
            Assert(Act3GloryMonsterRegistry.MonsterCount == 27, "T2.8 registry holds 27 monsters");
            Assert(Act3GloryMonsterRegistry.GloryPowers.Length >= 20,
                "T2.9 GloryPowers catalog is populated (" + Act3GloryMonsterRegistry.GloryPowers.Length + " powers)");
        }

        // =====================================================================================
        // Task 2.2(1)  KnightsElite ladder
        // =====================================================================================
        {
            double magi = GloryMechanics.KnightFocusBonus("MagiKnight");
            double spec = GloryMechanics.KnightFocusBonus("SpectralKnight");
            double flail = GloryMechanics.KnightFocusBonus("FlailKnight");
            AssertGt(magi, spec, "T2.10 Knight ladder MagiKnight > SpectralKnight");
            AssertGt(spec, flail, "T2.11 Knight ladder SpectralKnight > FlailKnight");
            AssertEq(GloryMechanics.KnightFocusBonus("FrogKnight"), 0.0, "T2.12 non-knight gets no knight bonus");
        }

        // =====================================================================================
        // Task 2.2(2)  QueenBoss + ChainsOfBindingPower
        // =====================================================================================
        {
            double q = GloryMechanics.QueenTargetAdjustment(true, "Queen", false, false);
            double a = GloryMechanics.QueenTargetAdjustment(true, "TorchHeadAmalgam", false, false);
            AssertGt(q, a, "T2.13 QueenBoss: direct Queen damage > amalgam chip");
            AssertLt(a, 0.0, "T2.14 non-lethal amalgam hit is penalised (queen enrage)");
            AssertEq(GloryMechanics.QueenTargetAdjustment(true, "TorchHeadAmalgam", false, true), 0.0,
                "T2.15 AoE is free to touch the amalgam");
            AssertEq(GloryMechanics.QueenTargetAdjustment(false, "Queen", false, false), 0.0,
                "T2.16 no bonus once the Queen is dead");

            Assert(GloryMechanics.BoundSlotFree(0), "T2.17 ChainsOfBinding: first Bound card is playable");
            Assert(!GloryMechanics.BoundSlotFree(1), "T2.18 ChainsOfBinding: only ONE Bound card per turn");
            double best = GloryMechanics.BoundCardValue(3, 32, 0, true, false);
            double strike = GloryMechanics.BoundCardValue(1, 6, 0, true, false);
            AssertGt(best, strike, "T2.19 Bound card value ranks Bludgeon above Strike");
            AssertLt(GloryMechanics.BoundDemotion(strike, best, true), 0.0,
                "T2.20 wasting the single Bound slot on a Strike is demoted");
            AssertEq(GloryMechanics.BoundDemotion(best, best, true), 0.0,
                "T2.21 the best Bound card is never demoted");
        }

        // =====================================================================================
        // Task 2.2(3)  TestSubjectBoss (Adaptable / Enrage / PainfulStabs / Nemesis)
        // =====================================================================================
        {
            double waste = GloryMechanics.NemesisWaste(30, 1, true);
            AssertGt(waste, 25.0, "T2.22 Nemesis phase deletes a 30-damage single hit (waste=" + waste.ToString("F1") + ")");
            AssertEq(GloryMechanics.NemesisCappedDamage(30, 1, true), 1.0, "T2.23 Nemesis caps each hit at 1");
            AssertEq(GloryMechanics.NemesisWaste(3, 4, false), 0.0, "T2.24 no Nemesis -> no waste");

            AssertLt(GloryMechanics.EnrageSkillCost(2, false), -10.0,
                "T2.25 EnragePower: filler Skill costs real Strength");
            AssertGt(GloryMechanics.EnrageSkillCost(2, true), GloryMechanics.EnrageSkillCost(2, false),
                "T2.26 a lethal-preventing Skill is treated better");
            AssertEq(GloryMechanics.EnrageSkillCost(0, false), 0.0, "T2.27 no Enrage -> no penalty");

            AssertGt(GloryMechanics.PainfulStabsBlockUrgency(1, 2), 0.0,
                "T2.28 PainfulStabs raises Block urgency for unblocked hits");

            Assert(GloryMechanics.AdaptablePhaseBlocksClear(0), "T2.29 Adaptable phase 1 death is NOT a clear");
            Assert(GloryMechanics.AdaptablePhaseBlocksClear(1), "T2.30 Adaptable phase 2 death is NOT a clear");
            Assert(!GloryMechanics.AdaptablePhaseBlocksClear(2), "T2.31 Adaptable final phase DOES end the fight");
        }

        // =====================================================================================
        // Task 2.2(4)  Aeonglass WitheringPresence + Artifact
        // =====================================================================================
        {
            Assert(GloryMechanics.WitheringCrosses(5, 6), "T2.32 the 6th card crosses the Wither threshold");
            Assert(!GloryMechanics.WitheringCrosses(3, 6), "T2.33 the 4th card does not");
            AssertLt(GloryMechanics.WitheringFillerPenalty(true, false), 0.0,
                "T2.34 filler card that crosses the threshold is penalised");
            AssertEq(GloryMechanics.WitheringFillerPenalty(true, true), 0.0,
                "T2.35 a decisive play is exempt from the Wither penalty");
            AssertLt(GloryMechanics.ArtifactDebuffWaste(2, 20, false), 0.0,
                "T2.36 dumping a real debuff into Artifact is a waste");
            AssertGt(GloryMechanics.ArtifactDebuffWaste(2, 20, true), 0.0,
                "T2.37 a cheap strip is worth playing");
        }

        // =====================================================================================
        // Task 2.2(5)  FabricatorNormal
        // =====================================================================================
        {
            double fab = GloryMechanics.FabricatorTargetAdjustment(true, "Fabricator", false, false);
            double bot = GloryMechanics.FabricatorTargetAdjustment(true, "Guardbot", false, false);
            double oneShot = GloryMechanics.FabricatorTargetAdjustment(true, "Zapbot", true, false);
            AssertGt(fab, bot, "T2.38 Fabricator focus > bot chip");
            AssertLt(bot, 0.0, "T2.39 non-lethal bot chip is penalised");
            AssertGt(oneShot, 0.0, "T2.40 a 1-shottable Zapbot is an opportunistic kill");
        }

        // =====================================================================================
        // Task 2.2(6)  ScrollsOfBiting PaperCuts
        // =====================================================================================
        {
            AssertEq(GloryMechanics.PaperCutsMaxHpLoss(2, 1), 2.0,
                "T2.41 Chew's 2 unblocked hits cost 2 permanent MaxHP at 1 stack");
            AssertGt(GloryMechanics.PaperCutsPenalty(2, 1), 0.0,
                "T2.42 unblocked PaperCuts hits carry a heavy survival penalty");
            AssertGt(GloryMechanics.PaperCutsBurstKillBonus(true, 30), 0.0,
                "T2.43 a kill on the 30 HP scroll is rewarded");
        }

        // =====================================================================================
        // Task 2.2(7)  TurretOperatorWeak
        // =====================================================================================
        {
            double chip = GloryMechanics.TurretTargetAdjustment(true, true, "TurretOperator", false, false);
            double shield = GloryMechanics.TurretTargetAdjustment(true, true, "LivingShield", false, false);
            double lethal = GloryMechanics.TurretTargetAdjustment(true, true, "TurretOperator", true, false);
            AssertLt(chip, 0.0, "T2.44 non-lethal TurretOperator damage is deprioritised");
            AssertGt(shield, 0.0, "T2.45 LivingShield (Rampart) is killed first");
            AssertGt(lethal, 0.0, "T2.46 a lethal TurretOperator burst is allowed");
            AssertGt(GloryMechanics.MultiHitMitigationValue(5, 3), 0.0,
                "T2.47 Unload (3x5) mitigation is valued");
        }

        // =====================================================================================
        // Task 2.2(8)  TheLostAndForgotten
        // =====================================================================================
        {
            double lost = GloryMechanics.PossessTargetAdjustment(true, true, "TheLost", true);
            double forgotten = GloryMechanics.PossessTargetAdjustment(true, true, "TheForgotten", true);
            AssertGt(lost, forgotten, "T2.48 Attack deck focuses TheLost (stolen Strength)");
            double forgottenDex = GloryMechanics.PossessTargetAdjustment(true, true, "TheForgotten", false);
            AssertGt(forgottenDex, 0.0, "T2.49 Block-starved deck values TheForgotten");
        }

        // =====================================================================================
        // Task 2.2(9)  remaining normal encounters
        // =====================================================================================
        {
            AssertGt(GloryMechanics.RitualRaceBonus(9, 20), 20.0,
                "T2.50 DevotedSculptor's +9 Str/turn triggers a DPS race");
            AssertLt(GloryMechanics.SoarBurstPenalty(true, 20, 1, 2), 0.0,
                "T2.51 OwlMagistrate's Soar penalises a big burst attack");
            AssertEq(GloryMechanics.SoarBurstPenalty(false, 20, 1, 2), 0.0,
                "T2.52 no Soar -> no burst penalty");
            AssertGt(GloryMechanics.GalvanicSelfDamage(2, true), 0.0,
                "T2.53 GlobeHead's GalvanicPower taxes Power cards");
            AssertEq(GloryMechanics.GalvanicSelfDamage(2, false), 0.0,
                "T2.54 ... and only Power cards");
            AssertEq(GloryMechanics.PlatingStripBonus(3, 15), 0.0,
                "T2.55 FrogKnight Plating decays by turn (no multi-hit strip bonus)");
            AssertGt(GloryMechanics.StockFinishBonus(true, true, 40), 0.0,
                "T2.56 finishing an Axebot burns its Stock stacks");
            AssertGt(GloryMechanics.SlimedFloodUrgency(10), 0.0,
                "T2.57 SlimedBerserker's 10-Slimed flood is urgent");
        }

        // =====================================================================================
        // Task 2.3  Live board wiring (real MonsterModel + real powers)
        // =====================================================================================
        {
            // ---- QueenBoss: Queen + TorchHeadAmalgam ----
            Creature queen = MakeMonster("Queen", 400, 0);
            Creature amalgam = MakeMonster("TorchHeadAmalgam", 199, 0);
            AddPower(amalgam, "MinionPower", 1);
            AddPower(queen, "ChainsOfBindingPower", 1);
            CardModel bludgeon = Typed("Bludgeon", CardType.Attack);
            Player p = MakeCombatPlayer(200, 60, 75, 0, new List<CardModel> { bludgeon });
            CombatState cs = MakeCombatState(new List<Player> { p }, new List<Creature> { queen, amalgam });
            double onQueen = Act3GlorySemantics.ScorePlayAdjustment(cs, p, bludgeon, queen, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            double onAmalgam = Act3GlorySemantics.ScorePlayAdjustment(cs, p, bludgeon, amalgam, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            AssertGt(onQueen, onAmalgam, "T2.58 live QueenBoss board targets the Queen, not the amalgam");
            AssertLt(onAmalgam, 0.0, "T2.59 live amalgam chip is a negative play");

            // ---- TurretOperatorWeak: shield first ----
            Creature shieldC = MakeMonster("LivingShield", 55, 0);
            Creature turretC = MakeMonster("TurretOperator", 41, 0);
            AddPower(shieldC, "RampartPower", 25);
            SetAttackIntent(turretC, 3, 5);
            Player p2 = MakeCombatPlayer(201, 60, 75, 0, new List<CardModel>());
            CombatState cs2 = MakeCombatState(new List<Player> { p2 }, new List<Creature> { shieldC, turretC });
            double onTurret = Act3GlorySemantics.ScorePlayAdjustment(cs2, p2, bludgeon, turretC, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            double onShield = Act3GlorySemantics.ScorePlayAdjustment(cs2, p2, bludgeon, shieldC, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            AssertGt(onShield, onTurret, "T2.60 live TurretOperatorWeak board kills the shield first");
            double lethalTurret = Act3GlorySemantics.ScorePlayAdjustment(cs2, p2, bludgeon, turretC, Sim(3), 0.0, 45, 0, 1, 3, "BLUDGEON");
            AssertGt(lethalTurret, 0.0, "T2.61 a lethal TurretOperator burst is still taken");

            // ---- FabricatorNormal ----
            Creature fab = MakeMonster("Fabricator", 150, 0);
            Creature guard = MakeMonster("Guardbot", 20, 0);
            Creature zap = MakeMonster("Zapbot", 20, 0);
            AddPower(zap, "HighVoltagePower", 1);
            Player p3 = MakeCombatPlayer(202, 60, 75, 0, new List<CardModel>());
            CombatState cs3 = MakeCombatState(new List<Player> { p3 }, new List<Creature> { fab, guard, zap });
            double onFab = Act3GlorySemantics.ScorePlayAdjustment(cs3, p3, bludgeon, fab, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            double onGuard = Act3GlorySemantics.ScorePlayAdjustment(cs3, p3, bludgeon, guard, Sim(3), 0.0, 10, 0, 1, 3, "BLUDGEON");
            double onZapLethal = Act3GlorySemantics.ScorePlayAdjustment(cs3, p3, bludgeon, zap, Sim(3), 0.0, 22, 0, 1, 3, "BLUDGEON");
            AssertGt(onFab, onGuard, "T2.62 live Fabricator board focuses the Fabricator");
            AssertGt(onZapLethal, onGuard, "T2.63 a lethal Zapbot beats chipping Guardbot");

            // ---- TestSubjectBoss: Nemesis suppresses burst ----
            Creature subj = MakeMonster("TestSubject", 100, 0);
            AddPower(subj, "NemesisPower", 1);
            SetAttackIntent(subj, 20, 1);
            Player p4 = MakeCombatPlayer(203, 60, 75, 0, new List<CardModel>());
            CombatState cs4 = MakeCombatState(new List<Player> { p4 }, new List<Creature> { subj });
            double burst = Act3GlorySemantics.ScorePlayAdjustment(cs4, p4, bludgeon, subj, Sim(3), 0.0, 30, 0, 1, 3, "BLUDGEON");
            AssertLt(burst, 0.0, "T2.64 Nemesis/Intangible phase suppresses a heavy single hit");

            // ---- TestSubjectBoss: Enrage penalises filler Skills ----
            Creature subj2 = MakeMonster("TestSubject", 100, 0);
            AddPower(subj2, "EnragePower", 2);
            CardModel backflip = Typed("Backflip", CardType.Skill);
            Player p5 = MakeCombatPlayer(204, 60, 75, 0, new List<CardModel> { backflip });
            CombatState cs5 = MakeCombatState(new List<Player> { p5 }, new List<Creature> { subj2 });
            double skillAdj = Act3GlorySemantics.ScorePlayAdjustment(cs5, p5, backflip, null, Sim(3), 0.0, 0, 0, 1, 1, "BACKFLIP");
            AssertLt(skillAdj, -8.0, "T2.65 EnragePower: a filler Skill pays for the Strength it grants");

            // ---- AeonglassBoss: Withering filler penalty ----
            Creature aeon = MakeMonster("Aeonglass", 512, 0);
            AddPower(aeon, "WitheringPresencePower", 1);
            CardModel filler = Typed("Bludgeon", CardType.Attack);
            Player p6 = MakeCombatPlayer(205, 60, 75, 0, new List<CardModel> { filler });
            CombatState cs6 = MakeCombatState(new List<Player> { p6 }, new List<Creature> { aeon });
            var sim6 = Sim(3);
            sim6.SimCardsPlayedThisTurn = 5;
            double witherAdj = Act3GlorySemantics.ScorePlayAdjustment(cs6, p6, filler, aeon, sim6, 0.0, 3, 0, 1, 0, "STRIKE");
            AssertLt(witherAdj, -20.0, "T2.66 WitheringPresence: the 6th filler card is vetoed");

            // ---- ScrollsOfBiting: PaperCuts unblocked penalty ----
            Creature scroll = MakeMonster("ScrollOfBiting", 30, 0);
            AddPower(scroll, "PaperCutsPower", 1);
            SetAttackIntent(scroll, 10, 2);
            Player p7 = MakeCombatPlayer(206, 60, 75, 0, new List<CardModel>());
            CombatState cs7 = MakeCombatState(new List<Player> { p7 }, new List<Creature> { scroll });
            double paperAdj = Act3GlorySemantics.ScorePlayAdjustment(cs7, p7, bludgeon, scroll, Sim(3), 0.0, 12, 0, 1, 3, "BLUDGEON");
            AssertLt(paperAdj, 0.0, "T2.67 PaperCuts: taking unblocked hits costs permanent MaxHP");

            // ---- GlobeHead: Galvanic suicide veto ----
            Creature globe = MakeMonster("GlobeHead", 148, 0);
            AddPower(globe, "GalvanicPower", 2);
            CardModel powerCard = Typed("Corruption", CardType.Power);
            Player p8 = MakeCombatPlayer(207, 3, 75, 0, new List<CardModel> { powerCard });
            CombatState cs8 = MakeCombatState(new List<Player> { p8 }, new List<Creature> { globe });
            double galvAdj = Act3GlorySemantics.ScorePlayAdjustment(cs8, p8, powerCard, null, Sim(3), 0.0, 0, 0, 1, 3, "CORRUPTION");
            AssertLt(galvAdj, -900.0, "T2.68 GalvanicPower vetoes a lethal Power-card play");

            // ---- OwlMagistrate: Soar holds the burst ----
            Creature owl = MakeMonster("OwlMagistrate", 231, 0);
            AddPower(owl, "SoarPower", 50);
            Player p9 = MakeCombatPlayer(208, 60, 75, 0, new List<CardModel>());
            CombatState cs9 = MakeCombatState(new List<Player> { p9 }, new List<Creature> { owl });
            double soarAdj = Act3GlorySemantics.ScorePlayAdjustment(cs9, p9, bludgeon, owl, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            AssertLt(soarAdj, -5.0, "T2.69 SoarPower halves the burst, so the burst is held");

            // ---- DevotedSculptor: Ritual DPS race ----
            Creature sculptor = MakeMonster("DevotedSculptor", 162, 0);
            AddPower(sculptor, "RitualPower", 9);
            Player p10 = MakeCombatPlayer(209, 60, 75, 0, new List<CardModel>());
            CombatState cs10 = MakeCombatState(new List<Player> { p10 }, new List<Creature> { sculptor });
            double ritualAdj = Act3GlorySemantics.ScorePlayAdjustment(cs10, p10, bludgeon, sculptor, Sim(3), 0.0, 20, 0, 1, 3, "BLUDGEON");
            AssertGt(ritualAdj, 15.0, "T2.70 DevotedSculptor: +9 Str/turn makes damage urgent");

            // ---- TestSubject Adaptable phase gate on the real monster ----
            Creature subj3 = MakeMonster("TestSubject", 100, 0);
            AddPower(subj3, "AdaptablePower", 1);
            SetMonsterInt(subj3, "_respawns", 0);
            bool bdk, seb; double extra;
            LearnedValueStore.EvaluatePowerDeathImpact(null, subj3, null, out bdk, out seb, out extra);
            Assert(bdk, "T2.71 Adaptable phase 1 kill does not clear the board");
            SetMonsterInt(subj3, "_respawns", 2);
            LearnedValueStore.EvaluatePowerDeathImpact(null, subj3, null, out bdk, out seb, out extra);
            Assert(!bdk, "T2.72 Adaptable final phase kill DOES clear the board");
        }

        Console.WriteLine("========== RESULT: " + Passed + " passed / " + Failed + " failed ==========");
        return Failed == 0 ? 0 : 1;
    }

    /// <summary>SlipperyBridge scenario builder used by the loop regression.</summary>
    static int RunSlipperyBridge(int hp, int maxHp, int holdOnCount, int sameRepeat, out string reason)
    {
        EventDecisionContext opt0Ctx = SemCtx(hp, maxHp, maxHp);
        opt0Ctx.HoldOnCount = holdOnCount;
        opt0Ctx.SetDyn("HpLoss", hp);
        EventDecisionContext opt1Ctx = SemCtx(hp, maxHp, maxHp);
        opt1Ctx.HoldOnCount = holdOnCount;
        opt1Ctx.SetDyn("HpLoss", hp);

        var opts = new List<LocalDuoHost.EventOptionProbe>();
        // Option 0 = OVERCOME (the exit), option 1 = HOLD_ON_LOOP, both carrying the ".title"
        // suffix that used to normalise to "TITLE".
        opts.Add(Probe("SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.OVERCOME.title", false, opt0Ctx));
        opts.Add(Probe("SLIPPERY_BRIDGE.pages.HOLD_ON_6.options.HOLD_ON_LOOP.title", true, opt1Ctx));

        return LocalDuoHost.DecideEventOptionIndex("SLIPPERY_BRIDGE", opts,
            EventCtx(hp, maxHp, "SlipperyBridge", opt0Ctx), false, -1, 1, sameRepeat, out reason);
    }

    static EventOptionOutcome EventOptionOutcomeAt(string ev, string key, EventDecisionContext c)
    {
        return EventDecisionEvaluator.OutcomeFor(ev, key, c);
    }
}
