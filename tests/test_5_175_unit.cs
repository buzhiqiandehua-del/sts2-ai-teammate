using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;

// ============================================================================
// Directive #5.175 acceptance suite.
//   T1 - 74/74 EventModel reflection audit (zero omissions).
//   T2 - old keyword-scoring bugs fixed (Doors/DARK, self-harm false positives, ...).
//   T3 - every high-risk / chain / trade / enchant / ancient event behaves per sts2.dll.
//   T4 - P1 + P2 share EventDecisionEvaluator; old -50 "remove" scoring is gone.
// ============================================================================
public static class Test5175Unit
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

    static Type[] StsTypes()
    {
        try { return typeof(EventModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static EventDecisionContext C(int hp, int max, int gold, int act)
    {
        EventDecisionContext c = EventDecisionContext.Neutral();
        c.CurrentHp = hp;
        c.MaxHp = max;
        c.InitialMaxHp = max;
        c.HpRatio = (double)hp / max;
        c.MinTeamHpRatio = c.HpRatio;
        c.TeammateHpRatio = c.HpRatio;
        c.Gold = gold;
        c.ActIndex = act;
        return c;
    }

    static double S(string ev, string opt, EventDecisionContext c)
    {
        return EventDecisionEvaluator.ScoreOption(ev, opt, c);
    }

    static EventOptionOutcome O(string ev, string opt, EventDecisionContext c)
    {
        return EventDecisionEvaluator.OutcomeFor(ev, opt, c);
    }

    static int RunTests()
    {
        Console.WriteLine("========== 5.175 Event Semantics ==========");

        // ---------------- T1: 74/74 reflection audit ----------------
        List<string> allEventTypes = new List<string>();
        int abstractCount = 0;
        foreach (Type t in StsTypes())
        {
            if (t == typeof(EventModel) || !typeof(EventModel).IsAssignableFrom(t)) continue;
            if (t.IsAbstract || t.IsInterface) { abstractCount++; continue; }
            allEventTypes.Add(t.Name);
        }
        Assert(allEventTypes.Count == 74, "T1.1 exactly 74 concrete EventModel subclasses in sts2.dll (got " + allEventTypes.Count + ", abstract=" + abstractCount + ")");
        Assert(EventSemanticRegistry.Count == 74, "T1.2 registry holds 74 profiles (got " + EventSemanticRegistry.Count + ")");
        List<string> missing = EventSemanticRegistry.FindUnclassifiedEventTypeNames(allEventTypes);
        Assert(missing.Count == 0, "T1.3 FindUnclassifiedEventTypeNames == 0 (missing: " + string.Join(",", missing.ToArray()) + ")");
        int normal = 0, ancient = 0, placeholder = 0;
        foreach (string n in allEventTypes)
        {
            EventProfile p = EventSemanticRegistry.Get(n);
            if (p == null) continue;
            if (p.Category == EventCategory.Normal) normal++;
            else if (p.Category == EventCategory.Ancient) ancient++;
            else placeholder++;
        }
        Assert(normal == 63 && ancient == 8 && placeholder == 3,
            "T1.4 taxonomy 63 normal / 8 ancient / 3 placeholders (got " + normal + "/" + ancient + "/" + placeholder + ")");

        // Every registered event can be scored without throwing.
        int scored = 0;
        foreach (string n in allEventTypes)
        {
            double v = S(n, "LEAVE", C(60, 70, 100, 1));
            if (!double.IsNaN(v) && !double.IsInfinity(v)) scored++;
        }
        Assert(scored == 74, "T1.5 every one of the 74 events produces a finite score (got " + scored + ")");

        // ---------------- T2: old bug regressions ----------------
        EventDecisionContext cDeck = C(70, 70, 100, 1);
        cDeck.CurseCount = 1;
        cDeck.BasicCardCount = 5;
        cDeck.UnupgradedKeyCount = 4;
        double dark = S("DoorsOfLightAndDark", "DARK", cDeck);
        double light = S("DoorsOfLightAndDark", "LIGHT", cDeck);
        AssertGt(dark, 0.0, "T2.1 DoorsOfLightAndDark.DARK no longer gets the old blind -50 remove penalty");
        AssertGt(dark, light, "T2.2 with a curse + basics, DARK (free removal) beats LIGHT (upgrade)");

        EventDecisionContext cHurt = C(20, 70, 100, 1);
        Assert(O("ByrdonisNest", "EAT", cHurt).GetRisk(cHurt) != EventRiskClass.SelfHarm, "T2.3 ByrdonisNest.EAT is not SelfHarm");
        Assert(O("SapphireSeed", "EAT", cHurt).GetRisk(cHurt) != EventRiskClass.SelfHarm, "T2.4 SapphireSeed.EAT is not SelfHarm");
        Assert(O("SpiralingWhirlpool", "DRINK", cHurt).GetRisk(cHurt) != EventRiskClass.SelfHarm, "T2.5 SpiralingWhirlpool.DRINK is not SelfHarm");
        Assert(O("SunkenStatue", "GRAB_SWORD", cHurt).GetRisk(cHurt) != EventRiskClass.SelfHarm, "T2.6 SunkenStatue.GRAB_SWORD is not SelfHarm");

        EventDecisionContext cRich = C(70, 70, 500, 1);
        cRich.RoomsUntilBoss = 8;
        cRich.FeaturedRelicId = "Coffee";
        cRich.FeaturedRelicScore = 40.0;
        AssertGt(S("WelcomeToWongos", "FEATURED_ITEM", cRich), S("WelcomeToWongos", "LEAVE", cRich) + 15.0,
            "T2.7 WelcomeToWongos.LEAVE (random downgrade) is far below an affordable relic");

        // ---------------- T3: specific event strategies ----------------
        EventDecisionContext c70 = C(49, 70, 100, 1);   // 70% HP
        AssertGt(S("RoundTeaParty", "PICK_FIGHT", c70), S("RoundTeaParty", "ENJOY_TEA", c70),
            "T3.1 RoundTeaParty at 70% HP picks the fight, not the RoyalPoison tea");
        EventDecisionContext c25 = C(17, 70, 100, 1);   // 25% HP
        AssertGt(S("RoundTeaParty", "ENJOY_TEA", c25), S("RoundTeaParty", "PICK_FIGHT", c25),
            "T3.2 RoundTeaParty at 25% HP drinks the full-heal tea to survive");

        EventDecisionContext cHealthy = C(70, 70, 100, 1);
        AssertGt(S("HungryForMushrooms", "FRAGRANT_MUSHROOM", cHealthy), S("HungryForMushrooms", "BIG_MUSHROOM", cHealthy),
            "T3.3 healthy HungryForMushrooms avoids the -1 draw BigMushroom");

        AssertGt(S("FieldOfManSizedHoles", "ENTER_YOUR_HOLE", cHealthy), S("FieldOfManSizedHoles", "RESIST", cHealthy),
            "T3.4 FieldOfManSizedHoles takes PerfectFit over the Normality curse");

        Assert(S("Trial", "ACCEPT", cHealthy) > 0.0, "T3.5 Trial always accepts");
        Assert(S("Trial", "REJECT", cHealthy) <= -9000.0, "T3.6 Trial REJECT is an abandon hard veto");
        Assert(S("Trial", "DOUBLE_DOWN", cHealthy) <= -9000.0, "T3.7 Trial DOUBLE_DOWN is an abandon hard veto");
        EventDecisionContext cNoble = C(12, 70, 100, 1);
        cNoble.TrialDefendant = "NOBLE";
        AssertGt(S("Trial", "GUILTY", cNoble), S("Trial", "INNOCENT", cNoble),
            "T3.8 NOBLE + low HP: clean GUILTY heal beats INNOCENT upgrades");

        EventDecisionContext cJunk = C(70, 70, 100, 1);
        cJunk.RandomCardToLoseJunk = true;
        AssertGt(S("SlipperyBridge", "OVERCOME", cJunk), S("SlipperyBridge", "HOLD_ON_0", cJunk),
            "T3.9 SlipperyBridge free junk deletion -> OVERCOME");
        EventDecisionContext cKey = C(70, 70, 100, 1);
        cKey.RandomCardToLoseKey = true;
        AssertGt(S("SlipperyBridge", "HOLD_ON_0", cKey), S("SlipperyBridge", "OVERCOME", cKey),
            "T3.10 SlipperyBridge with a key card at full HP -> HOLD_ON reroll");

        EventDecisionContext cTrade = C(70, 70, 100, 1);
        cTrade.NewRelicScores = new double[] { 50.0, 0.0, 0.0 };
        cTrade.OwnedRelicScores = new double[] { 10.0, 0.0, 0.0 };
        cTrade.RelicOptionIndex = 0;
        AssertGt(S("RelicTrader", "TOP", cTrade), S("RelicTrader", "PROCEED", cTrade),
            "T3.11 RelicTrader takes a clearly profitable swap");
        EventDecisionContext cTradeBad = C(70, 70, 100, 1);
        cTradeBad.NewRelicScores = new double[] { 10.0, 0.0, 0.0 };
        cTradeBad.OwnedRelicScores = new double[] { 50.0, 0.0, 0.0 };
        cTradeBad.RelicOptionIndex = 0;
        AssertGt(S("RelicTrader", "PROCEED", cTradeBad), S("RelicTrader", "TOP", cTradeBad),
            "T3.12 RelicTrader refuses a losing swap and PROCEEDs");

        EventDecisionContext c300 = C(70, 70, 300, 1);
        AssertGt(S("MorphicGrove", "LONER", c300), S("MorphicGrove", "GROUP", c300),
            "T3.13 MorphicGrove at 300 gold keeps the gold (+5 MaxHP)");
        EventDecisionContext c30 = C(70, 70, 30, 1);
        AssertGt(S("MorphicGrove", "GROUP", c30), S("MorphicGrove", "LONER", c30),
            "T3.14 MorphicGrove at 30 gold takes the free 2 transforms");

        // Quest-chain HP gates.
        AssertGt(S("ByrdonisNest", "TAKE", C(70, 70, 100, 0)), S("ByrdonisNest", "EAT", C(70, 70, 100, 0)),
            "T3.15 ByrdonisNest Act 1 takes the egg quest");
        AssertGt(S("ByrdonisNest", "EAT", C(70, 70, 100, 3)), S("ByrdonisNest", "TAKE", C(70, 70, 100, 3)),
            "T3.16 ByrdonisNest Act 3 prefs MaxHP over a dead quest");
        EventDecisionContext cLanternOk = C(70, 70, 100, 1);
        cLanternOk.MinTeamHpRatio = 0.70;
        AssertGt(S("TheLanternKey", "KEEP_THE_KEY", cLanternOk), S("TheLanternKey", "RETURN_THE_KEY", cLanternOk),
            "T3.17 healthy TheLanternKey keeps the quest key");
        EventDecisionContext cLanternLow = C(70, 70, 100, 1);
        cLanternLow.MinTeamHpRatio = 0.30;
        AssertGt(S("TheLanternKey", "RETURN_THE_KEY", cLanternLow), S("TheLanternKey", "KEEP_THE_KEY", cLanternLow),
            "T3.18 low-team TheLanternKey takes the safe 100 gold");
        AssertGt(S("WuppyInTrouble", "BE_CAUTIOUS", cHealthy), S("WuppyInTrouble", "IGNORE", cHealthy),
            "T3.19 healthy Wuppy takes the 30HP no-curse shield");
        AssertGt(S("WuppyInTrouble", "IGNORE", cHurt), S("WuppyInTrouble", "HELP_IMMEDIATELY", cHurt),
            "T3.20 low-HP Wuppy takes the free potion instead of the Injury curse");

        // Conveyor / Tablet floor / ancient relic linkage.
        EventDecisionContext cGolden = C(70, 70, 100, 1);
        cGolden.CurrentDishTitle = "GOLDEN_FYSH";
        AssertGt(S("EndlessConveyor", "EAT_DISH", cGolden), S("EndlessConveyor", "OBSERVE_CHEF", cGolden),
            "T3.21 EndlessConveyor free GOLDEN_FYSH (+75 gold) beats the free upgrade");
        AssertGt(S("EndlessConveyor", "EAT_DISH", cGolden), S("EndlessConveyor", "LEAVE", cGolden),
            "T3.22 EndlessConveyor free GOLDEN_FYSH beats leaving");

        EventDecisionContext cFloor = C(50, 50, 100, 1);
        cFloor.InitialMaxHp = 70;
        cFloor.SetDyn("DecipherMaxHpLoss", 12);
        Assert(S("TabletOfTruth", "DECIPHER", cFloor) <= -9000.0,
            "T3.23 TabletOfTruth refuses a Decipher that breaks the MaxHP floor");
        EventDecisionContext cSafeDecipher = C(70, 70, 100, 1);
        cSafeDecipher.SetDyn("DecipherMaxHpLoss", 6);
        Assert(S("TabletOfTruth", "DECIPHER", cSafeDecipher) > -9000.0,
            "T3.24 TabletOfTruth allows a safe Decipher above the floor");

        EventDecisionContext cBadRelic = C(70, 70, 100, 0);
        cBadRelic.RelicId = "RoyalPoison";
        cBadRelic.RelicScore = 30.0;
        cBadRelic.RelicHarmful = true;
        EventDecisionContext cGoodRelic = C(70, 70, 100, 0);
        cGoodRelic.RelicId = "Coffee";
        cGoodRelic.RelicScore = 45.0;
        AssertGt(S("Neow", "TAKE_RELIC", cGoodRelic), S("Neow", "TAKE_RELIC", cBadRelic),
            "T3.25 ancient Neow scores EventOption.Relic via RelicSemanticRegistry, not option index");
        AssertGt(S("Orobas", "TAKE_RELIC", cGoodRelic), S("Orobas", "TAKE_RELIC", cBadRelic),
            "T3.26 ancient Orobas does not blind-pick option 0");

        // ---------------- T4: wiring ----------------
        string modSrc = File.ReadAllText(@"F:\dev\AiTeammate\src\AiTeammateMod.cs");
        Assert(modSrc.Contains("EvaluateEventOptionFallback(p2, p2Event, curOpts, out pickId)"),
            "T4.1 P2 fallback receives the live EventModel");
        Assert(modSrc.Contains("unified-evaluator"), "T4.2 P2 reports the unified evaluator in its reason");
        int fbStart = modSrc.IndexOf("public static int EvaluateEventOptionFallback(Player p2, object p2Event");
        int fbEnd = fbStart >= 0 ? modSrc.IndexOf("/// <summary>", fbStart) : -1;
        string fbBody = (fbStart >= 0 && fbEnd > fbStart) ? modSrc.Substring(fbStart, fbEnd - fbStart) : "";
        Assert(fbBody.Length > 0 && !fbBody.Contains("score -= 50.0") && !fbBody.Contains("full.Contains"),
            "T4.3 the old +/-50 string scoring block in EvaluateEventOptionFallback is deleted");
        string hostSrc = File.ReadAllText(@"F:\dev\AiTeammate\src\LocalDuoHost.cs");
        Assert(hostSrc.Contains("EventDecisionEvaluator.ScoreOption"), "T4.4 P1 uses EventDecisionEvaluator.ScoreOption");
        Assert(hostSrc.Contains("SemanticRisk == EventRiskClass.SelfHarm") == false || hostSrc.Contains("HasSemanticEval"),
            "T4.5 P1's SelfHarm token misclassification is guarded by the semantic evaluator");

        Console.WriteLine("========== RESULT " + Passed + " passed, " + Failed + " failed ==========");
        return Failed == 0 ? 0 : 1;
    }
}
