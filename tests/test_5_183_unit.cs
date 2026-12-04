using System;
using System.IO;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Context;

// ============================================================================
// Directive #5.183 acceptance suite:
//  - P0 remote 3P observer identity/sender/control zero-mutation guards
//  - 717-card registry audit and conditional play/ordering semantics
//  - RADIATE Star-gain payoff reclassification and GlassOrb IL values
// ============================================================================
public static class Test5183Unit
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

    static int RunTests()
    {
        Console.WriteLine("=== 5.183 P0 observer guards ===");
        Assert(ObserverMode.IsRealRemoteMultiplayer(new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 3,
            IsSingleplayerOrFakeMultiplayer = true,
            PlayerCount = 0
        }), "Client(3) is remote even before the player roster is populated");

        Assert(ObserverMode.IsRealRemoteMultiplayer(new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 2,
            IsSingleplayerOrFakeMultiplayer = true,
            PlayerCount = 0
        }), "Host(2) is remote even before the player roster is populated");

        Assert(!ObserverMode.IsRealRemoteMultiplayer(new ObserverRuntimeInfo
        {
            HasNetService = true,
            NetGameType = 2,
            IsLocalDuoHostActive = true,
            PlayerCount = 2
        }), "LocalDuoHost loopback Host(2) never enters observer mode");

        Assert(!ObserverMode.IsRealRemoteMultiplayer(new ObserverRuntimeInfo
        {
            HasNetService = false,
            NetGameType = 3,
            PlayerCount = 4
        }), "No net service never enters observer mode");

        ulong before = 76561199137958001UL;
        ulong hostileP1 = 76561198000000001UL;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            LocalContext.NetId = before;

            TurnCoordinator.ResetRunStartIdentityToP1("test-5.183");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "ResetRunStartIdentityToP1 is a no-op in observer mode (NetId unchanged)");

            bool enforced = TurnCoordinator.EnforceLocalPlayer1Identity("test-5.183", hostileP1);
            Assert(!enforced && LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "EnforceLocalPlayer1Identity refuses and preserves NetId in observer mode");

            bool recovered = TurnCoordinator.CheckAndRecoverRunIdentity("test-5.183");
            Assert(recovered && LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "CheckAndRecoverRunIdentity returns success without mutating observer identity");

            TurnCoordinator.SetCurrentSenderId(hostileP1);
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "SetCurrentSenderId does not hijack local identity in observer mode");

            TurnFlowPatches.SwitchControlToPlayer(hostileP1, "test-5.183");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "SwitchControlToPlayer is a no-op in observer mode");

            FlowCoordinator.EnsureP1PotionUiBound("test-5.183");
            Assert(LocalContext.NetId.HasValue && LocalContext.NetId.Value == before,
                "EnsureP1PotionUiBound is a no-op in observer mode");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = false;
            LocalContext.NetId = null;
        }

        Console.WriteLine("=== 5.183 Task 2 registry audit ===");
        Card717AuditResult audit = Card717Registry.Audit();
        Console.WriteLine("AUDIT " + audit);
        Assert(audit.LiveCardCount == 717, "Card717Registry.Audit live card count == 717");
        Assert(audit.Unclassified.Count == 0, "Card717Registry.Audit has zero unclassified model types");
        Assert(audit.MissingPools.Count == 0, "Card717Registry.Audit has zero missing pools");
        Assert(audit.Pass, "Card717Registry.Audit.Pass");
        Assert(Card717Registry.ExpectedPoolCounts.Length == Card717Registry.Pools.Length,
            "13 pools have 13 expected counts");

        Console.WriteLine("=== 5.183 RADIATE reclassification ===");
        RegentCardTags rad = RegentCardClassifier.ClassifyById("CARD.RADIATE");
        Assert(!rad.IsStarGenerator, "RADIATE is not a Star generator");
        Assert(rad.StarSupplyWeight == 0.0, "RADIATE contributes zero Star supply");
        Assert(rad.IsStarGainPayoff, "RADIATE is classified as a Star-gain payoff");

        Card717Context radEarly = new Card717Context();
        radEarly.CardId = "CARD.RADIATE";
        radEarly.StarsGainedThisTurn = 0;
        radEarly.HasPlayableStarGenerator = true;
        radEarly.EnemyCount = 3;
        double radEarlyScore = Card717CombatTactics.Evaluate(radEarly).Score;

        Card717Context radLate = new Card717Context();
        radLate.CardId = "CARD.RADIATE";
        radLate.StarsGainedThisTurn = 3;
        radLate.CalculatedHits = 3;
        radLate.EnemyCount = 3;
        double radLateScore = Card717CombatTactics.Evaluate(radLate).Score;
        AssertLt(radEarlyScore, -50.0, "RADIATE before Star generation is delayed");
        AssertGt(radLateScore, 60.0, "RADIATE after 3 Stars is a strong AoE payoff");
        AssertGt(radLateScore, radEarlyScore, "RADIATE payoff scales with Stars gained this turn");

        Console.WriteLine("=== 5.183 conditional semantics ===");
        Card717Context lunarEarly = new Card717Context();
        lunarEarly.CardId = "CARD.LUNAR_BLAST";
        lunarEarly.SkillsPlayedThisTurn = 0;
        lunarEarly.HasPlayableSkill = true;
        Card717Context lunarLate = new Card717Context();
        lunarLate.CardId = "CARD.LUNAR_BLAST";
        lunarLate.SkillsPlayedThisTurn = 3;
        lunarLate.CalculatedHits = 3;
        AssertLt(Card717CombatTactics.Evaluate(lunarEarly).Score, -40.0,
            "LUNAR_BLAST waits for a Skill before scaling its hits");
        AssertGt(Card717CombatTactics.Evaluate(lunarLate).Score, 40.0,
            "LUNAR_BLAST scores highly after 3 Skills");

        Card717Context beat0 = new Card717Context();
        beat0.CardId = "CARD.BEAT_INTO_SHAPE";
        beat0.HitsThisTurnOnTarget = 0;
        Card717Context beat5 = new Card717Context();
        beat5.CardId = "CARD.BEAT_INTO_SHAPE";
        beat5.HitsThisTurnOnTarget = 5;
        AssertGt(Card717CombatTactics.Evaluate(beat5).Score,
            Card717CombatTactics.Evaluate(beat0).Score,
            "BEAT_INTO_SHAPE values prior hits on the target");

        Card717Context drillBig = new Card717Context();
        drillBig.CardId = "CARD.HEAVENLY_DRILL";
        drillBig.AvailableEnergy = 5;
        drillBig.CalculatedDamage = 40;
        Card717Context drillSmall = new Card717Context();
        drillSmall.CardId = "CARD.HEAVENLY_DRILL";
        drillSmall.AvailableEnergy = 3;
        drillSmall.CalculatedDamage = 40;
        AssertGt(Card717CombatTactics.Evaluate(drillBig).Score,
            Card717CombatTactics.Evaluate(drillSmall).Score,
            "HEAVENLY_DRILL wants X >= 4 for the doubling threshold");

        Card717Context doorEarly = new Card717Context();
        doorEarly.CardId = "CARD.DEATHS_DOOR";
        doorEarly.DoomAppliedThisTurn = 0;
        doorEarly.HasPlayableDoomCard = true;
        AssertLt(Card717CombatTactics.Evaluate(doorEarly).Score, -30.0,
            "DEATHS_DOOR waits for Doom application");

        Card717Context times0 = new Card717Context();
        times0.CardId = "CARD.TIMES_UP";
        times0.TargetDoom = 0;
        AssertLt(Card717CombatTactics.Evaluate(times0).Score, -80.0,
            "TIMES_UP is never played on a 0-Doom target");

        Card717Context pullEarly = new Card717Context();
        pullEarly.CardId = "CARD.PULL_FROM_BELOW";
        pullEarly.EtherealPlayedThisCombat = 0;
        pullEarly.HasPlayableEtherealCard = true;
        AssertLt(Card717CombatTactics.Evaluate(pullEarly).Score, -40.0,
            "PULL_FROM_BELOW waits for an Ethereal card");

        Card717Context nailEarly = new Card717Context();
        nailEarly.CardId = "CARD.NAIL";
        nailEarly.TargetImpaled = false;
        nailEarly.HasPlayableArrowCard = true;
        AssertLt(Card717CombatTactics.Evaluate(nailEarly).Score, -40.0,
            "NAIL waits for an arrow to Impale the target");

        Card717Context hammerNo = new Card717Context();
        hammerNo.CardId = "CARD.WAH_HAMMER";
        hammerNo.CalculatedDamage = 100;
        Card717Context hammerYes = new Card717Context();
        hammerYes.CardId = "CARD.WAH_HAMMER";
        hammerYes.CalculatedDamage = 100;
        hammerYes.TargetImpaled = true;
        AssertGt(Card717CombatTactics.Evaluate(hammerYes).Score,
            Card717CombatTactics.Evaluate(hammerNo).Score,
            "WAH_HAMMER doubles its value against an Impaled target");

        Card717Context blastEarly = new Card717Context();
        blastEarly.CardId = "CARD.WAH_BLAST";
        blastEarly.HasPlayableMelodyGenerator = true;
        AssertLt(Card717CombatTactics.Evaluate(blastEarly).Score, -30.0,
            "WAH_BLAST waits for a melody generator");

        Card717Context shieldEarly = new Card717Context();
        shieldEarly.CardId = "CARD.HARMONIC_SHIELD";
        shieldEarly.HasPlayableMelodyGenerator = true;
        AssertLt(Card717CombatTactics.Evaluate(shieldEarly).Score, -30.0,
            "HARMONIC_SHIELD waits for melody generation");

        Card717Context rocketEarly = new Card717Context();
        rocketEarly.CardId = "CARD.ROCKET_PUNCH";
        rocketEarly.HasPlayableStatusGenerator = true;
        AssertLt(Card717CombatTactics.Evaluate(rocketEarly).Score, -10.0,
            "ROCKET_PUNCH waits for Status generation to unlock its discount");

        Console.WriteLine("=== 5.183 GlassOrb IL semantics ===");
        Assert(GlassOrbSemantics.PassiveDamage == 7, "GlassOrb PassiveVal == 7");
        Assert(GlassOrbSemantics.EvokeDamage == 28, "GlassOrb EvokeVal == 28");
        Assert(GlassOrbSemantics.Value(3.0, false) == 21.0,
            "GlassOrb passive deals 7 to each of 3 enemies");
        Assert(GlassOrbSemantics.Value(3.0, true) == 84.0,
            "GlassOrb evoke deals 28 to each of 3 enemies");
        Card717Context glasswork = new Card717Context();
        glasswork.CardId = "CARD.GLASSWORK";
        glasswork.EnemyCount = 3;
        AssertGt(Card717CombatTactics.Evaluate(glasswork).Score, 15.0,
            "GLASSWORK values three GlassOrb passive procs");

        Console.WriteLine(string.Format("RESULT passed={0} failed={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }
}
