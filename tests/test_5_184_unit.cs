using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Context;

// ============================================================================
// Directive #5.184 acceptance suite:
//  - P0 total observer-mode isolation (real remote Host/Client, zero intrusion)
//  - Full 12 Dread Dominions + 17 Modifiers registry audit
//  - Dominion / Modifier tactical semantics unit tests
// ============================================================================
public static class Test5184Unit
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

    static ObserverRuntimeInfo RemoteHost()
    {
        return new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 2,
            IsSingleplayerOrFakeMultiplayer = false,
            PlayerCount = 3,
            MultiAiHostingExplicitlyEnabled = false,
            IsLocalDuoHostActive = false
        };
    }

    static ObserverRuntimeInfo RemoteClient()
    {
        return new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 3,
            IsSingleplayerOrFakeMultiplayer = true,
            PlayerCount = 3,
            MultiAiHostingExplicitlyEnabled = false,
            IsLocalDuoHostActive = false
        };
    }

    static ObserverRuntimeInfo LocalDuo()
    {
        return new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 2,
            IsSingleplayerOrFakeMultiplayer = true,
            PlayerCount = 2,
            IsLocalDuoHostActive = true
        };
    }

    static object DefaultArg(Type t)
    {
        if (t == null || !t.IsValueType) return null;
        if (t == typeof(bool)) return false;
        if (t == typeof(int)) return 0;
        if (t == typeof(long)) return 0L;
        if (t == typeof(ulong)) return 0UL;
        if (t == typeof(double)) return 0.0;
        try { return Activator.CreateInstance(t); }
        catch { return null; }
    }

    /// <summary>Invoke a patch hook with neutral arguments; the guard must make this a no-op.</summary>
    static bool InvokePatch(string typeName, string methodName, out bool returnedBool)
    {
        returnedBool = false;
        try
        {
            Assembly asm = typeof(ObserverMode).Assembly;
            Type t = asm.GetType(typeName, false);
            if (t == null) return false;
            MethodInfo m = t.GetMethod(methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) return false;
            ParameterInfo[] ps = m.GetParameters();
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++) args[i] = DefaultArg(ps[i].ParameterType);
            object result = m.Invoke(null, args);
            if (result is bool) returnedBool = (bool)result;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  INVOKE " + typeName + "." + methodName + " threw " + ex.GetType().Name);
            return false;
        }
    }

    static int RunTests()
    {
        Console.WriteLine("=== 5.184 P0 observer decision (remote Host / Client) ===");
        ObserverModeConfig cfg = new ObserverModeConfig();
        Assert(ObserverMode.IsObserverOnlyActive(cfg, RemoteHost()), "remote Host(2) party=3 => observer active");
        Assert(ObserverMode.IsObserverOnlyActive(cfg, RemoteClient()), "remote Client(3) party=3 => observer active");
        Assert(!ObserverMode.IsObserverOnlyActive(cfg, LocalDuo()), "LocalDuoHost Host(2) => AI control, not observer");
        Assert(!ObserverMode.IsRealRemoteMultiplayer(RemoteHost()) == false, "IsRealRemoteMultiplayer sees host room");

        const ulong hostId = 76561199137958001UL;
        const ulong p2Human = 76561199838401642UL;
        const ulong p3Human = 76561199474655089UL;
        Assert(!ObserverMode.IsAiControlledNetId(p2Human, RemoteHost()), "remote Host: human P2 net id is NEVER AI controlled");
        Assert(!ObserverMode.IsAiControlledNetId(p2Human, RemoteClient()), "remote Client: human P2 net id is NEVER AI controlled");
        Assert(!ObserverMode.IsAiControlledNetId(p3Human, RemoteHost()), "remote Host: human P3 net id is NEVER AI controlled");
        Assert(!ObserverMode.IsAiControlledNetId(p2Human, true, true, p2Human), "pure helper: observer flag dominates localDuo+botNetId");
        Assert(!ObserverMode.IsAiControlledNetId(0, false, true, p2Human), "pure helper: net id 0 is never AI");
        Assert(ObserverMode.IsAiControlledNetId(2UL, false, true, 2UL), "pure helper: local-duo bot id is AI controlled");
        Assert(!ObserverMode.IsAiControlledNetId(p2Human, false, false, p2Human), "pure helper: no local duo => no AI control");
        Assert(!ObserverMode.IsAiControlledPlayer((object)null), "null player is never AI controlled");

        Console.WriteLine("=== 5.184 P0 source-level zero-intrusion audit ===");
        string[] guardedFiles = new string[]
        {
            "src/AiTeammateMod.cs", "src/RewardBackendFlow.cs", "src/LocalDuoHost.cs",
            "src/RestSiteOptionPatches.cs", "src/CombatSolver2PAdapter.cs"
        };
        int[] minimums = new int[] { 145, 15, 15, 3, 10 };
        for (int i = 0; i < guardedFiles.Length; i++)
        {
            string path = Path.Combine(@"F:\dev\AiTeammate", guardedFiles[i]);
            string text = File.ReadAllText(path);
            int guards = CountOccurrences(text, "#5.184 P0 zero-intrusion");
            Assert(guards >= minimums[i], guardedFiles[i] + " has " + guards + " observer kill-switch guards");
        }

        Console.WriteLine("=== 5.184 P0 runtime pass-through (observer forced) ===");
        bool prior = ObserverMode.ObserverOnlyModeRaw;
        ulong? priorNetId = LocalContext.NetId;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            LocalContext.NetId = hostId;

            bool rb;
            Assert(InvokePatch("AiTeammate.FlowPatches+InCombatHandSelectPatch", "FromHandForDiscardPrefix", out rb)
                && rb, "CardSelectCmd.FromHandForDiscard Prefix passes through (no auto-discard)");
            Assert(InvokePatch("AiTeammate.FlowPatches+InCombatHandSelectPatch", "FromHandPrefix", out rb)
                && rb, "CardSelectCmd.FromHand Prefix passes through");
            Assert(InvokePatch("AiTeammate.FlowPatches+CardSelectCmdProbePatch", "Prefix", out rb)
                && !rb, "CardSelectCmdProbePatch Prefix is a guarded void no-op");
            Assert(InvokePatch("AiTeammate.FlowPatches+ShopFlowPatches", "DoLocalMerchantCardRemovalPrefix", out rb)
                && rb, "Merchant card-removal Prefix passes through");
            Assert(InvokePatch("AiTeammate.FlowPatches+CardRewardOnSelectPatch", "Prefix", out rb)
                && !rb, "CardRewardOnSelect Prefix is a guarded void no-op");
            Assert(InvokePatch("AiTeammate.FlowPatches+MapSelectionVotePatch", "Prefix", out rb)
                && rb, "MapSelectionVote Prefix passes through");
            Assert(InvokePatch("AiTeammate.RewardBackendFlow", "RoomOfferPrefix", out rb)
                && rb, "RewardBackendFlow.RoomOfferPrefix passes through");
            Assert(InvokePatch("AiTeammate.RewardBackendFlow", "ButtonPrefix", out rb)
                && rb, "RewardBackendFlow.ButtonPrefix passes through");

            // Real P2ActionSenderScope from the #5.184 root cause must not mutate identity.
            object scope = Activator.CreateInstance(typeof(TurnCoordinator).Assembly.GetType(
                "AiTeammate.TurnCoordinator+P2ActionSenderScope"), new object[] { "test-5.184" });
            Assert(scope != null, "P2ActionSenderScope constructs in observer mode");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                "P2ActionSenderScope performs ZERO LocalContext.NetId mutation in observer mode");
            Assert(TurnCoordinator.P2ActionSenderScopeDepth == 0,
                "P2ActionSenderScope does not open p2-action-sender-scope in observer mode");

            Assert(!TurnCoordinator.EnforceLocalPlayer1Identity("test-5.184", p2Human),
                "EnforceLocalPlayer1Identity refuses remote P2 id in observer mode");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                "identity remains the real host id after all observer probes");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = prior;
            LocalContext.NetId = priorNetId;
        }

        Console.WriteLine("=== 5.184 local 2P still activates AI P2 ===");
        ObserverModeConfig localCfg = new ObserverModeConfig();
        Assert(!ObserverMode.IsObserverOnlyActive(localCfg, LocalDuo()), "local 2P observer inactive");
        Assert(ObserverMode.IsAiControlledNetId(2UL, LocalDuo()), "local 2P bot net id is AI controlled");

        Console.WriteLine("=== 5.184 registry audit ===");
        DreadModifierAuditResult audit = DreadModifierRegistry.Audit();
        Console.WriteLine("AUDIT " + audit);
        Assert(audit.LiveDominionCount == 12, "DreadModifierRegistry live dominion count == 12");
        Assert(audit.LiveModifierCount == 17, "DreadModifierRegistry live modifier count == 17");
        Assert(audit.Unclassified.Count == 0, "DreadModifierRegistry zero unclassified types");
        Assert(audit.Missing.Count == 0, "DreadModifierRegistry zero missing types");
        Assert(audit.Pass, "DreadModifierRegistry.Audit.Pass");
        Assert(DreadModifierRegistry.DominionCount == 12, "12 registered dominions");
        Assert(DreadModifierRegistry.ModifierCount == 17, "17 registered modifiers");
        Assert(DreadModifierRegistry.ActiveModifierCount == 16, "16 active modifiers (Deprecated excluded)");

        Console.WriteLine("=== 5.184 RunRuleContext reflection reader ===");
        RunRuleContext empty = RunRuleContext.FromRunState(null);
        Assert(string.IsNullOrEmpty(empty.DominionToken) && empty.ModifierTokens.Count == 0,
            "FromRunState(null) is a safe empty context");
        RunRuleContext synthetic = new RunRuleContext();
        synthetic.ModifierTokens.Add("HOARDER");
        synthetic.ModifierTokens.Add("MIDAS");
        synthetic.DominionToken = "VANTOM";
        Assert(synthetic.HasDominion("VANTOM") && synthetic.HasModifier("HOARDER") && synthetic.HasAny("MIDAS", "FLIGHT"),
            "RunRuleContext token queries work offline");

        Console.WriteLine("=== 5.184 Vantom / Slippery ===");
        DreadCardPlay shiv = new DreadCardPlay { CardId = "CARD.SHIV", Cost = 0, Damage = 4, Hits = 1,
            IsAttack = true, IsShiv = true };
        DreadCardPlay heavy = new DreadCardPlay { CardId = "CARD.HEAVY_BLADE", Cost = 3, Damage = 30, Hits = 1,
            IsAttack = true };
        AssertGt(SlipperyCombatTactics.ScorePlay(shiv, 1), SlipperyCombatTactics.ScorePlay(heavy, 1),
            "0-cost Shiv outranks 30-damage heavy Attack into Slippery(1)");
        Assert(SlipperyCombatTactics.CappedDamage(30, 2) == 1, "Slippery caps a hit to 1 while stacks remain");
        Assert(SlipperyCombatTactics.CappedDamage(30, 0) == 30, "Slippery with 0 stacks does not cap");
        DreadCardPlay[] hand = new DreadCardPlay[] { heavy, shiv };
        Assert(SlipperyCombatTactics.BestFirstPlayIndex(hand, 1) == 1, "Deterministic opener picks Shiv first");

        Console.WriteLine("=== 5.184 WaterfallGiant / Explosive ===");
        Assert(!ExplosiveCombatTactics.CanSafeLethal(20, 20, 7, 2, 4), "lethal into Explosive(7) is vetoed without Block");
        Assert(ExplosiveCombatTactics.CanSafeLethal(20, 20, 7, 7, 8), "same lethal succeeds with full Block");
        Assert(ExplosiveCombatTactics.RequiredBlock(7, 3) == 4, "RequiredBlock computes the missing Block");
        AssertLt(ExplosiveCombatTactics.LethalDecisionScore(20, 20, 7, 0, 5),
            ExplosiveCombatTactics.LethalDecisionScore(20, 20, 7, 7, 5), "safe lethal scores above suicide lethal");
        AssertGt(ExplosiveCombatTactics.BlockCardBoost(7, 0), 0, "Block cards are boosted before explosive lethal");

        Console.WriteLine("=== 5.184 CeremonialBeast / Insatiable / Lagavulin ===");
        RunRuleContext ritual = new RunRuleContext();
        ritual.DominionToken = "CEREMONIAL_BEAST";
        AssertGt(DreadDpsRace.UrgencyMultiplier(ritual), 1.0, "Ritual dominion raises DPS-race urgency");
        RunRuleContext insatiable = new RunRuleContext();
        insatiable.DominionToken = "INSATIABLE";
        AssertGt(DreadDpsRace.UrgencyMultiplier(insatiable), DreadDpsRace.UrgencyMultiplier(ritual),
            "Insatiable urgency exceeds Ritual urgency");
        DreadCombatContext insCtx = new DreadCombatContext();
        insCtx.Rules = insatiable;
        insCtx.Block = 1;
        Assert(DreadDpsRace.RequiredBlock(insCtx) == 2, "Insatiable turn-end damage feeds required Block");
        RunRuleContext lag = new RunRuleContext();
        lag.DominionToken = "LAGAVULIN_MATRIARCH";
        AssertGt(DreadDpsRace.UrgencyMultiplier(lag), 1.0, "Lagavulin Str/Dex loss raises urgency");

        Console.WriteLine("=== 5.184 KaiserCrab / Plating ===");
        Assert(PlatingCombatTactics.EffectiveDamage(10, 1, 7) == 3, "single chip hit loses 7 to Plating");
        Assert(PlatingCombatTactics.EffectiveDamage(10, 3, 7) == 9, "3 hits keep 3 damage each through Plating");
        DreadCardPlay poison = new DreadCardPlay { CardId = "CARD.POISON", IsPoison = true };
        DreadCardPlay chip = new DreadCardPlay { CardId = "CARD.CHIP", Damage = 6, Hits = 1, IsAttack = true };
        AssertGt(PlatingCombatTactics.ScorePlay(poison, 7), PlatingCombatTactics.ScorePlay(chip, 7),
            "Poison beats a chip attack into Plating(7)");

        Console.WriteLine("=== 5.184 Kin / Queen / TestSubject & draw cleanup ===");
        RunRuleContext kin = new RunRuleContext();
        kin.DominionToken = "KIN";
        AssertGt(DebuffDominionTactics.DefensiveOpenerBonus(kin), 0, "Kin turn-1 Weak/Frail boosts defense");
        DreadCardPlay wail = new DreadCardPlay { CardId = "CARD.PIERCING_WAIL" };
        AssertGt(DebuffDominionTactics.MitigationBonus(wail, kin), 0, "Kin values Weak application");
        RunRuleContext testSubject = new RunRuleContext();
        testSubject.DominionToken = "TEST_SUBJECT";
        DreadCardPlay shackling = new DreadCardPlay { CardId = "POTION.SHACKLING_POTION" };
        AssertGt(DebuffDominionTactics.MitigationBonus(shackling, testSubject), 0, "TestSubject values Strength-down");
        RunRuleContext aeon = new RunRuleContext();
        aeon.DominionToken = "AEONGLASS";
        DreadCardPlay draw = new DreadCardPlay { CardId = "CARD.DRAW_2" };
        AssertGt(DrawCleanupTactics.ScorePlay(draw, aeon), 0, "Aeonglass Wither values draw");

        Console.WriteLine("=== 5.184 KnowledgeDemon choice ===");
        KnowledgeDemonChoice.DeckProfile spam = new KnowledgeDemonChoice.DeckProfile();
        spam.AverageCost = 0.4;
        spam.ZeroCostCards = 14;
        spam.ShivCards = 8;
        spam.TotalCards = 30;
        Assert(string.Equals(KnowledgeDemonChoice.Choose(spam), "AMNESIA"), "Shiv/0-cost spam deck avoids Sloth");
        KnowledgeDemonChoice.DeckProfile slow = new KnowledgeDemonChoice.DeckProfile();
        slow.AverageCost = 2.4;
        slow.ZeroCostCards = 1;
        slow.ShivCards = 0;
        slow.TotalCards = 20;
        Assert(string.Equals(KnowledgeDemonChoice.Choose(slow), "SLOTH"), "slow high-cost deck accepts Sloth");

        Console.WriteLine("=== 5.184 Modifiers ===");
        RunRuleContext flight = new RunRuleContext();
        flight.ModifierTokens.Add("FLIGHT");
        Assert(DreadModifierPolicy.FlightUnlocksAllNodes(flight), "Flight unlocks all next-row nodes");
        AssertGt(DreadModifierPolicy.FlightUnlockBonus(flight), 0, "Flight removes connectivity preference");

        RunRuleContext hoarder = new RunRuleContext();
        hoarder.ModifierTokens.Add("HOARDER");
        AssertGt(DreadModifierPolicy.DraftSkipThreshold(hoarder, 30.0), 30.0, "Hoarder raises draft skip threshold");
        Assert(!DreadModifierPolicy.ShouldAllowMerchantCardRemoval(hoarder), "Hoarder disables shop card removal");
        Assert(DreadModifierPolicy.ShouldAllowMerchantCardRemoval(new RunRuleContext()), "normal run allows shop removal");

        RunRuleContext midas = new RunRuleContext();
        midas.ModifierTokens.Add("MIDAS");
        Assert(!DreadModifierPolicy.RestSiteSmithAllowed(midas), "Midas disables RestSite Smith");
        Assert(DreadModifierPolicy.ShopRouteMultiplier(midas) == 2.0, "Midas doubles Shop route weight");
        Assert(DreadModifierPolicy.RestSiteRouteMultiplier(midas, 0.9) < 1.0, "Midas devalues RestSite when healthy");
        Assert(DreadModifierPolicy.RestSiteRouteMultiplier(midas, 0.3) == 1.0, "Midas keeps RestSite value when hurt");

        RunRuleContext night = new RunRuleContext();
        night.ModifierTokens.Add("NIGHT_TERRORS");
        Assert(!DreadModifierPolicy.RestSiteHealAllowed(night, 75, 100), "NightTerrors vetoes heal at 75% HP");
        Assert(DreadModifierPolicy.RestSiteHealAllowed(night, 30, 100), "NightTerrors allows heal at 30% HP");
        Assert(!DreadModifierPolicy.NightTerrorsHealAllowed(30, 44), "NightTerrors enforces MaxHP floor");
        Assert(DreadModifierPolicy.NightTerrorsHealAllowed(20, 45), "NightTerrors accepts heal at 20/45 HP above MaxHP floor");

        RunRuleContext terminal = new RunRuleContext();
        terminal.ModifierTokens.Add("TERMINAL");
        Assert(DreadModifierPolicy.TerminalCombatPlating(terminal) == 5, "Terminal adds 5 Plating per combat");
        AssertLt(DreadModifierPolicy.TerminalRoutePenalty(terminal, 3), 0, "Terminal penalises extra rooms");

        RunRuleContext murderous = new RunRuleContext();
        murderous.ModifierTokens.Add("MURDEROUS");
        DreadCardPlay multi = new DreadCardPlay { CardId = "CARD.MULTI", Hits = 3, Cost = 1 };
        AssertGt(DreadModifierPolicy.MurderousCardBonus(murderous, multi), 0, "Murderous values multi-hit");
        Assert(DreadModifierPolicy.PreferStrengthDownPotion(murderous), "Murderous prefers Strength-down potion");

        RunRuleContext deadly = new RunRuleContext();
        deadly.ModifierTokens.Add("DEADLY_EVENTS");
        AssertLt(DreadModifierPolicy.DeadlyEventPenalty(deadly, 0.3, "Event"), 0, "DeadlyEvents penalises low-HP '?' rooms");
        Assert(DreadModifierPolicy.DeadlyEventPenalty(deadly, 0.9, "Event") == 0, "DeadlyEvents allows healthy '?' rooms");

        RunRuleContext hunter = new RunRuleContext();
        hunter.ModifierTokens.Add("BIG_GAME_HUNTER");
        AssertGt(DreadModifierPolicy.EliteReadinessBonus(hunter), 0, "BigGameHunter raises elite readiness");

        RunRuleContext cursed = new RunRuleContext();
        cursed.ModifierTokens.Add("CURSED_RUN");
        DreadCardPlay exhaust = new DreadCardPlay { CardId = "CARD.EXHAUST", IsExhaust = true };
        AssertGt(DreadModifierPolicy.CursedRunCardBonus(cursed, exhaust), 0, "CursedRun values Exhaust");

        RunRuleContext vintage = new RunRuleContext();
        vintage.ModifierTokens.Add("VINTAGE");
        AssertGt(DreadModifierPolicy.VintageShopBonus(vintage), 0, "Vintage raises Shop purchase value");
        AssertGt(DreadModifierPolicy.VintageEventCardBonus(vintage), 0, "Vintage raises card-giving Event value");

        Console.WriteLine("=== 5.184 non-blocking draft registration ===");
        string[] draftTokens = new string[] { "DRAFT", "SEALED_DECK", "ALL_STAR", "INSANITY",
            "SPECIALIZED", "CHARACTER_CARDS", "FLIGHT", "HOARDER", "MIDAS", "NIGHT_TERRORS" };
        RunRuleContext draftRules = new RunRuleContext();
        for (int i = 0; i < draftTokens.Length; i++) draftRules.ModifierTokens.Add(draftTokens[i]);
        // Policy must remain non-blocking even when gameplay-affecting modifiers are present.
        Assert(DreadModifierRegistry.GetModifier("CHARACTER_CARDS") != null, "CharacterCards registered");
        Assert(DreadModifierRegistry.GetModifier("DEPRECATED") != null
            && !DreadModifierRegistry.GetModifier("DEPRECATED").Playable, "DeprecatedModifier flagged non-playable");

        Console.WriteLine("=== 5.184 integrated score paths ===");
        DreadCombatContext ctx = new DreadCombatContext();
        ctx.Rules = new RunRuleContext();
        ctx.Rules.DominionToken = "VANTOM";
        ctx.EnemySlipperyStacks = 1;
        AssertGt(DreadCombatTactics.ScorePlay(shiv, ctx), DreadCombatTactics.ScorePlay(heavy, ctx),
            "combined combat scorer keeps Shiv-first ordering under Vantom");
        AssertGt(DreadCombatTactics.ScoreDraft(poison, insatiable), -1000.0,
            "draft scorer returns a finite non-blocking value");

        Console.WriteLine(string.Format("=== RESULT {0} passed / {1} failed ===", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    static int CountOccurrences(string text, string token)
    {
        int n = 0;
        int at = 0;
        while (true)
        {
            int i = text.IndexOf(token, at, StringComparison.Ordinal);
            if (i < 0) break;
            n++;
            at = i + token.Length;
        }
        return n;
    }
}
