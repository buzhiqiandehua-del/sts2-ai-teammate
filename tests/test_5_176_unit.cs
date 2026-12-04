using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;

// ============================================================================
// Directive #5.176 acceptance suite.
//   T1 - observer mode (affects_gameplay=false, pure-observer gating, 1-4P labels).
//   T2 - real OnUpgrade diff evaluator over every upgradeable card (zero exceptions).
//   T3 - PiercingWail (strength-loss sim) + PhantomBlades (ThisTurn gate + hold tactic).
// ============================================================================
public static class Test5176Unit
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
        try { return typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }
    static CardModel RealCard(string typeName)
    {
        Type t = StsTypes().FirstOrDefault(x => x.Name == typeName && typeof(CardModel).IsAssignableFrom(x));
        if (t == null) return null;
        return (CardModel)Activator.CreateInstance(t, true);
    }
    static string ReadFile(string p)
    {
        try { return File.ReadAllText(p); } catch { return ""; }
    }

    static int RunTests()
    {
        Console.WriteLine("========== 5.176 Observer / Upgrade / Wail ==========");

        // ---------------- T1: Observer mode ----------------
        string manifestSrc = ReadFile(@"F:\dev\AiTeammate\mod\AiTeammate.json");
        string manifestDep = ReadFile(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\AiTeammate.json");
        Assert(manifestSrc.Contains("\"affects_gameplay\": false") || manifestSrc.Contains("\"affects_gameplay\":false"),
            "T1.1 source AiTeammate.json affects_gameplay == false");
        Assert(manifestDep.Contains("\"affects_gameplay\": false") || manifestDep.Contains("\"affects_gameplay\":false"),
            "T1.2 deployed AiTeammate.json affects_gameplay == false");

        string settingsSrc = ReadFile(@"F:\dev\AiTeammate\mod\aiteammate_settings.json");
        Assert(settingsSrc.Contains("observerOnlyMode") && settingsSrc.Contains("autoObserverInRemoteMultiplayer"),
            "T1.3 settings expose observerOnlyMode + autoObserverInRemoteMultiplayer");

        // Pure decision: manual observer forced.
        ObserverModeConfig manual = new ObserverModeConfig();
        manual.ObserverOnlyMode = true;
        ObserverRuntimeInfo rtLocal = new ObserverRuntimeInfo();  // local singleplayer
        Assert(ObserverMode.IsObserverOnlyActive(manual, rtLocal), "T1.4 manual observerOnlyMode forces observer active even in local play");

        // Pure decision: local singleplayer with auto-protection => NOT observer.
        ObserverModeConfig autoCfg = new ObserverModeConfig();  // observerOnlyMode=false, auto=true
        Assert(!ObserverMode.IsObserverOnlyActive(autoCfg, rtLocal), "T1.5 local singleplayer stays AI-controlled (no false observer)");

        // Pure decision: real remote 2P/3P/4P with auto-protection => observer active (zero AI).
        for (int n = 2; n <= 4; n++)
        {
            ObserverRuntimeInfo remote = new ObserverRuntimeInfo();
            remote.HasNetService = true;
            remote.NetGameType = 2;  // Host
            remote.IsSingleplayerOrFakeMultiplayer = false;
            remote.PlayerCount = n;
            Assert(ObserverMode.IsObserverOnlyActive(autoCfg, remote),
                "T1.6 remote " + n + "P auto-forces read-only observer (no teammate hijack)");
        }

        // Replay / fake-local must NOT auto-observe.
        ObserverRuntimeInfo replay = new ObserverRuntimeInfo();
        replay.HasNetService = true; replay.NetGameType = 4; replay.IsSingleplayerOrFakeMultiplayer = false; replay.PlayerCount = 2;
        Assert(!ObserverMode.IsObserverOnlyActive(autoCfg, replay), "T1.7 Replay net type does not auto-observe");
        ObserverRuntimeInfo fake = new ObserverRuntimeInfo();
        fake.HasNetService = true; fake.NetGameType = 2; fake.IsSingleplayerOrFakeMultiplayer = true; fake.PlayerCount = 2;
        // #5.183: Host(2) is now trusted as remote unless it is our own LocalDuoHost loopback.
        // The real fake-local room always reports that flag through DetectRuntime().
        fake.IsLocalDuoHostActive = true;
        Assert(!ObserverMode.IsObserverOnlyActive(autoCfg, fake), "T1.8 local/fake multiplayer does not auto-observe");

        // Explicit multi-AI host overrides auto-protection.
        ObserverRuntimeInfo aiHost = new ObserverRuntimeInfo();
        aiHost.HasNetService = true; aiHost.NetGameType = 2; aiHost.IsSingleplayerOrFakeMultiplayer = false;
        aiHost.PlayerCount = 4; aiHost.MultiAiHostingExplicitlyEnabled = true;
        Assert(!ObserverMode.IsObserverOnlyActive(autoCfg, aiHost), "T1.9 explicitly enabled multi-AI host is not forced to observer");

        // 1-4P slot labels (no P3/P4 mislabelled as P1).
        Assert(ObserverMode.GetPlayerSlotLabel(0) == "P1" && ObserverMode.GetPlayerSlotLabel(1) == "P2"
            && ObserverMode.GetPlayerSlotLabel(2) == "P3" && ObserverMode.GetPlayerSlotLabel(3) == "P4",
            "T1.10 slot labels P1/P2/P3/P4 correct for 4-player roster");
        Assert(ObserverMode.GetActorControlLabel(2, 1 << 0, false) == "human_remote", "T1.11 remote human labelled human_remote");
        Assert(ObserverMode.GetActorControlLabel(1, 1 << 1, true) == "ai", "T1.12 AI slot labelled ai");
        Assert(ObserverMode.GetActorControlLabel(0, 0, true) == "human_local", "T1.13 local human labelled human_local");

        // Zero-intrusion wiring: flags/gates reference ObserverMode.
        string modSrc = ReadFile(@"F:\dev\AiTeammate\src\AiTeammateMod.cs");
        string traceSrc = ReadFile(@"F:\dev\AiTeammate\src\BattleTraceRecorder.cs");
        string duoSrc = ReadFile(@"F:\dev\AiTeammate\src\LocalDuoHost.cs");
        Assert(modSrc.Contains("ObserverMode.IsObserverOnlyActive()"), "T1.14 AiTeammateMod automation paths gated by observer master switch");
        Assert(duoSrc.Contains("ObserverMode.IsObserverOnlyActive()"), "T1.15 LocalDuoHost AutoClimb driver gated by observer master switch");
        Assert(traceSrc.Contains("GetPlayerSlotLabel") && traceSrc.Contains("party_size") && traceSrc.Contains("actor_control"),
            "T1.16 BattleTraceRecorder writes 1-4P actor / party_size / actor_control metadata");
        Assert(!traceSrc.Contains("TurnCoordinator.IsPlayer2(p) ? \"P2\" : \"P1\""),
            "T1.17 hardcoded P1/P2 trace labels removed");
        Assert(traceSrc.Contains("RecordHumanLocalDecision") && traceSrc.Contains("\"human_local\""),
            "T1.18 read-only human_local macro observation hook present");

        // ---------------- T2: real OnUpgrade diff over all upgradeable cards ----------------
        int upgradeable = 0;
        foreach (Type t in StsTypes())
        {
            if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
            CardModel c = RealCard(t.Name);
            if (c == null) continue;
            try { if (c.IsUpgradable) upgradeable++; } catch { }
        }
        Assert(upgradeable >= 656, "T2.1 at least 656 upgradeable cards in sts2.dll (got " + upgradeable + ")");

        int swept = CardUpgradeDiffEvaluator.SweepAllUpgradeable();
        Assert(swept == upgradeable, "T2.2 diff evaluator computed every upgradeable card without throwing (got " + swept + "/" + upgradeable + ")");

        CardModel apo = RealCard("Apotheosis");
        CardModel corr = RealCard("Corruption");
        CardModel wlp = RealCard("WellLaidPlans");
        CardModel appar = RealCard("Apparition");
        CardModel disco = RealCard("Discovery");
        CardModel holo = RealCard("Hologram");
        CardModel after = RealCard("Afterimage");
        CardModel cg = RealCard("CalculatedGamble");
        CardModel strike = RealCard("StrikeIronclad");
        CardModel defend = RealCard("DefendSilent");

        double qApo = CardUpgradeDiffEvaluator.ScoreUpgrade(apo, null, null);
        double qCorr = CardUpgradeDiffEvaluator.ScoreUpgrade(corr, null, null);
        double qWlp = CardUpgradeDiffEvaluator.ScoreUpgrade(wlp, null, null);
        double qAppar = CardUpgradeDiffEvaluator.ScoreUpgrade(appar, null, null);
        double qDisco = CardUpgradeDiffEvaluator.ScoreUpgrade(disco, null, null);
        double qHolo = CardUpgradeDiffEvaluator.ScoreUpgrade(holo, null, null);
        double qAfter = CardUpgradeDiffEvaluator.ScoreUpgrade(after, null, null);
        double qCg = CardUpgradeDiffEvaluator.ScoreUpgrade(cg, null, null);
        double qStrike = CardUpgradeDiffEvaluator.ScoreUpgrade(strike, null, null);
        double qDefend = CardUpgradeDiffEvaluator.ScoreUpgrade(defend, null, null);

        // Cost-down transformation >> basic +3 Strike.
        AssertGt(qApo, qStrike + 25, "T2.3 Apotheosis real cost-down upgrade >> basic Strike");
        AssertGt(qCorr, qStrike + 20, "T2.4 Corruption cost-down >> basic Strike");
        AssertGt(qWlp, qStrike + 20, "T2.5 WellLaidPlans cost-down >> basic Strike");
        // Keyword removal transformation.
        CardUpgradeDiff dAppar = CardUpgradeDiffEvaluator.GetDiff(appar);
        Assert(dAppar.RemovedKeyword("Ethereal"), "T2.6 Apparition OnUpgrade removes Ethereal");
        AssertGt(qAppar, qStrike + 12, "T2.7 Apparition de-Ethereal >> basic Strike");
        CardUpgradeDiff dDisco = CardUpgradeDiffEvaluator.GetDiff(disco);
        Assert(dDisco.RemovedKeyword("Exhaust"), "T2.8 Discovery OnUpgrade removes Exhaust");
        AssertGt(qDisco, qStrike + 12, "T2.9 Discovery de-Exhaust >> basic Strike");
        AssertGt(qHolo, qStrike + 20, "T2.10 Hologram de-Exhaust + block >> basic Strike");
        // Positive keyword add.
        CardUpgradeDiff dAfter = CardUpgradeDiffEvaluator.GetDiff(after);
        Assert(dAfter.AddedKeyword("Innate"), "T2.11 Afterimage OnUpgrade adds Innate");
        AssertGt(qAfter, qDefend + 8, "T2.12 Afterimage +Innate >> basic Defend");
        CardUpgradeDiff dCg = CardUpgradeDiffEvaluator.GetDiff(cg);
        Assert(dCg.AddedKeyword("Retain"), "T2.13 CalculatedGamble OnUpgrade adds Retain");
        AssertGt(qCg, qDefend + 5, "T2.14 CalculatedGamble +Retain >> basic Defend");

        // Cache: same diff object reused (O(1)).
        CardUpgradeDiff a1 = CardUpgradeDiffEvaluator.GetDiff(apo);
        CardUpgradeDiff a2 = CardUpgradeDiffEvaluator.GetDiff(apo);
        Assert(object.ReferenceEquals(a1, a2), "T2.15 diff cache returns the same instance (O(1) reuse)");

        // ScoreCardUpgrade / EstimateBestUpgradeValue wiring.
        string questSrc = ReadFile(@"F:\dev\AiTeammate\src\QuestSemantics.cs");
        Assert(questSrc.Contains("CardUpgradeDiffEvaluator"), "T2.16 EstimateBestUpgradeValue now uses CardUpgradeDiffEvaluator");
        string rewardFlowSrc = ReadFile(@"F:\dev\AiTeammate\src\BattleTraceRecorder.cs");
        Assert(rewardFlowSrc.Contains("card.IsUpgraded") && rewardFlowSrc.Contains("UpgradeQualityScore"),
            "T2.17 ScoreCardDraft adds UpgradeQualityScore*0.65 for already-upgraded cards");

        // ---------------- T3: PiercingWail + PhantomBlades ----------------
        // No-attack guardrail exists as a final hard ceiling.
        Assert(traceSrc.Contains("wailWasteSuppressAmount"), "T3.1 PiercingWail no-attack hard suppression wired");
        // PiercingWail removed from cardAppliesWeak.
        Assert(!traceSrc.Contains("idUpper.Contains(\"LEG_SWEEP\") || idUpper.Contains(\"PIERCING_WAIL\")"),
            "T3.2 PIERCING_WAIL removed from cardAppliesWeak (no fake Weak bonus)");
        // SimEnemyTempStrengthLoss field + Artifact handling.
        Assert(traceSrc.Contains("SimEnemyTempStrengthLoss"), "T3.3 SimEnemyTempStrengthLoss tracked in SimCombatOverlay");
        Assert(traceSrc.Contains("GetArtifactAmount") && traceSrc.Contains("artifactStripped"),
            "T3.4 Artifact nullifies wail debuff and is valued separately");
        // Co-op teammate benefit.
        Assert(traceSrc.Contains("wailSavedAllies"), "T3.5 co-op wail counts damage prevented on teammate");
        // Helper: no attack => zero saved; artifact => zero saved.
        Assert(LearnedValueStore.EstimateStrengthLossDamageSaved(null, 6, new List<MegaCrit.Sts2.Core.Entities.Creatures.Creature>(), null) == 0.0,
            "T3.6 strength-loss helper returns 0 for null enemy (no fake value)");
        Assert(LearnedValueStore.GetArtifactAmount(null) == 0, "T3.7 artifact amount is 0 for null creature");
        // Pure instant damage estimate still works for basic cards (regression sanity).
        CardModel ics = RealCard("StrikeIronclad");
        Assert(LearnedValueStore.EstimateCardEffectiveDamage(ics, null, null, 1, null, 0) >= 0.0,
            "T3.8 basic damage estimator still finite/sane after wail changes");

        // PhantomBlades ThisCombat -> ThisTurn fix.
        Assert(!traceSrc.Contains("if (sim.SimShivsPlayedThisCombat > 0) pb = 0;"),
            "T3.9 PhantomBlades gate no longer uses SimShivsPlayedThisCombat");
        Assert(traceSrc.Contains("if (sim.SimShivsPlayedThisTurn > 0) pb = 0;"),
            "T3.10 PhantomBlades gate uses SimShivsPlayedThisTurn (per-turn, turn-2 first shiv gets bonus)");
        // Root sim seeds this-turn shiv plays from live history.
        string engineSrc = ReadFile(@"F:\dev\AiTeammate\src\P2DecisionEngine.cs");
        Assert(engineSrc.Contains("CountPlayedShivsFromHistory") && engineSrc.Contains("rootSim.SimShivsPlayedThisTurn"),
            "T3.11 search-tree root sim seeds shiv plays from live CardPlaysFinished history");
        // Hold-last-shiv tactic.
        Assert(traceSrc.Contains("pbAmount * 1.15"), "T3.12 hold-last-shiv opportunity cost penalty wired (pbAmount*1.15)");
        Assert(traceSrc.Contains("scarceProduction") && traceSrc.Contains("noUrgentNeed"),
            "T3.13 hold-last-shiv trigger conditions (scarce production + no urgent need) present");
        Assert(traceSrc.Contains("enemyBlockSoaks") && traceSrc.Contains("targetThorns"),
            "T3.14 block-soaked / Thorns shivs deferred even with multiple shivs");
        // InfiniteBlades exception (next turn always has a new shiv).
        Assert(traceSrc.Contains("INFINITE_BLADES_POWER"), "T3.15 InfiniteBladesPower blocks the hold tactic (new shiv next turn)");

        Console.WriteLine("");
        Console.WriteLine("RESULT passed=" + Passed + " failed=" + Failed);
        return Failed == 0 ? 0 : 1;
    }
}
