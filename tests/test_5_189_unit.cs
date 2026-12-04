using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

// ============================================================================
// Directive #5.189 acceptance suite — Act-1 dual-map strategy, boss-preview drafting,
// twelve encounter policies, DenseVegetation and the CardReward index bound.
//
//   T1  Act-1 map resolution (RunState.Act type name / FilePathIdentifier)
//   T2  dual-map draft tilt (Overgrowth offence vs Underdocks defence)
//   T3  VANTOM boss-preview multi-hit counter-drafting
//   T4  LAGAVULIN sleep window (no chip-wake; burst only)
//   T5  WATERFALL_GIANT / BYRDONIS race mode
//   T6  PLOW_POWER / SHRIEK_POWER stun-line hold
//   T7  ARTIFACT_POWER strip ordering (CUBEX_CONSTRUCT)
//   T8  SOUL_FYSH CARD.BECKON priority vs plain Block
//   T9  single-target focus / PHANTASMAL_GARDENERS SKITTISH_POWER
//   T10 SLOW_POWER ordering + THE_KIN focus order + FLYCONID / CULTISTS focus
//   T11 DENSE_VEGETATION event policy (TRUDGE_ON default, AoE-gated REST)
//   T12 CardReward index legality (cards + alternatives, stale queue entries)
//   T13 wiring audit (every file that must call the new policies)
// ============================================================================
public static class Test5189Unit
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
                @"F:\dev\AiTeammate\scratch\bin",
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

        RunAll();
        Console.WriteLine(string.Format("RESULT pass={0} fail={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- harness

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void AssertEq(int expect, int actual, string name)
    {
        Assert(expect == actual, name + " (expect " + expect + ", got " + actual + ")");
    }

    static void AssertNear(double expect, double actual, double tol, string name)
    {
        Assert(Math.Abs(expect - actual) <= tol, name + " (expect " + expect.ToString("F2") + ", got " + actual.ToString("F2") + ")");
    }

    static bool HasMethod(Type t, string name, int paramCount)
    {
        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        {
            if (m.Name != name) continue;
            if (paramCount < 0 || m.GetParameters().Length == paramCount) return true;
        }
        return false;
    }

    static string ReadSrc(string rel)
    {
        try { return File.ReadAllText(Path.Combine(@"F:\dev\AiTeammate", rel)); }
        catch { return ""; }
    }

    static void RunAll()
    {
        TestMapResolve();
        TestMapDraftBias();
        TestBossPreview();
        TestSleepWindow();
        TestRaceMode();
        TestStunLine();
        TestArtifactStrip();
        TestBeckon();
        TestFocusAndGardeners();
        TestSlowAndKinAndCultists();
        TestDenseVegetation();
        TestCardRewardIndex();
        TestWiring();
    }

    // ---------------------------------------------------------------- T1

    static void TestMapResolve()
    {
        Assert(Act1MapKind5_189.Resolve("Overgrowth", null) == Act1MapKind5_189.Overgrowth, "T1.1 Overgrowth type name resolves");
        Assert(Act1MapKind5_189.Resolve("Underdocks", "") == Act1MapKind5_189.Underdocks, "T1.2 Underdocks type name resolves");
        Assert(Act1MapKind5_189.Resolve(null, "overgrowth") == Act1MapKind5_189.Overgrowth, "T1.3 FilePathIdentifier fallback works");
        Assert(Act1MapKind5_189.Resolve("Hive", "hive") == Act1MapKind5_189.Unknown, "T1.4 act 2+ resolves to Unknown");
        Assert(Act1MapKind5_189.Resolve(null, null) == Act1MapKind5_189.Unknown, "T1.5 nulls are fail-open");
        Assert(Act1MapKind5_189.IsOvergrowth("overgrowth"), "T1.6 IsOvergrowth is case-insensitive");
        Assert(Act1MapKind5_189.IsUnderdocks("UNDERDOCKS"), "T1.7 IsUnderdocks is case-insensitive");
        Assert(!Act1MapKind5_189.IsOvergrowth("UNDERDOCKS") && !Act1MapKind5_189.IsUnderdocks("OVERGROWTH"), "T1.8 the two maps never alias");
    }

    // ---------------------------------------------------------------- T2

    static void TestMapDraftBias()
    {
        double overAtk = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Overgrowth, true, false, false, false, false, 1, 9.0);
        double overAoe = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Overgrowth, true, true, false, false, false, 2, 8.0);
        double overBlock = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Overgrowth, false, false, true, false, false, 1, 0.0);
        Assert(overAtk > 0.0, "T2.1 Overgrowth boosts quality attacks");
        Assert(overAoe > overAtk, "T2.2 Overgrowth values AoE above a single-target attack");
        Assert(overBlock < 0.0, "T2.3 Overgrowth treats pure Block as filler");

        double udBlock = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Underdocks, false, false, true, false, false, 1, 0.0);
        double udWeak = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Underdocks, false, false, false, true, false, 1, 0.0);
        double udBigAtk = Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Underdocks, true, false, false, false, true, 2, 16.0);
        Assert(udBlock > 0.0, "T2.4 Underdocks boosts Block skills");
        Assert(udWeak > 0.0, "T2.5 Underdocks boosts Weak");
        Assert(udBigAtk >= 0.0, "T2.6 Underdocks still drafts a real heavy attack");

        AssertNear(0.0, Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Unknown, true, true, true, true, true, 3, 20.0), 0.0001,
            "T2.7 unknown act / act 2+ gets no tilt");
        Assert(Act1DraftPolicy5_189.MapBias(Act1MapKind5_189.Overgrowth, true, false, false, false, false, 1, 3.0) == 0.0,
            "T2.8 a 3-damage attack is not a 'quality' attack");
    }

    // ---------------------------------------------------------------- T3

    static void TestBossPreview()
    {
        double missing = Act1DraftPolicy5_189.BossPreviewBias("VantomBoss", true, false, 0, 18);
        double zeroCost = Act1DraftPolicy5_189.BossPreviewBias("VantomBoss", true, true, 0, 18);
        double oneCopy = Act1DraftPolicy5_189.BossPreviewBias("VantomBoss", true, false, 1, 18);
        double saturated = Act1DraftPolicy5_189.BossPreviewBias("VantomBoss", true, false, 4, 18);
        Assert(Act1DraftPolicy5_189.BossIsVantom("MegaCrit.Sts2.Core.Models.Encounters.VantomBoss"), "T3.1 VANTOM boss id is recognised");
        Assert(!Act1DraftPolicy5_189.BossIsVantom("LagavulinMatriarchBoss"), "T3.2 other bosses are not VANTOM");
        Assert(missing > 0.0, "T3.3 a multi-hit card is boosted when the deck has none");
        Assert(zeroCost > missing, "T3.4 a 0-cost multi-hit stripper is worth even more");
        Assert(oneCopy > 0.0 && oneCopy < missing, "T3.5 the second copy is worth less than the first");
        Assert(saturated < 5.0, "T3.6 extra copies are almost neutral once coverage exists");
        AssertEq(0, (int)Act1DraftPolicy5_189.BossPreviewBias("LagavulinMatriarchBoss", true, true, 0, 18),
            "T3.7 no bonus for a non-VANTOM boss");
        AssertEq(0, (int)Act1DraftPolicy5_189.BossPreviewBias("VantomBoss", false, false, 0, 18),
            "T3.8 single-hit cards get no counter bonus");
        Assert(Act1DraftPolicy5_189.IsCheapStripper(0, 2, true), "T3.9 0-cost 2-hit attack is a cheap stripper");
        Assert(!Act1DraftPolicy5_189.IsCheapStripper(2, 1, true), "T3.10 a 2-cost single hit is not");
    }

    // ---------------------------------------------------------------- T4

    static void TestSleepWindow()
    {
        double setup = Act1CombatPolicy5_189.SleepWindowAdjustment(true, false, true, 0.0, 222, false);
        double chip = Act1CombatPolicy5_189.SleepWindowAdjustment(true, true, false, 6.0, 222, false);
        double burst = Act1CombatPolicy5_189.SleepWindowAdjustment(true, true, false, 40.0, 222, false);
        double kill = Act1CombatPolicy5_189.SleepWindowAdjustment(true, true, false, 20.0, 20, true);
        Assert(setup > 0.0, "T4.1 Power/Skill during sleep is a free setup play");
        Assert(chip < -10.0, "T4.2 a 6-damage chip attack is a hard mistake (any unblocked damage wakes)");
        Assert(burst > 0.0, "T4.3 a real burst is allowed to wake the boss");
        Assert(kill > burst, "T4.4 waking to kill beats waking to trade");
        AssertNear(0.0, Act1CombatPolicy5_189.SleepWindowAdjustment(false, true, false, 0.0, 222, false), 0.0001,
            "T4.5 no adjustment once awake");
        Assert(Act1CombatPolicy5_189.SleepWindowAdjustment(true, true, false, 23.0, 222, false) < 0.0,
            "T4.6 just under the burst threshold is still a chip-wake");
    }

    // ---------------------------------------------------------------- T5

    static void TestRaceMode()
    {
        double dmg = Act1CombatPolicy5_189.RaceModeAdjustment(true, true, 20.0, 0.0);
        double block = Act1CombatPolicy5_189.RaceModeAdjustment(true, false, 0.0, 12.0);
        Assert(dmg > 0.0, "T5.1 race mode rewards damage");
        Assert(dmg <= Act1CombatPolicy5_189.RaceDamageCap + 0.001, "T5.2 damage bonus is capped");
        Assert(block < 0.0, "T5.3 race mode discounts chip Block");
        Assert(block >= -(Act1CombatPolicy5_189.RaceBlockPenaltyCap + 0.001), "T5.4 block penalty is capped");
        AssertNear(0.0, Act1CombatPolicy5_189.RaceModeAdjustment(false, true, 20.0, 10.0), 0.0001,
            "T5.5 non-race fights are untouched");
    }

    // ---------------------------------------------------------------- T6

    static void TestStunLine()
    {
        AssertNear(0.0, Act1CombatPolicy5_189.StunLineAdjustment(10, 8, false, true, true, true), 0.0001,
            "T6.1 a hit below the threshold is neutral");
        double breakAndPunch = Act1CombatPolicy5_189.StunLineAdjustment(10, 12, false, true, false, true);
        double hold = Act1CombatPolicy5_189.StunLineAdjustment(10, 12, false, false, true, true);
        double justBreak = Act1CombatPolicy5_189.StunLineAdjustment(10, 12, false, false, false, true);
        Assert(breakAndPunch > 0.0, "T6.2 crossing with follow-up damage left is fine");
        Assert(hold < 0.0, "T6.3 crossing with no follow-up but a loaded draw pile should be held");
        Assert(justBreak > 0.0, "T6.4 crossing with nothing to punish the stun is still right");
        AssertNear(0.0, Act1CombatPolicy5_189.StunLineAdjustment(10, 999, true, false, true, true), 0.0001,
            "T6.5 a kill ignores the stun line");
        AssertNear(0.0, Act1CombatPolicy5_189.StunLineAdjustment(0, 12, false, false, true, true), 0.0001,
            "T6.6 no threshold (power absent) means no rule");
    }

    // ---------------------------------------------------------------- T7

    static void TestArtifactStrip()
    {
        double core = Act1CombatPolicy5_189.ArtifactStripAdjustment(2, true, true, 2, 0.0);
        double coreWithDamage = Act1CombatPolicy5_189.ArtifactStripAdjustment(2, true, true, 2, 14.0);
        double cheapStrip = Act1CombatPolicy5_189.ArtifactStripAdjustment(2, true, false, 0, 0.0);
        Assert(core < 0.0, "T7.1 a core debuff spent into Artifact is penalised");
        Assert(coreWithDamage > core, "T7.2 a core debuff that also deals real damage keeps value");
        Assert(cheapStrip > 0.0, "T7.3 a cheap secondary debuff should strip first");
        AssertNear(0.0, Act1CombatPolicy5_189.ArtifactStripAdjustment(0, true, true, 2, 0.0), 0.0001,
            "T7.4 no artifact -> no adjustment");
        AssertNear(0.0, Act1CombatPolicy5_189.ArtifactStripAdjustment(2, false, true, 2, 0.0), 0.0001,
            "T7.5 non-debuff cards are unaffected");
    }

    // ---------------------------------------------------------------- T8

    static void TestBeckon()
    {
        double beckonNoDex = Act1CombatPolicy5_189.BeckonAdjustment(true, true, false, 0, 0.0);
        double beckonDex = Act1CombatPolicy5_189.BeckonAdjustment(true, true, false, 3, 0.0);
        double blockNoDex = Act1CombatPolicy5_189.BeckonAdjustment(false, true, true, 0, 5.0);
        double blockDex = Act1CombatPolicy5_189.BeckonAdjustment(false, true, true, 3, 8.0);
        Assert(beckonNoDex > beckonDex, "T8.1 clearing Beckon matters more without Dexterity");
        Assert(beckonNoDex > 12.0, "T8.2 Beckon beats a plain 5-Block Defend with no Dexterity");
        Assert(blockNoDex < 0.0, "T8.3 a small Defend is taxed while a Beckon sits in hand");
        AssertNear(0.0, blockDex, 0.0001, "T8.4 with Dexterity the Defend is not taxed");
        AssertNear(0.0, Act1CombatPolicy5_189.BeckonAdjustment(false, false, true, 0, 5.0), 0.0001,
            "T8.5 no Beckon in hand -> no rule");
    }

    // ---------------------------------------------------------------- T9

    static void TestFocusAndGardeners()
    {
        double aoe = Act1CombatPolicy5_189.FocusFireAdjustment(true, true, true, true, 0.2, true);
        double lethal = Act1CombatPolicy5_189.FocusFireAdjustment(true, false, true, true, 0.2, true);
        double lowest = Act1CombatPolicy5_189.FocusFireAdjustment(true, false, true, true, 0.5, false);
        double other = Act1CombatPolicy5_189.FocusFireAdjustment(true, false, false, false, 0.9, false);
        AssertNear(0.0, aoe, 0.0001, "T9.1 AoE is exempt from focus-fire rules");
        Assert(lethal > lowest && lowest > other, "T9.2 lethal > lowest-HP > random target");
        AssertNear(0.0, Act1CombatPolicy5_189.FocusFireAdjustment(false, false, true, true, 0.2, true), 0.0001,
            "T9.3 single-enemy fights are untouched");

        double kill = Act1CombatPolicy5_189.GardenerAdjustment(true, false, 0.2, true);
        double aoeG = Act1CombatPolicy5_189.GardenerAdjustment(false, true, 0.9, true);
        double spread = Act1CombatPolicy5_189.GardenerAdjustment(false, false, 0.9, true);
        Assert(kill > 20.0, "T9.4 finishing a gardener is the top priority");
        Assert(aoeG > 0.0, "T9.5 AoE is premium against SKITTISH_POWER");
        Assert(spread < 0.0, "T9.6 light hits into a healthy gardener are penalised");
    }

    // ---------------------------------------------------------------- T10

    static void TestSlowAndKinAndCultists()
    {
        Assert(Act1CombatPolicy5_189.SlowOrderAdjustment(8.0, 0) > 0.0, "T10.1 the first low-damage card is preferred");
        AssertNear(0.0, Act1CombatPolicy5_189.SlowOrderAdjustment(8.0, 3), 0.0001,
            "T10.2 after setup the ordering term stops interfering");
        AssertNear(0.0, Act1CombatPolicy5_189.SlowOrderAdjustment(0.0, 0), 0.0001,
            "T10.3 non-damage cards get no Slow bonus");

        double follower = Act1Mechanics.KinFocusBonus("KinFollower", 2, true, 0.9, 0, false, false);
        double priest = Act1Mechanics.KinFocusBonus("KinPriest", 2, true, 1.0, 0, false, false);
        double priestLast = Act1Mechanics.KinFocusBonus("KinPriest", 0, true, 1.0, 0, false, false);
        double wounded = Act1Mechanics.KinFocusBonus("KinFollower", 2, true, 0.2, 0, false, false);
        double strong = Act1Mechanics.KinFocusBonus("KinFollower", 2, true, 0.9, 4, false, false);
        Assert(follower > priest, "T10.4 followers are focused BEFORE the priest");
        Assert(priest < 0.0, "T10.5 hitting the priest while followers live is penalised");
        Assert(priestLast > 0.0, "T10.6 the priest becomes the target once followers are dead");
        Assert(wounded > follower, "T10.7 the wounded follower is finished first");
        Assert(strong > follower, "T10.8 a high-Strength follower is finished first");

        double leftmost = Act1Mechanics.CultistFocusBonus("CalcifiedCultist", true, 2, false, false);
        double right = Act1Mechanics.CultistFocusBonus("DampCultist", false, 2, false, false);
        Assert(leftmost > right, "T10.9 cultists focus the leftmost/front one first");
        Assert(leftmost > 0.0 && right < 0.0, "T10.10 the right cultist is actively deprioritised");

        double focused = Act1Mechanics.FlyconidFocusBonus("Flyconid", true, false, false);
        double split = Act1Mechanics.FlyconidFocusBonus("LeafSlimeM", false, false, false);
        Assert(focused > 0.0 && split < 0.0, "T10.11 FlyconidNormal commits to one body");

        double weakTop = Act1CombatPolicy5_189.WeakToHighestIntentAdjustment(true, true, 24);
        double weakOther = Act1CombatPolicy5_189.WeakToHighestIntentAdjustment(true, false, 24);
        Assert(weakTop > weakOther && weakTop > 0.0, "T10.12 Weak goes to the highest-intent enemy");
    }

    // ---------------------------------------------------------------- T11

    static void TestDenseVegetation()
    {
        AssertEq(0, DenseVegetationPolicy5_189.PreferOption(true, true, true, 0, 0.2) == DenseVegetationPolicy5_189.TrudgeOn ? 0 : 1,
            "T11.1 TRUDGE_ON is preferred at low HP without AoE");
        AssertEq(1, DenseVegetationPolicy5_189.PreferOption(true, true, true, 2, 0.8) == DenseVegetationPolicy5_189.Rest ? 1 : 0,
            "T11.2 REST becomes allowed with 2 AoE cards and healthy HP");
        Assert(!DenseVegetationPolicy5_189.IsAoeRunViable(1, 0.9), "T11.3 a single AoE card is not enough");
        Assert(!DenseVegetationPolicy5_189.IsAoeRunViable(2, 0.3), "T11.4 two AoE cards at 30% HP is still too risky");
        Assert(DenseVegetationPolicy5_189.IsAoeRunViable(2, 0.9), "T11.5 two AoE cards + healthy team is viable");

        var keys = new List<object>(new object[] { "DENSE_VEGETATION.pages.INITIAL.options.TRUDGE_ON", "DENSE_VEGETATION.pages.INITIAL.options.REST", "DENSE_VEGETATION.pages.INITIAL.options.FIGHT" });
        EventDecisionContext c0 = EventDecisionContext.Neutral();
        c0.HpRatio = 0.25; c0.MinTeamHpRatio = 0.25; c0.TeamAoeCount = 0;
        string reason0; double[] scores0;
        int pick0 = EventDecisionEvaluator.PickBest("DenseVegetation", keys, c0, out reason0, out scores0);
        AssertEq(0, pick0, "T11.6 evaluator selects TRUDGE_ON with no AoE (even at 25% HP)");

        EventDecisionContext c2 = EventDecisionContext.Neutral();
        c2.HpRatio = 0.8; c2.MinTeamHpRatio = 0.8; c2.TeamAoeCount = 3;
        string reason2; double[] scores2;
        int pick2 = EventDecisionEvaluator.PickBest("DenseVegetation", keys, c2, out reason2, out scores2);
        Assert(pick2 >= 0, "T11.7 the evaluator always returns a legal option");
        // With AoE the combat branch is *allowed* (not vetoed); TRUDGE_ON stays the default.
        Assert(EventDecisionEvaluator.ScoreOption("DenseVegetation", Convert.ToString(keys[1]), c2) > -20.0,
            "T11.9 with 3 AoE cards the heal/combat branch is no longer vetoed");
        Assert(EventDecisionEvaluator.ScoreOption("DenseVegetation", Convert.ToString(keys[2]), c2) > -20.0,
            "T11.10 with 3 AoE cards the fight branch is no longer vetoed");
        Assert(EventDecisionEvaluator.ScoreOption("DenseVegetation", Convert.ToString(keys[1]), c0) < -20.0,
            "T11.11 without AoE the heal/combat branch is vetoed outright");
        Assert(EventDecisionEvaluator.ScoreOption("DenseVegetation", Convert.ToString(keys[1]), c0)
             < EventDecisionEvaluator.ScoreOption("DenseVegetation", Convert.ToString(keys[0]), c0),
            "T11.8 REST scores below TRUDGE_ON without AoE");
    }

    // ---------------------------------------------------------------- T12

    static void TestCardRewardIndex()
    {
        AssertEq(3, CardRewardIndexPolicy5_189.MaxValidIndex(3, 1), "T12.1 3 cards + 1 alternative allows index 3");
        Assert(CardRewardIndexPolicy5_189.IsValidForChoice(3, 3, 1), "T12.2 index 3 is legal for the choice");
        Assert(!CardRewardIndexPolicy5_189.IsValidForChoice(4, 3, 1), "T12.3 index 4 is the rejected 'bad player choice index 4'");
        Assert(!CardRewardIndexPolicy5_189.IsValid(3, 3, 1), "T12.4 index 3 is NOT a card pick");
        AssertEq(2, CardRewardIndexPolicy5_189.ClampCardPick(5, 3), "T12.5 a foreign index clamps into the card range");
        AssertEq(0, CardRewardIndexPolicy5_189.ClampCardPick(-2, 3), "T12.6 negatives clamp to 0");
        AssertEq(0, CardRewardIndexPolicy5_189.ClampCardPick(3, 0), "T12.7 an empty reward never produces a bad index");

        string[] ids = new string[] { "CARD.ALPHA", "CARD.BETA", "CARD.GAMMA" };
        AssertEq(2, CardRewardIndexPolicy5_189.ResolvePickIndex("CARD.GAMMA", 0, ids, 3, 1),
            "T12.8 a matching card id overrides a stale queued index");
        AssertEq(1, CardRewardIndexPolicy5_189.ResolvePickIndex("CARD.UNKNOWN", 1, ids, 3, 1),
            "T12.9 an unknown id falls back to the clamped queued index");
        AssertEq(2, CardRewardIndexPolicy5_189.ResolvePickIndex("CARD.UNKNOWN", 9, ids, 3, 1),
            "T12.10 an out-of-range stale index is clamped to the last card");
        AssertEq(0, CardRewardIndexPolicy5_189.ResolvePickIndex(null, 0, null, 3, 0),
            "T12.11 null option list stays fail-safe");
    }

    // ---------------------------------------------------------------- T13

    static void TestWiring()
    {
        Assert(HasMethod(typeof(Act1CombatPolicy5_189), "SleepWindowAdjustment", 6), "T13.1 sleep policy is public");
        Assert(HasMethod(typeof(Act1CombatPolicy5_189), "RaceModeAdjustment", 4), "T13.2 race policy is public");
        Assert(HasMethod(typeof(Act1CombatPolicy5_189), "StunLineAdjustment", 6), "T13.3 stun-line policy is public");
        Assert(HasMethod(typeof(Act1CombatPolicy5_189), "ArtifactStripAdjustment", 5), "T13.4 artifact policy is public");
        Assert(HasMethod(typeof(Act1CombatPolicy5_189), "BeckonAdjustment", 5), "T13.5 Beckon policy is public");

        string act1 = ReadSrc(@"src\Act1Semantics.cs");
        Assert(act1.Contains("SleepWindowAdjustment"), "T13.6 Act1Semantics wires the sleep window");
        Assert(act1.Contains("RaceModeAdjustment"), "T13.7 Act1Semantics wires race mode");
        Assert(act1.Contains("StunLineAdjustment"), "T13.8 Act1Semantics wires the stun line");
        Assert(act1.Contains("ArtifactStripAdjustment"), "T13.9 Act1Semantics wires artifact stripping");
        Assert(act1.Contains("BeckonAdjustment"), "T13.10 Act1Semantics wires Beckon");
        Assert(act1.Contains("ASLEEP_POWER") && act1.Contains("PLOW_POWER") && act1.Contains("SHRIEK_POWER")
            && act1.Contains("SKITTISH_POWER") && act1.Contains("ARTIFACT_POWER") && act1.Contains("SLIPPERY_POWER"),
            "T13.11 every power id is the verified *_POWER entry");

        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("Act1DraftPolicy5_189.MapBias"), "T13.12 card drafting applies the map tilt");
        Assert(trace.Contains("BossPreviewBias"), "T13.13 card drafting applies the VANTOM counter bonus");
        Assert(trace.Contains("IsOstyAttack && !necDraftTags.IsOstySummon && necSummon <= 0"),
            "T13.14 Necrobinder no longer blind-drafts Osty attacks");

        string ev = ReadSrc(@"src\EventSemanticsEvaluator.cs");
        Assert(ev.Contains("DenseVegetationPolicy5_189"), "T13.15 DenseVegetation uses the shared policy");

        string extractor = ReadSrc(@"src\EventRuntimeExtractor.cs");
        Assert(extractor.Contains("TeamAoeCount"), "T13.16 the live extractor counts team AoE");

        string duo = ReadSrc(@"src\LocalDuoHost.cs");
        Assert(duo.Contains("CardRewardIndexPolicy5_189.ResolvePickIndex"), "T13.17 the choice submit resolves against live options");
        Assert(duo.Contains("p2-card-index-corrected") && duo.Contains("p2-card-index-stale"),
            "T13.18 both correction paths are logged");

        string build = ReadSrc("build.ps1");
        Assert(build.Contains("Act1Strategy5_189.cs"), "T13.19 build.ps1 compiles the new file");
    }
}
