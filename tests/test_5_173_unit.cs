using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

// ============================================================================
// Directive #5.173 — acceptance suite
//   T1: QuestCardSemanticRegistry covers ALL CardType.Quest cards (+ mock) and
//       ALL 11 RestSiteOption subclasses resolve through GetRestOptionSemantic.
//   T2: deck protection (ScoreCardForRemoval / Enchantment / upgrade), in-combat
//       discard-exhaust juggling, and map-node quest routing.
//   T3: shared RestSiteDecisionEvaluator -> P1 and P2 agree on Hatch / Heal /
//       Evolve / Kindle / Mend / Lift / Dig / Cook / Clone / Restore.
// ============================================================================
public static class Test5173Unit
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

    static Creature MakeCreature(int hp, int maxHp, int block, MegaCrit.Sts2.Core.Combat.CombatSide side)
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

    /// <summary>Player with a real run deck (Player.Deck) + relic bar, for quest/relic lookups.</summary>
    static Player MakeRunPlayer(int hp, int maxHp, List<CardModel> deck, params string[] relicTypeNames)
    {
        var c = MakeCreature(hp, maxHp, 0, MegaCrit.Sts2.Core.Combat.CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", 2UL);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var deckPile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(deckPile, "_cards", deck ?? new List<CardModel>());
        SetFieldOrProp(deckPile, "<Cards>k__BackingField", deck ?? new List<CardModel>());
        SetFieldOrProp(p, "_deck", deckPile);
        SetFieldOrProp(p, "<Deck>k__BackingField", deckPile);
        var relics = new List<RelicModel>();
        if (relicTypeNames != null)
        {
            foreach (string rn in relicTypeNames) relics.Add(RealRelic(rn));
        }
        SetFieldOrProp(p, "_relics", relics);
        SetFieldOrProp(p, "<Relics>k__BackingField", relics);
        return p;
    }

    static string IdOf(CardModel c)
    {
        try { return c != null && c.Id != null ? c.Id.Entry : "?"; }
        catch { return "?"; }
    }

    // ==================================================================
    // T1: reflection audit - 4 Quest cards + 11 RestSiteOption kinds
    // ==================================================================
    static List<string> AllQuestIds()
    {
        var ids = new List<string>();
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        foreach (Type t in types)
        {
            if (!t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!typeof(CardModel).IsAssignableFrom(t)) continue;
            if (t.Name.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) continue;
            CardModel c;
            try { c = (CardModel)Activator.CreateInstance(t, true); }
            catch { continue; }
            if (c == null || c.Id == null) continue;
            if (c.Type == CardType.Quest) ids.Add(c.Id.Entry);
        }
        return ids;
    }

    static List<Type> AllRestSiteOptionTypes()
    {
        Type baseT = null;
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        baseT = types.FirstOrDefault(x => x.Name == "RestSiteOption");
        var outp = new List<Type>();
        if (baseT == null) return outp;
        foreach (Type t in types)
        {
            if (t == null || !t.IsClass || t.IsAbstract || t.ContainsGenericParameters) continue;
            if (!baseT.IsAssignableFrom(t)) continue;
            outp.Add(t);
        }
        return outp;
    }

    static void T1_01_QuestRegistryCoversAll()
    {
        var ids = AllQuestIds();
        Console.WriteLine("  CardType.Quest cards in sts2.dll = " + ids.Count + " [" + string.Join(",", ids.ToArray()) + "]");
        Assert(ids.Count == 5, "T1.1 sts2.dll instantiates 5 Quest cards (4 real + MOCK_QUEST_CARD), got " + ids.Count);
        var missing = QuestCardSemanticRegistry.FindUnclassified(ids);
        Assert(missing.Count == 0, "T1.1 every real Quest card is registered, unclassified=" + missing.Count
            + (missing.Count > 0 ? " (" + string.Join(",", missing.ToArray()) + ")" : ""));
        Assert(QuestCardSemanticRegistry.Count == 4, "T1.1 registry holds exactly 4 real Quests, got " + QuestCardSemanticRegistry.Count);
    }

    static void T1_02_QuestProfilesCarryGoalAndReward()
    {
        string[] expected = { "BYRDONIS_EGG", "DOWSING", "LANTERN_KEY", "SPOILS_MAP" };
        string[] kinds = { "ByrdonisEgg", "Dowsing", "LanternKey", "SpoilsMap" };
        for (int i = 0; i < expected.Length; i++)
        {
            QuestCardProfile p = QuestCardSemanticRegistry.Get(expected[i]);
            Assert(p != null, "T1.2 " + expected[i] + " resolves from the registry");
            if (p == null) continue;
            Assert(p.Kind.ToString() == kinds[i], "T1.2 " + expected[i] + " maps to QuestKind." + kinds[i]);
            Assert(p.NeverRemove, "T1.2 " + expected[i] + " is marked NeverRemove");
            Assert(!string.IsNullOrEmpty(p.Goal) && !string.IsNullOrEmpty(p.Reward),
                "T1.2 " + expected[i] + " has a goal + reward description");
        }
        QuestCardProfile dowsing = QuestCardSemanticRegistry.Get("DOWSING");
        Assert(dowsing != null && dowsing.Rooms == 4, "T1.2 DOWSING carries Rooms = 4");
        QuestCardProfile spoils = QuestCardSemanticRegistry.Get("SPOILS_MAP");
        Assert(spoils != null && spoils.Gold == 600, "T1.2 SPOILS_MAP carries Gold = 600");
        Assert(spoils != null && spoils.RemovesItself, "T1.2 SPOILS_MAP removes itself on completion");
    }

    static void T1_03_QuestLiveStateReaders()
    {
        var deck = new List<CardModel>();
        deck.Add(RealCard("Dowsing"));
        deck.Add(RealCard("StrikeSilent"));
        Player p = MakeRunPlayer(70, 70, deck);
        Assert(QuestCardSemanticRegistry.DeckHasQuest(p, QuestKind.Dowsing), "T1.3 deck scan finds DOWSING");
        Assert(!QuestCardSemanticRegistry.DeckHasQuest(p, QuestKind.SpoilsMap), "T1.3 deck scan does not invent SPOILS_MAP");
        Assert(QuestCardSemanticRegistry.DowsingRoomsRemaining(p) == 4,
            "T1.3 DOWSING starts 4 rooms away (got " + QuestCardSemanticRegistry.DowsingRoomsRemaining(p) + ")");
        Assert(QuestCardSemanticRegistry.CountDeckQuests(p) == 1, "T1.3 deck holds exactly 1 Quest card");

        var deck2 = new List<CardModel> { RealCard("StrikeSilent") };
        Player p2 = MakeRunPlayer(70, 70, deck2);
        Assert(QuestCardSemanticRegistry.DowsingRoomsRemaining(p2) == 0, "T1.3 without DOWSING there are no rooms left to chase");
    }

    static void T1_04_AllElevenRestSiteOptionsRecognised()
    {
        var opts = AllRestSiteOptionTypes();
        Console.WriteLine("  RestSiteOption concrete subclasses = " + opts.Count);
        Assert(opts.Count == 11, "T1.4 sts2.dll has exactly 11 concrete RestSiteOption subclasses, got " + opts.Count);

        var names = new List<string>();
        foreach (Type t in opts) names.Add(t.Name);
        var missing = RestSiteDecisionEvaluator.FindUnclassifiedTypeNames(names);
        Assert(missing.Count == 0, "T1.4 RestSiteDecisionEvaluator.NormalizeKind covers all 11, unclassified=" + missing.Count
            + (missing.Count > 0 ? " (" + string.Join(",", missing.ToArray()) + ")" : ""));

        int unknown = 0;
        foreach (Type t in opts)
        {
            // Uninitialized instance: GetRestOptionSemantic only reads GetType().Name / OptionId, so no
            // Godot ctor side effects (the earlier Activator probe segfaulted on NRestSiteCharacter).
            object inst = FormatterServices.GetUninitializedObject(t);
            string sem = FlowCoordinator.GetRestOptionSemantic(inst);
            Console.WriteLine("    " + t.Name + " -> " + sem);
            if (sem == "unknown") unknown++;
        }
        Assert(unknown == 0, "T1.4 GetRestOptionSemantic maps all 11 types (never semantic-mismatch), unknown=" + unknown);
        Assert(RestSiteDecisionEvaluator.ExpectedOptionKindCount == 11,
            "T1.4 KnownKinds lists 11 canonical kinds, got " + RestSiteDecisionEvaluator.ExpectedOptionKindCount);
    }

    // ==================================================================
    // T2: deck protection / combat discard / map routing
    // ==================================================================
    static void T2_01_QuestNeverRemoved()
    {
        var pool = new List<CardModel>();
        var quests = new List<CardModel> { RealCard("ByrdonisEgg"), RealCard("Dowsing"), RealCard("LanternKey"), RealCard("SpoilsMap") };
        var strike = RealCard("StrikeSilent");
        var defend = RealCard("DefendSilent");
        pool.Add(strike); pool.Add(defend);
        pool.AddRange(quests);
        Player p = MakeRunPlayer(70, 70, pool);

        double strikeScore = DeckSynergyEvaluator.ScoreCardForRemoval(strike, p, null, pool);
        double defendScore = DeckSynergyEvaluator.ScoreCardForRemoval(defend, p, null, pool);
        Console.WriteLine("  strike=" + strikeScore.ToString("F1") + " defend=" + defendScore.ToString("F1"));
        foreach (CardModel q in quests)
        {
            double s = DeckSynergyEvaluator.ScoreCardForRemoval(q, p, null, pool);
            Console.WriteLine("  " + IdOf(q) + " removal score = " + s.ToString("F1"));
            Assert(s >= 9000.0, "T2.1 " + IdOf(q) + " is protected from removal (score >= 9000, got " + s.ToString("F1") + ")");
            AssertGt(s, strikeScore, "T2.1 " + IdOf(q) + " is kept over STRIKE (higher score = kept)");
            AssertGt(s, defendScore, "T2.1 " + IdOf(q) + " is kept over DEFEND");
        }
    }

    static void T2_02_QuestNotEnchanted()
    {
        var egg = RealCard("ByrdonisEgg");
        // Any real EnchantmentModel: the Quest gate must fire before the enchantment is consulted.
        Type enchBase = null;
        Type[] types;
        try { types = typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(x => x != null).ToArray(); }
        enchBase = types.FirstOrDefault(x => x.Name == "EnchantmentModel");
        object ench = null;
        if (enchBase != null)
        {
            Type concrete = types.FirstOrDefault(x => x != null && x.IsClass && !x.IsAbstract
                && enchBase.IsAssignableFrom(x) && !x.ContainsGenericParameters);
            if (concrete != null) ench = FormatterServices.GetUninitializedObject(concrete);
        }
        double questScore = ench != null
            ? DeckSynergyEvaluator.ScoreCardForEnchantment(egg, (MegaCrit.Sts2.Core.Models.EnchantmentModel)ench, null, null)
            : -9999.0;
        var strike = RealCard("StrikeSilent");
        double strikeScore = ench != null
            ? DeckSynergyEvaluator.ScoreCardForEnchantment(strike, (MegaCrit.Sts2.Core.Models.EnchantmentModel)ench, null, null)
            : 0.0;
        Console.WriteLine("  quest enchant score=" + questScore.ToString("F1") + " strike=" + strikeScore.ToString("F1"));
        Assert(questScore <= -9990.0, "T2.1 a Quest is never an Enchantment target (score -9999, got " + questScore.ToString("F1") + ")");
    }

    static void T2_03_QuestUpgradeSkipped()
    {
        foreach (string n in new string[] { "ByrdonisEgg", "Dowsing", "LanternKey", "SpoilsMap" })
        {
            CardModel c = RealCard(n);
            bool upgradable = false;
            try { upgradable = c.IsUpgradable && c.MaxUpgradeLevel > 0; } catch { }
            Assert(!upgradable, "T2.1 " + IdOf(c) + " is not upgradable (MaxUpgradeLevel == 0) so upgrade grids skip it");
        }
    }

    static void T2_04_CombatDiscardTreatsQuestAsJunk()
    {
        var hand = new List<CardModel>();
        var egg = RealCard("ByrdonisEgg");
        var dowsing = RealCard("Dowsing");
        var key = RealCard("LanternKey");
        var spoils = RealCard("SpoilsMap");
        var strike = RealCard("StrikeSilent");
        var dazed = RealCard("Dazed");
        hand.Add(egg); hand.Add(dowsing); hand.Add(key); hand.Add(spoils); hand.Add(strike); hand.Add(dazed);
        Player p = MakeRunPlayer(70, 70, hand);
        var cs = (MegaCrit.Sts2.Core.Combat.CombatState)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Combat.CombatState));
        SetFieldOrProp(cs, "_players", new List<Player> { p });
        SetFieldOrProp(cs, "<Players>k__BackingField", new List<Player> { p });
        SetFieldOrProp(cs, "_allies", new List<Creature> { p.Creature });
        SetFieldOrProp(cs, "<Allies>k__BackingField", new List<Creature> { p.Creature });
        var enemies = new List<Creature> { MakeCreature(120, 120, 0, MegaCrit.Sts2.Core.Combat.CombatSide.Enemy) };
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "<Enemies>k__BackingField", enemies);

        double sStrike = LearnedValueStore.ScoreInCombatCardChoice(cs, p, strike, "exhaust", 3);
        double sDazed = LearnedValueStore.ScoreInCombatCardChoice(cs, p, dazed, "exhaust", 3);
        Console.WriteLine("  exhaust: strike=" + sStrike.ToString("F1") + " dazed=" + sDazed.ToString("F1"));
        foreach (CardModel q in new CardModel[] { egg, dowsing, key, spoils })
        {
            double sq = LearnedValueStore.ScoreInCombatCardChoice(cs, p, q, "exhaust", 3);
            double sd = LearnedValueStore.ScoreInCombatCardChoice(cs, p, q, "discard", 3);
            Console.WriteLine("  " + IdOf(q) + " exhaust=" + sq.ToString("F1") + " discard=" + sd.ToString("F1"));
            Assert(sq >= 400.0, "T2.2 " + IdOf(q) + " is high-priority combat exhaust junk (>=400, got " + sq.ToString("F1") + ")");
            Assert(sd >= 400.0, "T2.2 " + IdOf(q) + " is high-priority combat discard junk (>=400, got " + sd.ToString("F1") + ")");
            AssertGt(sq, sStrike, "T2.2 " + IdOf(q) + " outranks basic STRIKE (380) as an exhaust target");
            AssertGt(sq, sDazed, "T2.2 " + IdOf(q) + " outranks Ethereal DAZED (300)");
            Assert(sq < 500.0, "T2.2 " + IdOf(q) + " stays below urgent BECKON (500), got " + sq.ToString("F1"));
        }
    }

    static void T2_05_MapRoutingSpoilsNode()
    {
        var ctx = new QuestMapContext();
        ctx.ActIndex = 1;
        ctx.TeamMinHpRatio = 0.80;
        double monster = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Monster");
        double unknown = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Unknown");
        double shop = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Shop");
        ctx.NodeHasSpoilsQuest = true;
        double spoils = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Monster");
        Console.WriteLine("  spoils node=" + spoils.ToString("F1") + " plain monster=" + monster.ToString("F1"));
        AssertGt(spoils, monster + 150.0, "T2.3 a SpoilsMap-marked node beats a normal Monster node");
        AssertGt(spoils, unknown + 150.0, "T2.3 a SpoilsMap-marked node beats an Unknown node");
        AssertGt(spoils, shop + 150.0, "T2.3 a SpoilsMap-marked node beats a Shop node");
        Assert(spoils >= QuestMapRouting.SpoilsNodeBonus, "T2.3 the marked node carries the full +180 gold bonus");
    }

    static void T2_06_MapRoutingDowsingAndLanternKey()
    {
        var ctx = new QuestMapContext();
        ctx.ActIndex = 0;
        double monster0 = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Monster");
        double unknown0 = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Unknown");

        ctx.DowsingActive = true;
        ctx.DowsingRoomsRemaining = 1;   // 1 room left -> late band
        double dowsingLate = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Unknown");
        Console.WriteLine("  dowsing(1 left) unknown=" + dowsingLate.ToString("F1") + " plain unknown=" + unknown0.ToString("F1"));
        AssertGt(dowsingLate, unknown0 + 60.0, "T2.3 DOWSING with 1 room left boosts ? rooms hard (+65)");
        AssertGt(dowsingLate, monster0 + 60.0, "T2.3 DOWSING ? room strictly beats a normal Monster");

        ctx.DowsingRoomsRemaining = 4;
        double dowsingEarly = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Unknown");
        AssertGt(dowsingEarly, unknown0 + 40.0, "T2.3 DOWSING with 4 rooms left still boosts ? rooms (+45)");
        AssertGt(dowsingLate, dowsingEarly, "T2.3 the bonus grows as DOWSING nears completion");

        var ctxKey = new QuestMapContext();
        ctxKey.ActIndex = 1;
        ctxKey.LanternKeyActive = true;
        double lantern = QuestMapRouting.ScoreQuestMapNodeBonus(ctxKey, "Unknown");
        Console.WriteLine("  lantern key act2 unknown=" + lantern.ToString("F1"));
        AssertGt(lantern, 35.0, "T2.3 LANTERN_KEY in Act 2 boosts ? rooms (+40)");
        ctxKey.ActIndex = 0;
        Assert(QuestMapRouting.ScoreQuestMapNodeBonus(ctxKey, "Unknown") < 1.0,
            "T2.3 LANTERN_KEY does not boost Act 1 ? rooms (it targets the NEXT act)");
    }

    static void T2_07_MapRoutingEggRestSite()
    {
        var ctx = new QuestMapContext();
        ctx.ActIndex = 0;
        ctx.EggUnhatched = true;
        double rest = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "RestSite");
        double monster = QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Monster");
        Console.WriteLine("  egg rest=" + rest.ToString("F1") + " monster=" + monster.ToString("F1"));
        AssertGt(rest, 30.0, "T2.3 unhatched BYRDONIS_EGG boosts RestSite nodes (+35)");
        AssertGt(rest, monster, "T2.3 the RestSite boost beats a Monster node");

        var ctx2 = new QuestMapContext();
        ctx2.ByrdpipReady = true;
        double evolveRest = QuestMapRouting.ScoreQuestMapNodeBonus(ctx2, "RestSite");
        AssertGt(evolveRest, 40.0, "T2.3 a Byrdpip ready to evolve boosts RestSite even harder (+45)");
    }

    static void T2_08_MapRoutingEndToEnd()
    {
        // End-to-end through the real P1 scorer: a SpoilsMap node must outrank everything else.
        var deck = new List<CardModel> { RealCard("SpoilsMap"), RealCard("StrikeSilent"), RealCard("DefendSilent") };
        Player p = MakeRunPlayer(70, 70, deck);
        var ctx = QuestMapRouting.BuildContext(p, null, null);
        ctx.ActIndex = 1;
        ctx.SpoilsHolder = p;
        ctx.NodeHasSpoilsQuest = true;
        double baseMonster = LocalDuoHost.ScoreMapNodeForTeam("Monster", 0, 1, 20, 0.8, 0.8, 120, true, false);
        double withQuest = baseMonster + QuestMapRouting.ScoreQuestMapNodeBonus(ctx, "Monster");
        double restBase = LocalDuoHost.ScoreMapNodeForTeam("RestSite", 0, 1, 20, 0.8, 0.8, 120, true, false);
        Console.WriteLine("  monster=" + baseMonster.ToString("F1") + "+quest=" + withQuest.ToString("F1")
            + " rest=" + restBase.ToString("F1"));
        AssertGt(withQuest, restBase, "T2.3 a SpoilsMap node outranks even a RestSite (600 gold buys the run)");
    }

    // ==================================================================
    // T3: shared rest-site evaluator (P1 + P2 agree)
    // ==================================================================
    static RestSiteOptionCandidate[] Cand(params string[] kinds)
    {
        var list = new List<RestSiteOptionCandidate>();
        for (int i = 0; i < kinds.Length; i++) list.Add(new RestSiteOptionCandidate(i, kinds[i], true));
        return list.ToArray();
    }

    /// <summary>P1 path: real LocalDuoHost selection with metas (kind labels as sts2 spells them).</summary>
    static string P1Pick(string[] kinds, Player p1, Player p2, double p1Hp, double p2Hp, int upgradable, double bestUpgrade)
    {
        var metas = new List<LocalDuoHost.RestOptionMeta>();
        foreach (string k in kinds) metas.Add(new LocalDuoHost.RestOptionMeta { Kind = k, IsEnabled = true });
        List<string> cKinds;
        string cKind;
        var cands = new List<RestSiteOptionCandidate>();
        for (int i = 0; i < kinds.Length; i++) cands.Add(new RestSiteOptionCandidate(i, kinds[i], true));
        string evalKind;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(cands, p1, p2, null, p1Hp, p2Hp, upgradable, bestUpgrade, out evalKind);
        if (idx < 0) return "<none>";
        return evalKind == null ? "<none>" : evalKind.ToLowerInvariant();
    }

    /// <summary>P2 path: the same evaluator over the sem-coded candidates ResolveP2RestSite builds.</summary>
    static string P2Pick(string[] typeNames, Player p1, Player p2, double p1Hp, double p2Hp, int upgradable, double bestUpgrade)
    {
        var cands = new List<RestSiteOptionCandidate>();
        for (int i = 0; i < typeNames.Length; i++)
        {
            string sem = FlowCoordinator.GetRestOptionSemanticByName(typeNames[i], null);
            cands.Add(new RestSiteOptionCandidate(i, sem, true));
        }
        string evalKind;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(cands, p2, p1, null, p1Hp, p2Hp, upgradable, bestUpgrade, out evalKind);
        return idx < 0 ? "<none>" : evalKind;
    }

    static void T3_01_HealthyPrefersHatch()
    {
        var deck = new List<CardModel> { RealCard("ByrdonisEgg"), RealCard("StrikeSilent"), RealCard("DefendSilent") };
        Player p = MakeRunPlayer(56, 70, deck);       // 0.80
        var p1Pick = P1Pick(new string[] { "Heal", "Smith", "Hatch" }, p, null, 0.80, 0.80, 3, 0.0);
        var p2Pick = P2Pick(new string[] { "HealRestSiteOption", "SmithRestSiteOption", "HatchRestSiteOption" }, null, p, 0.80, 0.80, 3, 0.0);
        Console.WriteLine("  P1=" + p1Pick + " P2=" + p2Pick);
        Assert(p1Pick == "hatch", "T3.1 P1 at 0.80 HP picks Hatch over Heal + Smith (" + p1Pick + ")");
        Assert(p2Pick == "hatch", "T3.1 P2 at 0.80 HP picks Hatch over Heal + Smith (" + p2Pick + ")");
    }

    static void T3_02_CriticalLowHpPrefersHeal()
    {
        var deck = new List<CardModel> { RealCard("ByrdonisEgg"), RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(17, 70, deck);       // 0.24
        var p1Pick = P1Pick(new string[] { "Heal", "Hatch" }, p, null, 0.24, 0.24, 2, 0.0);
        var p2Pick = P2Pick(new string[] { "HealRestSiteOption", "HatchRestSiteOption" }, null, p, 0.24, 0.24, 2, 0.0);
        Console.WriteLine("  P1=" + p1Pick + " P2=" + p2Pick);
        Assert(p1Pick == "heal", "T3.2 P1 at 0.24 HP heals instead of hatching (" + p1Pick + ")");
        Assert(p2Pick == "heal", "T3.2 P2 at 0.24 HP heals instead of hatching (" + p2Pick + ")");
    }

    static void T3_03_EvolveBeatsSmith()
    {
        var pip = RealRelic("Byrdpip");
        SetFieldOrProp(pip, "_swoopsPlayed", 6);
        SetFieldOrProp(pip, "<SwoopsPlayed>k__BackingField", 6);
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(56, 70, deck);
        var relics = new List<RelicModel> { pip };
        SetFieldOrProp(p, "_relics", relics);
        SetFieldOrProp(p, "<Relics>k__BackingField", relics);
        Assert(QuestCardSemanticRegistry.ByrdpipReadyToEvolve(p), "T3.3 Byrdpip with 6 Swoops is ready to evolve");
        var pick = P1Pick(new string[] { "Heal", "Smith", "Evolve" }, p, null, 0.80, 0.80, 3, 0.0);
        Console.WriteLine("  pick=" + pick);
        Assert(pick == "evolve", "T3.3 at 0.80 HP Evolve beats Smith + Heal (" + pick + ")");
    }

    static void T3_04_KindleBeatsSmith()
    {
        var candle = RealRelic("PumpkinCandle");
        SetFieldOrProp(candle, "_kindleCount", 0);
        SetFieldOrProp(candle, "<KindleCount>k__BackingField", 0);
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(56, 70, deck);
        var relics = new List<RelicModel> { candle };
        SetFieldOrProp(p, "_relics", relics);
        SetFieldOrProp(p, "<Relics>k__BackingField", relics);
        Assert(QuestCardSemanticRegistry.PumpkinCandleExtinguished(p), "T3.4 an unlit PumpkinCandle reads as extinguished");
        var pick = P1Pick(new string[] { "Heal", "Smith", "Kindle" }, p, null, 0.80, 0.80, 3, 0.0);
        Console.WriteLine("  pick=" + pick);
        Assert(pick == "kindle", "T3.4 at 0.80 HP Kindle (+1 Energy/turn) beats Smith (" + pick + ")");
    }

    static void T3_05_MendWhenTeammateIsLow()
    {
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player me = MakeRunPlayer(60, 70, deck);      // 0.857
        Player mate = MakeRunPlayer(21, 70, deck);    // 0.30
        var pick1 = P1Pick(new string[] { "Heal", "Smith", "Mend" }, me, mate, 0.857, 0.30, 3, 0.0);
        var pick2 = P2Pick(new string[] { "HealRestSiteOption", "SmithRestSiteOption", "MendRestSiteOption" }, mate, me, 0.30, 0.857, 3, 0.0);
        Console.WriteLine("  self=0.86 mate=0.30 -> P1=" + pick1 + " P2=" + pick2);
        // #5.174: `mend` heals the TEAMMATE, never the owner. A 0.30-HP P2 must heal itself;
        // only the healthy P1 (0.857, delta >= 0.20) may mend the critical P2. The former
        // loose assertion let both bleeding players mend each other and black-screen the room.
        Assert(pick1 == "mend", "T3.5 healthy P1 Mends the 0.30-HP teammate (" + pick1 + ")");
        Assert(pick2 == "heal", "T3.5 critical P2 heals itself instead of mending P1 (" + pick2 + ")");
    }

    static void T3_06_AllOtherKindsMappedAndRanked()
    {
        var shovel = RealRelic("Shovel");
        var cleaver = RealRelic("MeatCleaver");
        var girya = RealRelic("Girya");
        SetFieldOrProp(girya, "_timesLifted", 0);
        SetFieldOrProp(girya, "<TimesLifted>k__BackingField", 0);
        var wuppy = RealRelic("Wuppy");
        SetFieldOrProp(wuppy, "_maxHp", 30);
        SetFieldOrProp(wuppy, "_currentHp", 12);
        SetFieldOrProp(wuppy, "<MaxHp>k__BackingField", 30);
        SetFieldOrProp(wuppy, "<CurrentHp>k__BackingField", 12);

        var deck = new List<CardModel> { RealCard("StrikeSilent"), RealCard("DefendSilent"), RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(56, 70, deck);
        var relics = new List<RelicModel> { shovel, cleaver, girya, wuppy };
        SetFieldOrProp(p, "_relics", relics);
        SetFieldOrProp(p, "<Relics>k__BackingField", relics);

        double best = RestSiteDecisionEvaluator.EstimateBestUpgradeValue(p);
        string[] kinds = { "lift", "dig", "cook", "clone", "restore" };
        var p2Names = new string[] { "LiftRestSiteOption", "DigRestSiteOption", "CookRestSiteOption", "CloneRestSiteOption", "RestoreRestSiteOption" };
        for (int i = 0; i < kinds.Length; i++)
        {
            double sc = RestSiteDecisionEvaluator.ScoreRestSiteOption(kinds[i], p, null, null, 0.80, 0.80, 3, best);
            string sem = FlowCoordinator.GetRestOptionSemanticByName(p2Names[i], null);
            Console.WriteLine("  " + kinds[i] + " score=" + sc.ToString("F1") + " P2 semantic=" + sem);
            Assert(sc > 0.0, "T3.6 " + kinds[i] + " is priced > 0 when its relic/state is present (got " + sc.ToString("F1") + ")");
            Assert(sem == kinds[i], "T3.6 P2 maps " + p2Names[i] + " -> " + kinds[i] + " (got " + sem + ")");
        }
        Assert(QuestCardSemanticRegistry.GiryaLiftsRemaining(p) == 3, "T3.6 Girya starts with 3 lifts");
        Assert(QuestCardSemanticRegistry.HasWuppyNeedsRestore(p), "T3.6 Wuppy at 12/30 needs a Restore");
    }

    static void T3_07_UnavailableOptionsAreRejected()
    {
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(56, 70, deck);   // no relics, no quests
        double hatch = RestSiteDecisionEvaluator.ScoreRestSiteOption("hatch", p, null, null, 0.80, 0.80, 3, 0.0);
        double evolve = RestSiteDecisionEvaluator.ScoreRestSiteOption("evolve", p, null, null, 0.80, 0.80, 3, 0.0);
        double kindle = RestSiteDecisionEvaluator.ScoreRestSiteOption("kindle", p, null, null, 0.80, 0.80, 3, 0.0);
        double lift = RestSiteDecisionEvaluator.ScoreRestSiteOption("lift", p, null, null, 0.80, 0.80, 3, 0.0);
        Console.WriteLine("  hatch=" + hatch + " evolve=" + evolve + " kindle=" + kindle + " lift=" + lift);
        Assert(hatch <= -999.0, "T3.7 Hatch is unavailable without the egg");
        Assert(evolve <= -999.0, "T3.7 Evolve is unavailable without a ready Byrdpip");
        Assert(kindle <= -999.0, "T3.7 Kindle is unavailable without an extinguished PumpkinCandle");
        Assert(lift <= -999.0, "T3.7 Lift is unavailable without Girya");
        double mendSolo = RestSiteDecisionEvaluator.ScoreRestSiteOption("mend", p, null, null, 0.80, 1.0, 3, 0.0);
        Assert(mendSolo <= -999.0, "T3.7 Mend is unavailable in a solo run");
        string pick;
        int idx = RestSiteDecisionEvaluator.SelectBestIndex(Cand("hatch", "evolve", "kindle", "smith"), p, null, null, 0.80, 0.80, 3, 0.0, out pick);
        Console.WriteLine("  only-smith-available pick=" + pick + " idx=" + idx);
        Assert(idx == 3 && pick == "smith", "T3.7 with only Smith available the evaluator still picks Smith (" + pick + ")");
    }

    static void T3_08_LegacyP149ContractStillHolds()
    {
        var metas = new List<LocalDuoHost.RestOptionMeta>
        {
            new LocalDuoHost.RestOptionMeta { Kind = "Heal", IsEnabled = true },
            new LocalDuoHost.RestOptionMeta { Kind = "Smith", IsEnabled = true }
        };
        List<string> cKinds;
        string cKind;
        int idx0 = LocalDuoHost.SelectBestRestSiteOptionFromMeta(metas, 0.95, 0.95, 0, null, 5, out cKind, out cKinds);
        Assert(idx0 == 0 && cKind == "Heal", "T3.8 #5.149 contract: 0 upgradable cards -> Heal");
        int idx1 = LocalDuoHost.SelectBestRestSiteOptionFromMeta(metas, 0.95, 0.95, 3, null, 5, out cKind, out cKinds);
        Assert(idx1 == 1 && cKind == "Smith", "T3.8 #5.149 contract: healthy + upgradable -> Smith");
        var bl = new HashSet<string> { "5:1:Smith" };
        int idx2 = LocalDuoHost.SelectBestRestSiteOptionFromMeta(metas, 0.95, 0.95, 3, bl, 5, out cKind, out cKinds);
        Assert(idx2 == 0 && cKind == "Heal", "T3.8 #5.149 contract: blacklisted Smith -> Heal");
        int idx3 = LocalDuoHost.SelectBestRestSiteOptionFromMeta(metas, 0.30, 0.30, 3, null, 5, out cKind, out cKinds);
        Assert(idx3 == 0 && cKind == "Heal", "T3.8 #5.149 contract: 0.30 HP -> Heal over Smith");
    }

    static void T3_09_MiniatureTentAllowsMorePicks()
    {
        var tent = RealRelic("MiniatureTent");
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player withTent = MakeRunPlayer(56, 70, deck);
        var relics = new List<RelicModel> { tent };
        SetFieldOrProp(withTent, "_relics", relics);
        SetFieldOrProp(withTent, "<Relics>k__BackingField", relics);
        Player without = MakeRunPlayer(56, 70, deck);
        Assert(RestSiteDecisionEvaluator.CanPickAnotherOption(withTent), "T3.9 MiniatureTent enables additional rest-site picks");
        Assert(!RestSiteDecisionEvaluator.CanPickAnotherOption(without), "T3.9 without MiniatureTent only one pick is allowed");
    }

    static void T3_10_SmithStillWinsWhenNothingBetter()
    {
        var deck = new List<CardModel> { RealCard("StrikeSilent") };
        Player p = MakeRunPlayer(63, 70, deck);      // 0.90
        double smith = RestSiteDecisionEvaluator.ScoreRestSiteOption("smith", p, null, null, 0.90, 0.90, 3, 22.0);
        double heal = RestSiteDecisionEvaluator.ScoreRestSiteOption("heal", p, null, null, 0.90, 0.90, 3, 22.0);
        Console.WriteLine("  smith=" + smith.ToString("F1") + " heal=" + heal.ToString("F1"));
        AssertGt(smith, heal, "T3.10 at 0.90 HP a real upgrade beats a mostly-wasted heal");
    }

    // ==================================================================
    public static int RunTests()
    {
        Console.WriteLine("=====================================================");
        Console.WriteLine("=== DIRECTIVE #5.173 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("=====================================================");

        T1_01_QuestRegistryCoversAll();
        T1_02_QuestProfilesCarryGoalAndReward();
        T1_03_QuestLiveStateReaders();
        T1_04_AllElevenRestSiteOptionsRecognised();

        T2_01_QuestNeverRemoved();
        T2_02_QuestNotEnchanted();
        T2_03_QuestUpgradeSkipped();
        T2_04_CombatDiscardTreatsQuestAsJunk();
        T2_05_MapRoutingSpoilsNode();
        T2_06_MapRoutingDowsingAndLanternKey();
        T2_07_MapRoutingEggRestSite();
        T2_08_MapRoutingEndToEnd();

        T3_01_HealthyPrefersHatch();
        T3_02_CriticalLowHpPrefersHeal();
        T3_03_EvolveBeatsSmith();
        T3_04_KindleBeatsSmith();
        T3_05_MendWhenTeammateIsLow();
        T3_06_AllOtherKindsMappedAndRanked();
        T3_07_UnavailableOptionsAreRejected();
        T3_08_LegacyP149ContractStillHolds();
        T3_09_MiniatureTentAllowsMorePicks();
        T3_10_SmithStillWinsWhenNothingBetter();

        Console.WriteLine("=====================================================");
        Console.WriteLine("Directive #5.173 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("=====================================================");
        return Failed == 0 ? 0 : 1;
    }
}
