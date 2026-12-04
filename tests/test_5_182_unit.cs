using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Cards;

// ============================================================================
// Directive #5.182 acceptance suite: full 69-potion registry + tactics,
// Regent Star economy ground truth & draft budget.
// ============================================================================
public static class Test5182Unit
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

    static void AssertGt(double a, double b, string name)
    {
        Assert(a > b, string.Format("{0} (left={1:F2} > right={2:F2})", name, a, b));
    }

    static void AssertLt(double a, double b, string name)
    {
        Assert(a < b, string.Format("{0} (left={1:F2} < right={2:F2})", name, a, b));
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

    static Type[] StsTypes()
    {
        try { return typeof(AbstractModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static Type TypeByName(Type baseType, string typeName)
    {
        Type t = StsTypes().FirstOrDefault(x => x.Name == typeName && baseType.IsAssignableFrom(x));
        if (t == null) throw new InvalidOperationException("type not found: " + typeName);
        return t;
    }

    static void BootstrapModelDb()
    {
        Assembly asm = typeof(AbstractModel).Assembly;
        Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
        if (dbType == null) throw new InvalidOperationException("ModelDb missing");
        MethodInfo contains = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        try
        {
            object has = contains.Invoke(null, new object[] { typeof(AbstractModel) });
            if (has is bool && (bool)has) return;
        }
        catch { }
        var subtypes = new List<Type>();
        foreach (Type t in StsTypes())
            if (t != null && !t.IsAbstract && !t.IsGenericTypeDefinition && typeof(AbstractModel).IsAssignableFrom(t)) subtypes.Add(t);
        try
        {
            dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { subtypes.ToArray() });
        }
        catch (TargetInvocationException)
        {
            // Audit() / another fixture already initialised ModelDb; duplicate-map errors are
            // harmless for read-only reflection.
        }
    }

    static CardModel Card(string typeName, string entry)
    {
        Type t = TypeByName(typeof(CardModel), typeName);
        CardModel c;
        try { c = (CardModel)Activator.CreateInstance(t, true); }
        catch { c = (CardModel)FormatterServices.GetUninitializedObject(t); }
        SetFieldOrProp(c, "<Id>k__BackingField", new ModelId("CARD", entry));
        return c;
    }

    static RelicModel Relic(string typeName, string entry)
    {
        Type t = TypeByName(typeof(RelicModel), typeName);
        RelicModel r;
        try { r = (RelicModel)Activator.CreateInstance(t, true); }
        catch { r = (RelicModel)FormatterServices.GetUninitializedObject(t); }
        SetFieldOrProp(r, "<Id>k__BackingField", new ModelId("RELIC", entry));
        return r;
    }

    static Player MakePlayer(List<CardModel> deck, string characterName, params RelicModel[] relics)
    {
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        Type chType = StsTypes().FirstOrDefault(x => !x.IsAbstract && x.Name == characterName && typeof(CharacterModel).IsAssignableFrom(x));
        if (chType == null) throw new InvalidOperationException("character type not found: " + characterName);
        CharacterModel ch;
        try { ch = (CharacterModel)Activator.CreateInstance(chType, true); }
        catch { ch = (CharacterModel)FormatterServices.GetUninitializedObject(chType); }
        SetFieldOrProp(ch, "<Id>k__BackingField", new ModelId("CHARACTER", "CHARACTER." + characterName.ToUpperInvariant()));
        SetFieldOrProp(p, "<Character>k__BackingField", ch);
        var pile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(pile, "_cards", deck);
        SetFieldOrProp(pile, "<Cards>k__BackingField", deck);
        SetFieldOrProp(p, "<Deck>k__BackingField", pile);
        var list = new List<RelicModel>();
        if (relics != null) list.AddRange(relics);
        SetFieldOrProp(p, "_relics", list);
        SetFieldOrProp(p, "<Relics>k__BackingField", list);
        return p;
    }

    static PotionContext Ctx(string id)
    {
        var c = new PotionContext { PotionId = id, Hp = 70, MaxHp = 80, Energy = 3, Turn = 1, IncomingHits = 1 };
        return c;
    }

    static PotionHandCard HandCard(bool attack, int cost, int damage, int starCost = 0, bool playable = true)
    {
        return new PotionHandCard { IsAttack = attack, Cost = cost, Damage = damage, StarCost = starCost, IsPlayable = playable };
    }

    static int RunTests()
    {
        Console.WriteLine("=== #5.182 potion audit ===");
        var audit = PotionFullRegistry.Audit();
        Console.WriteLine("  " + audit);
        AssertEqInt(69, audit.LivePotionCount, "Audit: LivePotionCount == 69");
        Assert(audit.Unclassified.Count == 0, "Audit: Unclassified == 0 [" + string.Join(",", audit.Unclassified.ToArray()) + "]");
        Assert(audit.Missing.Count == 0, "Audit: Missing == 0 [" + string.Join(",", audit.Missing.ToArray()) + "]");
        AssertEqInt(67, audit.PlayableCount, "Audit: 67 playable potions");
        AssertEqInt(2, audit.NonPlayableCount, "Audit: 2 explicit non-playable entries");
        Assert(PotionFullRegistry.GetById("POTION.FAIRY_IN_A_BOTTLE").KeepTier == 100, "FAIRY KeepTier == 100");
        Assert(PotionFullRegistry.GetById("FRUIT_JUICE").Usage == PotionUsageKind.AnyTime, "FRUIT_JUICE Usage == AnyTime");
        Assert(PotionFullRegistry.GetByTypeName("Fortifier").Token == "FORTIFIER", "TypeName lookup works");
        Assert(PotionFullRegistry.GetById("FIRE_POTION").KeepTier < PotionFullRegistry.GetById("GHOST_IN_A_JAR").KeepTier,
            "common FirePotion never outranks GhostInAJar");

        Console.WriteLine("=== #5.182 potion tactics ===");
        Assert(PotionTactics.Evaluate(new PotionContext { PotionId = "FAIRY_IN_A_BOTTLE", Phase = PotionPhase.Discard }).Veto,
            "FAIRY_IN_A_BOTTLE never discarded");
        Assert(PotionTactics.Evaluate(new PotionContext { PotionId = "GHOST_IN_A_JAR", Phase = PotionPhase.Discard }).Veto,
            "boss-tier GhostInAJar never discarded");
        var fruitOoc = PotionTactics.Evaluate(new PotionContext { PotionId = "FRUIT_JUICE", Phase = PotionPhase.OutOfCombat });
        Assert(fruitOoc.ShouldDrink && fruitOoc.Score >= 100, "FRUIT_JUICE auto-drinks out of combat");
        var foulShop = PotionTactics.Evaluate(new PotionContext { PotionId = "FOUL_POTION", Phase = PotionPhase.Shop, IsMerchantRoom = true });
        var foulCombat = PotionTactics.Evaluate(Ctx("FOUL_POTION"));
        Assert(foulShop.ShouldDrink && foulShop.Score > foulCombat.Score, "FOUL_POTION prefers 100G merchant throw over combat");
        var amberHealthy = PotionTactics.Evaluate(Ctx("AMBERGRIS"));
        Assert(amberHealthy.Veto, "AMBERGRIS saved for Boss/Elite when healthy");
        var amberLow = PotionTactics.Evaluate(new PotionContext { PotionId = "AMBERGRIS", Phase = PotionPhase.OutOfCombat, Hp = 20, MaxHp = 80 });
        Assert(amberLow.ShouldDrink, "AMBERGRIS drunk out of combat when critically low");
        var fortVeto = Ctx("FORTIFIER"); fortVeto.ActorBlock = 0; fortVeto.Incoming = 30;
        Assert(PotionTactics.Evaluate(fortVeto).Veto, "FORTIFIER vetoed at 0 block");
        var fortGood = Ctx("FORTIFIER"); fortGood.ActorBlock = 18; fortGood.Incoming = 35;
        AssertGt(PotionTactics.Evaluate(fortGood).Score, PotionTactics.Evaluate(fortVeto).Score, "FORTIFIER favored at 18 block vs 35 incoming");
        var gigNone = Ctx("GIGANTIFICATION_POTION");
        Assert(PotionTactics.Evaluate(gigNone).Veto, "GIGANTIFICATION vetoed with no Attack in hand");
        var gigGood = Ctx("GIGANTIFICATION_POTION"); gigGood.Hand.Add(HandCard(true, 1, 20));
        AssertGt(PotionTactics.Evaluate(gigGood).Score, 90, "GIGANTIFICATION favored with 20-dmg playable Attack");
        var shack5 = Ctx("SHACKLING_POTION"); shack5.IncomingHits = 5; shack5.IsBossOrElite = true;
        var shack1 = Ctx("SHACKLING_POTION"); shack1.IncomingHits = 1; shack1.ProjectedHpLoss = 3;
        AssertGt(PotionTactics.Evaluate(shack5).Score, PotionTactics.Evaluate(shack1).Score, "SHACKLING favored vs 5-hit enemy");
        Assert(PotionTactics.Evaluate(shack1).Veto, "SHACKLING saved vs weak 1-hit mob");
        Assert(PotionTactics.IsDoomLethal(20, 50, 0, 33), "POTION_OF_DOOM exact lethal detected");
        Assert(!PotionTactics.IsDoomLethal(10, 60, 0, 33), "POTION_OF_DOOM non-lethal not flagged");
        var starUnlock = Ctx("STAR_POTION"); starUnlock.Stars = 1; starUnlock.Hand.Add(HandCard(true, 1, 12, 4));
        var starIdle = Ctx("STAR_POTION"); starIdle.Stars = 0;
        AssertGt(PotionTactics.Evaluate(starUnlock).Score, PotionTactics.Evaluate(starIdle).Score, "STAR_POTION unlocks a Star spender in hand");
        var brewFull = Ctx("ENTROPIC_BREW"); brewFull.EmptyPotionSlots = 0;
        var brewEmpty = Ctx("ENTROPIC_BREW"); brewEmpty.EmptyPotionSlots = 2;
        Assert(PotionTactics.Evaluate(brewFull).Veto, "ENTROPIC_BREW vetoed when belt full");
        AssertGt(PotionTactics.Evaluate(brewEmpty).Score, PotionTactics.Evaluate(brewFull).Score, "ENTROPIC_BREW bonus with 2 empty slots");
        var dupEnd = Ctx("DUPLICATOR"); dupEnd.EndOfTurn = true; dupEnd.Hand.Add(HandCard(false, 2, 0));
        Assert(PotionTactics.Evaluate(dupEnd).Veto, "DUPLICATOR vetoed at end of turn");

        Console.WriteLine("=== #5.182 Regent star ground truth ===");
        BootstrapModelDb();
        Type poolType = typeof(AbstractModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.CardPools.RegentCardPool");
        Assert(poolType != null, "RegentCardPool type found");
        PropertyInfo allCards = poolType.GetProperty("AllCards", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        object poolInst = null;
        try { poolInst = Activator.CreateInstance(poolType, true); } catch { }
        if (poolInst == null) poolInst = FormatterServices.GetUninitializedObject(poolType);
        IEnumerable poolCards = allCards != null ? allCards.GetValue(poolInst, null) as IEnumerable : null;
        int realSpenders = 0;
        var spenders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (poolCards != null)
        {
            foreach (object o in poolCards)
            {
                if (o == null) continue;
                Type ct = o.GetType();
                int star = -1; bool starX = false;
                try { star = (int)ct.GetProperty("CanonicalStarCost").GetValue(o, null); } catch { }
                try { starX = (bool)ct.GetProperty("HasStarCostX").GetValue(o, null); } catch { }
                if (star > 0 || starX) { realSpenders++; spenders.Add(ct.Name.ToUpperInvariant()); }
            }
        }
        AssertEqInt(23, realSpenders, "sts2.dll: exactly 23 Regent Star spenders");
        string[] falseSpenders = { "SUPERMASSIVE", "CELESTIAL_MIGHT", "HEIRLOOM_HAMMER", "LUNAR_BLAST" };
        for (int i = 0; i < falseSpenders.Length; i++)
        {
            Assert(!spenders.Contains(falseSpenders[i]), falseSpenders[i] + " not a real Star spender in sts2.dll");
            Assert(!RegentCardClassifier.ClassifyById(falseSpenders[i]).IsStarSpender, falseSpenders[i] + " not marked IsStarSpender");
        }
        // #5.183 corrected the #5.182 RADIATE ground-truth mistake: AoE hits scale with Stars
        // gained this turn, so RADIATE is a payoff and must not seed Star supply.
        RegentCardTags radTags5183 = RegentCardClassifier.ClassifyById("RADIATE");
        Assert(!radTags5183.IsStarGenerator && radTags5183.StarSupplyWeight == 0.0
            && radTags5183.IsStarGainPayoff,
            "RADIATE reclassified as Star-gain payoff with zero supply (#5.183)");
        Assert(RegentCardClassifier.ClassifyById("SEVEN_STARS").CanonicalStarCost == 7, "SEVEN_STARS canonical cost == 7");
        Assert(RegentCardClassifier.ClassifyById("STARDUST").CanonicalStarCost == -1, "STARDUST canonical cost == -1 (X-cost)");

        Console.WriteLine("=== #5.182 Regent draft economy ===");
        CardModel venerate = Card("Venerate", "CARD.VENERATE");
        CardModel falling = Card("FallingStar", "CARD.FALLING_STAR");
        Player starter = MakePlayer(new List<CardModel> { venerate, falling }, "Regent", Relic("DivineRight", "RELIC.DIVINE_RIGHT"));
        RegentStarBudget starterBudget = RegentStarEconomy.ComputeBudget(starter);
        Assert(Math.Abs(starterBudget.Supply - 3.0) < 0.01, "starter supply == 1.8 Venerate + 1.2 DivineRight");
        Assert(Math.Abs(starterBudget.Demand - 2.0) < 0.01, "starter demand == 2 (FallingStar)");
        string[] heavy = { "SevenStars", "Comet", "DecisionsDecisions" };
        string[] heavyIds = { "SEVEN_STARS", "COMET", "DECISIONS_DECISIONS" };
        for (int i = 0; i < heavy.Length; i++)
        {
            double adj = RegentStarEconomy.EvaluateDraftAdjustment(Card(heavy[i], "CARD." + heavyIds[i]), starter,
                RegentCardClassifier.ClassifyById(heavyIds[i]));
            AssertLt(adj, -20.0, "starter drafting " + heavyIds[i] + " strongly penalized");
        }
        string[] generators = { "Genesis", "HiddenCache", "ShiningStrike" };
        string[] generatorIds = { "GENESIS", "HIDDEN_CACHE", "SHINING_STRIKE" };
        for (int i = 0; i < generators.Length; i++)
        {
            double adj = RegentStarEconomy.EvaluateDraftAdjustment(Card(generators[i], "CARD." + generatorIds[i]), starter,
                RegentCardClassifier.ClassifyById(generatorIds[i]));
            AssertGt(adj, 12.0, "starter drafting " + generatorIds[i] + " strongly boosted");
        }
        var overloadedDeck = new List<CardModel>
        {
            Card("SolarStrike", "CARD.SOLAR_STRIKE"), Card("Glow", "CARD.GLOW"),
            Card("FallingStar", "CARD.FALLING_STAR"), Card("Alignment", "CARD.ALIGNMENT"),
            Card("Constellation", "CARD.CONSTELLATION"), Card("ParticleWall", "CARD.PARTICLE_WALL")
        };
        Player overloaded = MakePlayer(overloadedDeck, "Regent");
        RegentStarBudget ob = RegentStarEconomy.ComputeBudget(overloaded);
        Assert(ob.Demand >= ob.Supply * 1.4, "overloaded deck demand/supply ratio >= 1.4");
        var cloakTags = RegentCardClassifier.ClassifyById("CLOAK_OF_STARS");
        AssertLt(RegentStarEconomy.EvaluateDraftAdjustment(Card("CloakOfStars", "CARD.CLOAK_OF_STARS"), overloaded, cloakTags), 0.0,
            "5th Star spender penalized in overloaded Regent deck");
        var richDeck = new List<CardModel>
        {
            Card("Genesis", "CARD.GENESIS"), Card("ShiningStrike", "CARD.SHINING_STRIKE"),
            Card("ShiningStrike", "CARD.SHINING_STRIKE"), Card("HiddenCache", "CARD.HIDDEN_CACHE")
        };
        Player rich = MakePlayer(richDeck, "Regent");
        AssertGt(RegentStarEconomy.ComputeBudget(rich).Supply, 9.0, "rich Regent deck has 9+ Star supply");
        string[] welcomes = { "Comet", "Devastate", "SevenStars" };
        string[] welcomeIds = { "COMET", "DEVASTATE", "SEVEN_STARS" };
        for (int i = 0; i < welcomes.Length; i++)
        {
            var tags = RegentCardClassifier.ClassifyById(welcomeIds[i]);
            AssertGt(RegentStarEconomy.EvaluateDraftAdjustment(Card(welcomes[i], "CARD." + welcomeIds[i]), rich, tags), 0.0,
                "high-supply Regent welcomes " + welcomeIds[i]);
        }
        Player ironclad = MakePlayer(new List<CardModel>(), "Ironclad");
        var comet = Card("Comet", "CARD.COMET");
        double crossAdj = DeckSynergyEvaluator.ScoreCrossClassDraftAdjustment(comet, ironclad, "COMET", 0, 0, 0, 0,
            RegentCardClassifier.Classify(comet), NecrobinderCardClassifier.Classify(comet));
        AssertLt(crossAdj, -60.0, "non-Regent cross-class Star lock stays intact (-65)");

        Console.WriteLine(string.Format("=== RESULT: {0} passed, {1} failed ===", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static void AssertEqInt(int want, int got, string name)
    {
        Assert(got == want, string.Format("{0} (got={1} want={2})", name, got, want));
    }
}
