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
// Directive #5.169 - Acceptance unit suite
//   T1 (drafting):  BLAZE / COORDINATE are teammate-deck aware (no blind MP bonus)
//   T2 (combat):    BLAZE actually gets scheduled for an attack-oriented teammate
//   T3 (potions):   67-potion target resolution (attacker / class / self / danger)
//   T4 (beam):      potion conservation, survival exemption, ordering (Fortifier,
//                   Gigantification, Blessing of the Forge)
//   T5 (sim):       StepForward semantics for Ghost/Shackling/Doom/Brew/Ambergris
// ============================================================================
public static class Test5169Unit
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

    static PotionModel RealPotion(string typeName, Player owner)
    {
        Type t = TypeByName(typeof(PotionModel), typeName);
        PotionModel p = null;
        try { p = (PotionModel)Activator.CreateInstance(t, true); }
        catch { p = (PotionModel)FormatterServices.GetUninitializedObject(t); }
        // A canonical model refuses IsValidTarget; the live game always holds a mutable copy.
        try
        {
            MethodInfo m = p.GetType().GetMethod("ToMutable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m != null)
            {
                object mut = m.Invoke(p, null);
                if (mut != null) p = (PotionModel)mut;
            }
        }
        catch { }
        if (owner != null) SetFieldOrProp(p, "_owner", owner);
        return p;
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
        return MakePlayer(netId, energy, hp, maxHp, block, handCards, null, null);
    }

    static Player MakePlayer(ulong netId, int energy, int hp, int maxHp, int block, List<CardModel> handCards,
        List<PotionModel> potions, List<CardModel> deck)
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
        if (potions != null)
        {
            // Player.PotionSlots is backed by `_potionSlots` (List<PotionModel>); the property is
            // read-only, so the field is the only way to inject a belt in a unit test.
            SetFieldOrProp(p, "_potionSlots", potions);
            SetFieldOrProp(p, "<PotionSlots>k__BackingField", potions);
            SetFieldOrProp(p, "_canUseOrRemovePotions", true);
            SetFieldOrProp(p, "<CanUseOrRemovePotions>k__BackingField", true);
        }
        if (deck != null)
        {
            var pile = (MegaCrit.Sts2.Core.Entities.Cards.CardPile)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Entities.Cards.CardPile));
            SetFieldOrProp(pile, "_cards", deck);
            SetFieldOrProp(pile, "<Cards>k__BackingField", deck);
            SetFieldOrProp(p, "<Deck>k__BackingField", pile);
        }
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

    static MegaCrit.Sts2.Core.Runs.RunState MakeRunState(List<Player> players)
    {
        var rs = (MegaCrit.Sts2.Core.Runs.RunState)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Runs.RunState));
        SetFieldOrProp(rs, "<Players>k__BackingField", players);
        SetFieldOrProp(rs, "_players", players);
        return rs;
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

    static List<CardModel> ShivDeck()
    {
        // Multi-hit / Shiv Silent: the best Strength converter in the game.
        var d = new List<CardModel>();
        d.Add(RealCard("BladeDance"));
        d.Add(RealCard("BladeDance"));
        d.Add(RealCard("CloakAndDagger"));
        d.Add(RealCard("TwinStrike"));
        d.Add(RealCard("TwinStrike"));
        d.Add(RealCard("DaggerSpray"));
        d.Add(RealCard("DaggerSpray"));
        d.Add(RealCard("InfiniteBlades"));
        d.Add(RealCard("StrikeSilent"));
        d.Add(RealCard("DefendSilent"));
        return d;
    }

    static List<CardModel> OrbDefectDeck()
    {
        var d = new List<CardModel>();
        d.Add(RealCard("Zap"));
        d.Add(RealCard("Zap"));
        d.Add(RealCard("BallLightning"));
        d.Add(RealCard("BallLightning"));
        d.Add(RealCard("ColdSnap"));
        d.Add(RealCard("ColdSnap"));
        d.Add(RealCard("Glacier"));
        d.Add(RealCard("Glacier"));
        d.Add(RealCard("StrikeDefect"));
        d.Add(RealCard("StrikeDefect"));
        return d;
    }

    static List<CardModel> NecroOstyDeck()
    {
        var d = new List<CardModel>();
        d.Add(RealCard("Bodyguard"));
        d.Add(RealCard("Bodyguard"));
        d.Add(RealCard("Unleash"));
        d.Add(RealCard("Unleash"));
        d.Add(RealCard("Poke"));
        d.Add(RealCard("Poke"));
        d.Add(RealCard("SicEm"));
        d.Add(RealCard("SicEm"));
        d.Add(RealCard("DefendNecrobinder"));
        d.Add(RealCard("StrikeNecrobinder"));
        return d;
    }

    static List<NativePlannedAction> Plan(CombatState cs, Player p)
    {
        var engine = new NativeTacticalRlEngine();
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        List<NativePlannedAction> plan = null;
        try { plan = engine.DecideLiveDetailed(cs, p); }
        catch (Exception ex) { Console.WriteLine("  DecideLiveDetailed exception: " + ex.Message); }
        finally { NativeTacticalRlEngine.TestPlayableOverride = null; }
        return plan;
    }

    static string StepLabel(NativePlannedAction s)
    {
        if (s == null) return "(null)";
        if (s.PotionModel != null) return "POTION:" + (s.PotionModel.Id != null ? s.PotionModel.Id.ToString() : "?");
        if (s.CardModel != null && s.CardModel.Id != null) return s.CardModel.Id.Entry;
        return "(end turn)";
    }

    static string DescribePlan(List<NativePlannedAction> plan)
    {
        if (plan == null) return "(null)";
        var parts = new List<string>();
        for (int i = 0; i < plan.Count; i++) parts.Add(StepLabel(plan[i]));
        return string.Join(" -> ", parts.ToArray());
    }

    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.169 - Ally-Strength Drafting / 67 Potions / Beam");
        Console.WriteLine("=====================================================");

        Test01_DraftBlazeGate();
        Test02_DraftCoordinateGate();
        Test03_CombatBlazeScheduled();
        Test04_PotionTargetResolution();
        Test05_PotionConservationInNormalFight();
        Test06_FortifierSurvivalOrdering();
        Test07_GigantificationLethalBurst();
        Test08_BlessingOfTheForgeFirst();
        Test09_PotionSimulationSemantics();
        Test10_FullPotionCoverage();
        Test11_PotionOpportunityCostTiers();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.169 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }

    // ---------------- Task 1: teammate deck-aware drafting ----------------

    static void Test01_DraftBlazeGate()
    {
        Console.WriteLine("\n--- T01: BLAZE draft is teammate-deck aware ---");
        CardModel blaze = RealCard("Blaze");

        Player ironclad = MakeDraftPlayer("Ironclad", Deck("StrikeIronclad", "DefendIronclad", "Bash", "Inflame"));
        Player shivSilent = MakeDraftPlayer("Silent", ShivDeck());
        Player orbDefect = MakeDraftPlayer("Defect", OrbDefectDeck());

        double shivStr = LearnedValueStore.ComputeTeammateStrengthSynergy(shivSilent);
        double orbStr = LearnedValueStore.ComputeTeammateStrengthSynergy(orbDefect);
        Console.WriteLine(string.Format("  teammateStrScore: shivSilent={0:F2} orbDefect={1:F2}", shivStr, orbStr));
        Assert(shivStr >= 6.0, "Shiv Silent teammate scores as a strong Strength converter (>= 6)");
        Assert(orbStr < 4.0, "Orb Defect teammate scores as a weak Strength converter (< 4)");

        var rsShiv = MakeRunState(new List<Player> { ironclad, shivSilent });
        var rsOrb = MakeRunState(new List<Player> { ironclad, orbDefect });
        double sShiv = DeckSynergyEvaluator.ScoreCardDraft(blaze, ironclad, rsShiv);
        double sOrb = DeckSynergyEvaluator.ScoreCardDraft(blaze, ironclad, rsOrb);
        Console.WriteLine(string.Format("  BLAZE draft score: shiv={0:F1} orb={1:F1}", sShiv, sOrb));
        Assert(sShiv > sOrb + 40.0, "BLAZE is drafted far more eagerly with a Shiv Silent teammate");
    }

    static void Test02_DraftCoordinateGate()
    {
        Console.WriteLine("\n--- T02: COORDINATE draft is teammate-deck aware ---");
        CardModel coord = RealCard("Coordinate");

        Player ironclad = MakeDraftPlayer("Ironclad", Deck("StrikeIronclad", "DefendIronclad", "Bash"));
        Player shivSilent = MakeDraftPlayer("Silent", ShivDeck());
        Player ostyNecro = MakeDraftPlayer("Necrobinder", NecroOstyDeck());

        double necStr = LearnedValueStore.ComputeTeammateStrengthSynergy(ostyNecro);
        Console.WriteLine("  teammateStrScore: ostyNecro=" + necStr.ToString("F2"));
        Assert(necStr < 4.0, "Osty/Doom Necrobinder teammate scores as a weak Strength converter");

        var rsShiv = MakeRunState(new List<Player> { ironclad, shivSilent });
        var rsNecro = MakeRunState(new List<Player> { ironclad, ostyNecro });
        double sShiv = DeckSynergyEvaluator.ScoreCardDraft(coord, ironclad, rsShiv);
        double sNecro = DeckSynergyEvaluator.ScoreCardDraft(coord, ironclad, rsNecro);
        Console.WriteLine(string.Format("  COORDINATE draft score: shiv={0:F1} ostyNecro={1:F1}", sShiv, sNecro));
        Assert(sShiv > sNecro + 40.0, "COORDINATE is never blind-drafted next to an Osty Necrobinder");
    }

    // ---------------- Task 1: BLAZE combat execution ----------------

    static void Test03_CombatBlazeScheduled()
    {
        Console.WriteLine("\n--- T03: beam schedules BLAZE on an attack-oriented teammate ---");
        CardModel blaze = RealCard("Blaze");
        blaze = RealCard("Blaze");
        SetModelId(blaze, "BLAZE");
        SetCardEnergyCost(blaze, 1);
        CardModel strike = RealCard("StrikeIronclad");
        SetModelId(strike, "STRIKE_IRONCLAD");
        SetCardEnergyCost(strike, 1);
        CardModel defend = RealCard("DefendIronclad");
        SetModelId(defend, "DEFEND_IRONCLAD");
        SetCardEnergyCost(defend, 1);

        var hand = new List<CardModel> { blaze, strike, defend };
        Player p1 = MakePlayer(1, 3, 70, 80, 0, hand, null, Deck("StrikeIronclad", "DefendIronclad", "Blaze"));
        Player ally = MakePlayer(2, 3, 70, 80, 0, new List<CardModel>(), null, ShivDeck());
        var enemy = MakeCreature(220, 220, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(9));
        var cs = MakeCombatState(new List<Player> { p1, ally }, new List<Creature> { enemy });

        double blazeScore = LearnedValueStore.ScoreCombatCardPlay(cs, p1, blaze, ally.Creature, null);
        double strikeScore = LearnedValueStore.ScoreCombatCardPlay(cs, p1, strike, enemy, null);
        Console.WriteLine(string.Format("  single-card: BLAZE={0:F1} Strike={1:F1}", blazeScore, strikeScore));
        Assert(blazeScore > strikeScore, "BLAZE outscores a plain Strike next to a Shiv teammate");

        var plan = Plan(cs, p1);
        Console.WriteLine("  plan: " + DescribePlan(plan));
        bool hasBlaze = false;
        if (plan != null)
        {
            for (int i = 0; i < plan.Count; i++)
            {
                if (plan[i] != null && plan[i].CardModel != null && plan[i].CardModel.Id != null
                    && plan[i].CardModel.Id.Entry.ToUpperInvariant().Contains("BLAZE")) hasBlaze = true;
            }
        }
        Assert(hasBlaze, "beam search actually schedules BLAZE instead of skipping it");
    }

    // ---------------- Task 2: potion target resolution ----------------

    static void Test04_PotionTargetResolution()
    {
        Console.WriteLine("\n--- T04: potion targeting (attacker / class / self / danger) ---");

        // --- AnyEnemy: the debuff must land on the biggest ATTACKER, not the low-HP bystander.
        Player p1 = MakePlayer(1, 3, 60, 80, 0, new List<CardModel>());
        Player ally = MakePlayer(2, 3, 60, 80, 0, new List<CardModel>());
        var weakling = MakeCreature(6, 30, 0, CombatSide.Enemy);
        SetIntent(weakling, new BuffIntent());
        var brute = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(brute, new SingleAttackIntent(24));
        var cs = MakeCombatState(new List<Player> { p1, ally }, new List<Creature> { weakling, brute });

        Creature tgt;
        PotionModel weak = RealPotion("WeakPotion", p1);
        bool ok = LearnedValueStore.ResolvePotionTarget(cs, p1, weak, out tgt);
        Console.WriteLine("  WeakPotion target = " + (ok && tgt != null ? "hp=" + tgt.CurrentHp : "none"));
        Assert(ok && tgt == brute, "WeakPotion targets the highest-damage attacker");

        PotionModel beetle = RealPotion("BeetleJuice", p1);
        ok = LearnedValueStore.ResolvePotionTarget(cs, p1, beetle, out tgt);
        Assert(ok && tgt == brute, "BeetleJuice targets the heaviest attacker");

        PotionModel fire = RealPotion("FirePotion", p1);
        ok = LearnedValueStore.ResolvePotionTarget(cs, p1, fire, out tgt);
        Assert(ok && tgt == weakling, "FirePotion finishes the body that dies to its 20 damage");

        // --- AnyPlayer: resource potions stay on the acting player.
        PotionModel energy = RealPotion("EnergyPotion", p1);
        ok = LearnedValueStore.ResolvePotionTarget(cs, p1, energy, out tgt);
        Assert(ok && tgt == p1.Creature, "EnergyPotion targets the acting player, not the low-HP ally");

        // --- Class-locked: Focus goes to the Defect even when the actor is not one.
        Player ironclad = MakePlayer(3, 3, 80, 80, 0, new List<CardModel>());
        Player defect = MakeDraftPlayer("Defect", OrbDefectDeck());
        var defectCr = MakeCreature(50, 70, 0, CombatSide.Player);
        SetFieldOrProp(defect, "<Creature>k__BackingField", defectCr);
        SetFieldOrProp(defectCr, "<Player>k__BackingField", defect);
        var cs2 = MakeCombatState(new List<Player> { ironclad, defect }, new List<Creature> { brute });

        PotionModel focus = RealPotion("FocusPotion", ironclad);
        ok = LearnedValueStore.ResolvePotionTarget(cs2, ironclad, focus, out tgt);
        Console.WriteLine("  FocusPotion target = " + (ok && tgt != null ? (tgt == brute ? "brute" : "other") : "none"));
        Assert(ok && tgt == defectCr, "FocusPotion targets the Defect, not the Ironclad caster");

        Player necro = MakeDraftPlayer("Necrobinder", NecroOstyDeck());
        var necroCr = MakeCreature(50, 70, 0, CombatSide.Player);
        SetFieldOrProp(necro, "<Creature>k__BackingField", necroCr);
        SetFieldOrProp(necroCr, "<Player>k__BackingField", necro);
        var cs3 = MakeCombatState(new List<Player> { ironclad, necro }, new List<Creature> { brute });
        PotionModel brew = RealPotion("BoneBrew", ironclad);
        ok = LearnedValueStore.ResolvePotionTarget(cs3, ironclad, brew, out tgt);
        Assert(ok && tgt == necroCr, "BoneBrew targets the Necrobinder (Osty owner)");

        // --- StrengthPotion belongs on the Strength converter, not the caster.
        Player shivAlly = MakeDraftPlayer("Silent", ShivDeck());
        var shivCr = MakeCreature(60, 70, 0, CombatSide.Player);
        SetFieldOrProp(shivAlly, "<Creature>k__BackingField", shivCr);
        SetFieldOrProp(shivCr, "<Player>k__BackingField", shivAlly);
        var cs4 = MakeCombatState(new List<Player> { defect, shivAlly }, new List<Creature> { brute });
        PotionModel strPot = RealPotion("StrengthPotion", defect);
        ok = LearnedValueStore.ResolvePotionTarget(cs4, defect, strPot, out tgt);
        Console.WriteLine("  StrengthPotion target = " + (ok && tgt != null ? (tgt == brute ? "brute" : "other") : "none"));
        Assert(ok && tgt == shivCr, "StrengthPotion targets the multi-hit teammate, not the Orb Defect");
    }

    // ---------------- Task 3: potion-in-beam-search ----------------

    static void Test05_PotionConservationInNormalFight()
    {
        Console.WriteLine("\n--- T05: normal fight conserves potions (cards already survive) ---");
        CardModel d1 = RealCard("DefendIronclad");
        SetModelId(d1, "DEFEND_IRONCLAD");
        SetCardEnergyCost(d1, 1);
        CardModel d2 = RealCard("DefendIronclad");
        SetModelId(d2, "DEFEND_IRONCLAD");
        SetCardEnergyCost(d2, 1);
        Player p = MakePlayer(1, 3, 60, 80, 0, new List<CardModel> { d1, d2 });
        var blockPot = RealPotion("BlockPotion", p);
        SetFieldOrProp(p, "_potionSlots", new List<PotionModel> { blockPot });
        SetFieldOrProp(p, "_canUseOrRemovePotions", true);
        var enemy = MakeCreature(70, 70, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(8));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var plan = Plan(cs, p);
        Console.WriteLine("  plan: " + DescribePlan(plan));
        bool usedPotion = false;
        if (plan != null)
        {
            for (int i = 0; i < plan.Count; i++) if (plan[i] != null && plan[i].PotionModel != null) usedPotion = true;
        }
        Assert(!usedPotion, "BlockPotion is conserved when two Defends already cover the turn");
    }

    static void Test06_FortifierSurvivalOrdering()
    {
        Console.WriteLine("\n--- T06: Defend -> Fortifier is the only surviving line ---");
        CardModel defend = RealCard("DefendIronclad");
        SetModelId(defend, "DEFEND_IRONCLAD");
        SetCardEnergyCost(defend, 1);
        Player p = MakePlayer(1, 2, 15, 80, 0, new List<CardModel> { defend });
        var fortifier = RealPotion("Fortifier", p);
        SetFieldOrProp(p, "_potionSlots", new List<PotionModel> { fortifier });
        SetFieldOrProp(p, "_canUseOrRemovePotions", true);
        var enemy = MakeCreature(90, 90, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(28));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        var plan = Plan(cs, p);
        Console.WriteLine("  plan: " + DescribePlan(plan));
        int defendIdx = -1, fortIdx = -1;
        if (plan != null)
        {
            for (int i = 0; i < plan.Count; i++)
            {
                var s = plan[i];
                if (s == null) continue;
                if (s.CardModel != null && s.CardModel.Id != null && s.CardModel.Id.Entry.ToUpperInvariant().Contains("DEFEND") && defendIdx < 0) defendIdx = i;
                if (s.PotionModel != null && s.PotionModel.Id != null && s.PotionModel.Id.ToString().ToUpperInvariant().Contains("FORTIFIER") && fortIdx < 0) fortIdx = i;
            }
        }
        Assert(fortIdx >= 0, "Fortifier is spent when it is the only way to survive");
        Assert(fortIdx >= 0 && defendIdx >= 0 && defendIdx < fortIdx,
            "Fortifier is ordered AFTER the Defend (tripling real block)");
    }

    static void Test07_GigantificationLethalBurst()
    {
        Console.WriteLine("\n--- T07: GigantificationPotion -> Bludgeon kills ---");
        CardModel bludgeon = RealCard("Bludgeon");
        SetModelId(bludgeon, "BLUDGEON");
        SetCardEnergyCost(bludgeon, 3);
        Player p = MakePlayer(1, 3, 60, 80, 0, new List<CardModel> { bludgeon });
        var giga = RealPotion("GigantificationPotion", p);
        SetFieldOrProp(p, "_potionSlots", new List<PotionModel> { giga });
        SetFieldOrProp(p, "_canUseOrRemovePotions", true);
        var boss = MakeCreature(90, 90, 0, CombatSide.Enemy);
        SetIntent(boss, new SingleAttackIntent(30));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { boss });

        // Boss-tier pricing: the belt is meant to be emptied here.
        NativeTacticalRlEngine.TestPotionRoomTier = 2;
        var plan = Plan(cs, p);
        NativeTacticalRlEngine.TestPotionRoomTier = -1;
        Console.WriteLine("  plan: " + DescribePlan(plan));
        bool gigaFirst = plan != null && plan.Count > 0 && plan[0] != null && plan[0].PotionModel != null
            && plan[0].PotionModel.Id.ToString().ToUpperInvariant().Contains("GIGANTIFICATION");
        bool bludgeonNext = plan != null && plan.Count > 1 && plan[1] != null && plan[1].CardModel != null
            && plan[1].CardModel.Id.Entry.ToUpperInvariant().Contains("BLUDGEON");
        Assert(gigaFirst && bludgeonNext, "beam orders Gigantification -> Bludgeon (96 damage into a 90 HP boss)");
    }

    static void Test08_BlessingOfTheForgeFirst()
    {
        Console.WriteLine("\n--- T08: BlessingOfTheForge is played FIRST ---");
        CardModel s1 = RealCard("StrikeIronclad");
        SetModelId(s1, "STRIKE_IRONCLAD");
        SetCardEnergyCost(s1, 1);
        CardModel s2 = RealCard("StrikeIronclad");
        SetModelId(s2, "STRIKE_IRONCLAD");
        SetCardEnergyCost(s2, 1);
        CardModel s3 = RealCard("StrikeIronclad");
        SetModelId(s3, "STRIKE_IRONCLAD");
        SetCardEnergyCost(s3, 1);
        Player p = MakePlayer(1, 3, 60, 80, 0, new List<CardModel> { s1, s2, s3 });
        var bless = RealPotion("BlessingOfTheForge", p);
        SetFieldOrProp(p, "_potionSlots", new List<PotionModel> { bless });
        SetFieldOrProp(p, "_canUseOrRemovePotions", true);
        var enemy = MakeCreature(200, 200, 0, CombatSide.Enemy);
        SetIntent(enemy, new SingleAttackIntent(6));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { enemy });

        NativeTacticalRlEngine.TestPotionRoomTier = 2;
        var plan = Plan(cs, p);
        NativeTacticalRlEngine.TestPotionRoomTier = -1;
        Console.WriteLine("  plan: " + DescribePlan(plan));
        bool blessFirst = plan != null && plan.Count > 0 && plan[0] != null && plan[0].PotionModel != null
            && plan[0].PotionModel.Id.ToString().ToUpperInvariant().Contains("BLESSING_OF_THE_FORGE");
        Assert(blessFirst, "BlessingOfTheForge resolves before any unupgraded card is played");
    }

    // ---------------- Task 2: full 67-potion coverage ----------------

    static void Test10_FullPotionCoverage()
    {
        Console.WriteLine("\n--- T10: full sts2 potion roster is classified ---");
        Type[] types;
        try { types = typeof(PotionModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }

        var subs = new List<Type>();
        foreach (var t in types)
        {
            if (t == null || !t.IsClass || t.IsAbstract) continue;
            if (!typeof(PotionModel).IsAssignableFrom(t)) continue;
            subs.Add(t);
        }
        Console.WriteLine("  PotionModel subclasses = " + subs.Count);

        int playable = 0;
        var unknown = new List<string>();
        var empty = new List<string>();
        foreach (var t in subs)
        {
            PotionModel p = null;
            try { p = (PotionModel)Activator.CreateInstance(t, true); } catch { }
            string id = "";
            try { id = p != null && p.Id != null ? p.Id.ToString() : ""; } catch { }
            var info = PotionClassifier.ClassifyById(id);
            if (info.NonPlayable) continue;
            playable++;
            if (!info.Known)
            {
                unknown.Add(t.Name + "/" + id);
                continue;
            }
            bool hasEffect = info.Damage > 0 || info.Block > 0 || info.NextTurnBlock > 0 || info.TriplesCurrentBlock
                || info.GrantsIntangible || info.BufferStacks > 0 || info.Plating > 0 || info.Thorns > 0
                || info.Regen > 0 || info.PermStrength != 0 || info.TempStrength != 0 || info.PermDex != 0
                || info.TempDex != 0 || info.Focus > 0 || info.OrbSlots > 0 || info.FillsDarkOrbs
                || info.Ritual > 0 || info.Energy > 0 || info.DrawCards > 0 || info.RandomCards > 0
                || info.UpgradesHand || info.DoublesNextCard || info.TriplesNextAttack || info.FreeCardStacks > 0
                || info.TutorsFromDraw || info.ReturnsFromDiscard || info.RetainsHand || info.ReplaysStrikes
                || info.FillsPotionSlots || info.Stars > 0 || info.Forge > 0 || info.Aim > 0 || info.Doom > 0
                || info.Poison > 0 || info.EnemyStrengthLoss > 0 || info.EnemyDamageDecreasePercent > 0
                || info.WeakStacks > 0 || info.VulnerableStacks > 0 || info.Summon > 0 || info.HealPercent > 0
                || info.MaxHp > 0 || info.GrantsExtraTurn || info.Automatic || info.KeepForShop;
            if (!hasEffect) empty.Add(t.Name + "/" + id);
        }
        Console.WriteLine("  playable potions = " + playable + ", unknown = " + unknown.Count + ", no-effect = " + empty.Count);
        if (unknown.Count > 0) Console.WriteLine("    unknown: " + string.Join(", ", unknown.ToArray()));
        if (empty.Count > 0) Console.WriteLine("    no-effect: " + string.Join(", ", empty.ToArray()));
        Assert(playable == 67, "exactly 67 playable potions (got " + playable + ")");
        Assert(unknown.Count == 0, "no potion id falls through the classifier");
        Assert(empty.Count == 0, "every potion has at least one modelled effect");
    }

    static void Test11_PotionOpportunityCostTiers()
    {
        Console.WriteLine("\n--- T11: potion conservation cost tiers ---");
        Player p = MakePlayer(1, 3, 40, 80, 0, new List<CardModel>());

        PotionModel fire = RealPotion("FirePotion", p);        // Common
        PotionModel giga = RealPotion("GigantificationPotion", p); // Rare
        PotionModel ambergris = RealPotion("Ambergris", p);    // Event

        double fireNormal = PotionClassifier.GetPotionOpportunityCost(fire, false, false, 0.5, 1, false);
        double fireElite = PotionClassifier.GetPotionOpportunityCost(fire, false, true, 0.5, 1, false);
        double fireBoss = PotionClassifier.GetPotionOpportunityCost(fire, true, false, 0.5, 1, false);
        Console.WriteLine(string.Format("  FirePotion cost: normal={0:F1} elite={1:F1} boss={2:F1}", fireNormal, fireElite, fireBoss));
        Assert(fireNormal > fireElite && fireElite > fireBoss, "Common potion cost drops from normal -> elite -> boss");

        double gigaNormal = PotionClassifier.GetPotionOpportunityCost(giga, false, false, 0.5, 1, false);
        double ambNormal = PotionClassifier.GetPotionOpportunityCost(ambergris, false, false, 0.8, 1, false);
        Console.WriteLine(string.Format("  Rare={0:F1} Event={1:F1} (normal)", gigaNormal, ambNormal));
        Assert(gigaNormal > fireNormal, "Rare potions are worth more than Common ones");
        Assert(ambNormal >= 140.0, "Ambergris is priced as a run-saving Event potion");

        double fullBelt = PotionClassifier.GetPotionOpportunityCost(fire, false, false, 0.5, 0, false);
        Assert(fullBelt < fireNormal, "a completely full belt lowers the conservation cost");
        double lastStand = PotionClassifier.GetPotionOpportunityCost(fire, false, false, 0.5, 1, true);
        Assert(lastStand == 0.0, "Last Stand waives the potion cost entirely");
    }


    static void Test09_PotionSimulationSemantics()
    {
        Console.WriteLine("\n--- T09: StepForward semantics (Ghost/Shackling/Doom/Brew/Ambergris) ---");
        Player p = MakePlayer(1, 3, 40, 80, 0, new List<CardModel>());
        var e1 = MakeCreature(60, 60, 0, CombatSide.Enemy);
        SetIntent(e1, new SingleAttackIntent(18));
        var e2 = MakeCreature(50, 50, 0, CombatSide.Enemy);
        SetIntent(e2, new SingleAttackIntent(12));
        var cs = MakeCombatState(new List<Player> { p }, new List<Creature> { e1, e2 });

        PotionModel ghost = RealPotion("GhostInAJar", p);
        var s1 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = ghost,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        Assert(s1.SimActorIntangible, "GhostInAJar sets SimActorIntangible");

        PotionModel shackling = RealPotion("ShacklingPotion", p);
        var s2 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = shackling,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        int strDelta = 0;
        foreach (var kv in s2.SimEnemyStrengthDelta) strDelta += kv.Value;
        Assert(strDelta <= -14, "ShacklingPotion applies -7 Strength to ALL enemies (total " + strDelta + ")");

        PotionModel doom = RealPotion("PotionOfDoom", p);
        var s3 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = doom,
            TargetCreature = e1,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        Assert(s3.SimDoomAdded.ContainsKey(e1) && s3.SimDoomAdded[e1] >= 33, "PotionOfDoom banks 33 Doom on the target");

        PotionModel brew = RealPotion("BoneBrew", p);
        var s4 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = brew,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        Assert(s4.SimOstyAlive && s4.SimOstyHp >= 15, "BoneBrew summons a 15 HP Osty");

        PotionModel ambergris = RealPotion("Ambergris", p);
        var s5 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = ambergris,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        Assert(s5.SimExtraTurn, "Ambergris grants the extra turn");
        Assert(s5.SimPotionOpportunityCost > 0.0, "every spent potion accumulates an opportunity cost");

        PotionModel fort = RealPotion("Fortifier", p);
        var preBlock = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 5 };
        var s6 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = fort,
            Action = new EngineAction { Kind = "use_potion" }
        }, preBlock);
        Assert(s6.SimActorBlock == 15, "Fortifier triples existing Block (5 -> 15), got " + s6.SimActorBlock);

        PotionModel fire = RealPotion("FirePotion", p);
        var s7 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = fire,
            TargetCreature = e1,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay());
        Assert(s7.SimExtraDamage.ContainsKey(e1) && s7.SimExtraDamage[e1] == 20, "FirePotion deals exactly 20 to its target");

        PotionModel energy = RealPotion("EnergyPotion", p);
        var s8 = NativeTacticalRlEngine.AdvanceSimState(cs, p, new NativePlannedAction
        {
            PotionModel = energy,
            Action = new EngineAction { Kind = "use_potion" }
        }, new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 });
        Assert(s8.SimEnergy == 3, "EnergyPotion grants +2 Energy (1 -> 3), got " + s8.SimEnergy);
    }
}
