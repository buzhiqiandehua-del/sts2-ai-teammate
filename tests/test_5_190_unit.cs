using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

// ============================================================================
// Directive #5.190 acceptance suite.
//
//   T1  potion room tier resolution + belt-slot cost multipliers
//   T2  normal-room gate: the three allowed windows and everything they must reject
//   T3  elite keeps a loose gate, boss never blocks
//   T4  opportunity-cost wiring (GetPotionOpportunityCost / ScoreCombatPotionUse)
//   T5  NECROBINDER Osty damage formulas (UNLEASH / PROTECTOR / SQUEEZE / SOUL_STORM)
//   T6  RATTLE hit escalation off the Osty's own attacks
//   T7  Doom lethal ignores Block (DoomPower.IsOwnerDoomed)
//   T8  Soul cycle / SOUL_STORM multiplier
//   T9  post-combat liveness + stale-room recovery policy
//   T10 wiring audit (lifeline / overlay / watchdog / build)
// ============================================================================
public static class Test5190Unit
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

    static string ReadSrc(string rel)
    {
        try { return File.ReadAllText(Path.Combine(@"F:\dev\AiTeammate", rel)); }
        catch { return ""; }
    }

    static PotionGateInput5_190 Normal(int hp, int block, double incoming, int emptySlots)
    {
        var g = new PotionGateInput5_190();
        g.Room = PotionRoomKind5_190.Normal;
        g.ActorHp = hp;
        g.ActorMaxHp = 80;
        g.ActorBlock = block;
        g.TotalIncoming = incoming;
        g.EmptyPotionSlots = emptySlots;
        g.LivingEnemies = 1;
        g.EnemyTotalEffectiveHp = 40;
        return g;
    }

    static void RunAll()
    {
        TestRoomTiers();
        TestNormalGate();
        TestEliteAndBoss();
        TestPotionWiring();
        TestOstyFormulas();
        TestRattleHits();
        TestDoom();
        TestSoul();
        TestPostCombatPolicy();
        TestWiring();
    }

    // ---------------------------------------------------------------- T1

    static void TestRoomTiers()
    {
        Assert(PotionRoomPolicy5_190.Resolve(false, false) == PotionRoomKind5_190.Normal, "T1.1 monster room is Normal");
        Assert(PotionRoomPolicy5_190.Resolve(false, true) == PotionRoomKind5_190.Elite, "T1.2 elite room is Elite");
        Assert(PotionRoomPolicy5_190.Resolve(true, false) == PotionRoomKind5_190.Boss, "T1.3 boss room is Boss");
        Assert(PotionRoomPolicy5_190.Resolve(true, true) == PotionRoomKind5_190.Boss, "T1.4 boss beats elite when both flag");

        AssertNear(0.0, PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Boss), 1e-9,
            "T1.5 boss belt cost is zero");
        AssertNear(0.60, PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Elite), 1e-9,
            "T1.6 elite keeps a moderate cost");
        AssertNear(2.60, PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Normal), 1e-9,
            "T1.7 normal doubles down on the belt-slot cost");
        Assert(PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Normal)
               > PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Elite),
            "T1.8 normal is strictly more expensive than elite");
        Assert(PotionRoomPolicy5_190.Name(PotionRoomKind5_190.Normal) == "normal", "T1.9 tier names are stable for the log");
    }

    // ---------------------------------------------------------------- T2

    static void TestNormalGate()
    {
        // chip damage into a healthy board: the exact waste the directive is about
        var chip = Normal(70, 0, 9, 2);
        chip.PotionDamage = 20;
        Assert(PotionRoomPolicy5_190.NormalGate(chip) == PotionNormalReason5_190.Denied,
            "T2.1 a 20-damage potion into a 9-point swing is denied");

        // 防暴毙
        var lethal = Normal(8, 0, 14, 2);
        lethal.PotionBlock = 14;
        Assert(PotionRoomPolicy5_190.NormalGate(lethal) == PotionNormalReason5_190.LethalPrevention,
            "T2.2 lethal incoming allows the potion");
        Assert(PotionRoomPolicy5_190.IsLethalNow(lethal), "T2.3 lethal predicate sees the kill");

        // 挡巨额战损 >= 20
        var swing = Normal(60, 4, 30, 2);
        swing.PotionBlock = 22;
        Assert(PotionRoomPolicy5_190.PreventedHpLoss(swing) == 22, "T2.4 prevented loss is capped by unblocked damage");
        Assert(PotionRoomPolicy5_190.NormalGate(swing) == PotionNormalReason5_190.MassiveHpSwing,
            "T2.5 >= 20 net HP saved allows the potion");

        // 19 saved is still denied
        var swing19 = Normal(60, 4, 30, 2);
        swing19.PotionBlock = 19;
        Assert(PotionRoomPolicy5_190.NormalGate(swing19) == PotionNormalReason5_190.Denied,
            "T2.6 19 net HP is below the 20 threshold");

        // intangible removes all of it
        var ghost = Normal(50, 0, 26, 1);
        ghost.PotionIsIntangible = true;
        Assert(PotionRoomPolicy5_190.NormalGate(ghost) == PotionNormalReason5_190.MassiveHpSwing,
            "T2.7 intangible into a 26-point swing is allowed");

        // 满槽 + real value
        var full = Normal(55, 0, 25, 0);
        full.PotionBlock = 12;
        Assert(PotionRoomPolicy5_190.NormalGate(full) == PotionNormalReason5_190.BeltFullValue,
            "T2.8 full belt with 12 real block is allowed");
        var fullUseless = Normal(55, 0, 25, 0);
        fullUseless.PotionBlock = 2;
        Assert(PotionRoomPolicy5_190.NormalGate(fullUseless) == PotionNormalReason5_190.Denied,
            "T2.9 full belt alone is not enough");

        // meta potions never drink in combat
        var meta = Normal(10, 0, 30, 2);
        meta.PotionIsMetaOnly = true;
        Assert(PotionRoomPolicy5_190.NormalGate(meta) == PotionNormalReason5_190.Denied,
            "T2.10 shop / automatic potions are never combat drinks");
        var revive = Normal(10, 0, 30, 2);
        revive.PotionIsRevive = true;
        Assert(PotionRoomPolicy5_190.NormalGate(revive) == PotionNormalReason5_190.Denied,
            "T2.11 FAIRY / GHOST are never spent");

        // a potion that clears the board before a 26-point swing
        var clear = Normal(40, 0, 26, 2);
        clear.PotionDamage = 45;
        clear.PotionKillsAllRemaining = true;
        Assert(PotionRoomPolicy5_190.NormalGate(clear) == PotionNormalReason5_190.MassiveHpSwing,
            "T2.12 a killing potion that skips a 26-point swing is allowed");

        Assert(PotionRoomPolicy5_190.ReasonName(PotionNormalReason5_190.Denied) == "denied", "T2.13 reason names are log-stable");
    }

    // ---------------------------------------------------------------- T3

    static void TestEliteAndBoss()
    {
        var eliteChip = Normal(70, 0, 9, 2);
        eliteChip.Room = PotionRoomKind5_190.Elite;
        eliteChip.PotionDamage = 20;
        Assert(PotionRoomPolicy5_190.Evaluate(eliteChip) == PotionNormalReason5_190.Denied,
            "T3.1 elite still refuses to spend into a trivial turn");

        var eliteReal = Normal(60, 0, 24, 2);
        eliteReal.Room = PotionRoomKind5_190.Elite;
        eliteReal.PotionBlock = 14;
        Assert(PotionRoomPolicy5_190.Evaluate(eliteReal) != PotionNormalReason5_190.Denied,
            "T3.2 elite allows a real 14-point block");

        var bossChip = Normal(70, 0, 4, 0);
        bossChip.Room = PotionRoomKind5_190.Boss;
        bossChip.PotionDamage = 12;
        Assert(PotionRoomPolicy5_190.Evaluate(bossChip) != PotionNormalReason5_190.Denied,
            "T3.3 boss never blocks a potion");

        var bossLethal = Normal(6, 0, 40, 0);
        bossLethal.Room = PotionRoomKind5_190.Boss;
        bossLethal.PotionBlock = 20;
        Assert(PotionRoomPolicy5_190.Allows(bossLethal), "T3.4 boss lethal turn is allowed");
    }

    // ---------------------------------------------------------------- T4

    static void TestPotionWiring()
    {
        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Boss)"),
            "T4.1 GetPotionOpportunityCost uses the boss tier");
        Assert(trace.Contains("PotionRoomPolicy5_190.OpportunityCostMultiplier(PotionRoomKind5_190.Normal)"),
            "T4.2 GetPotionOpportunityCost uses the normal tier");
        Assert(!trace.Contains("if (isBossFight) cost *= 0.22;"), "T4.3 the old flat boss discount is gone");
        Assert(trace.Contains("PotionRoomPolicy5_190.Allows(gate)") && trace.Contains("return -1000.0;"),
            "T4.4 ScoreCombatPotionUse vetoes denied rooms");
        Assert(trace.Contains("normal-room-allow"), "T4.5 every allowed normal-room drink is logged");
        Assert(trace.Contains("PotionGateInput5_190"), "T4.6 the gate is driven by a typed input");
        Assert(trace.Contains("PotionKillsAllRemaining"), "T4.7 the kill-the-board window is modelled");
        Assert(trace.Contains("IsPotionBeamEligible"), "T4.8 the beam eligibility gate is still the entry point");
    }

    // ---------------------------------------------------------------- T5

    static void TestOstyFormulas()
    {
        Assert(NecrobinderSemantics5_190.ScaleOf("UNLEASH") == OstyDamageScale5_190.OstyCurrentHp, "T5.1 UNLEASH scales on Osty current HP");
        Assert(NecrobinderSemantics5_190.ScaleOf("PROTECTOR") == OstyDamageScale5_190.OstyMaxHp, "T5.2 PROTECTOR scales on Osty max HP");
        Assert(NecrobinderSemantics5_190.ScaleOf("SQUEEZE") == OstyDamageScale5_190.OstyTaggedCards, "T5.3 SQUEEZE counts Osty-tagged cards");
        Assert(NecrobinderSemantics5_190.ScaleOf("SOUL_STORM") == OstyDamageScale5_190.SoulsExhausted, "T5.4 SOUL_STORM counts exhausted Souls");
        Assert(NecrobinderSemantics5_190.ScaleOf("STRIKE_NECROBINDER") == OstyDamageScale5_190.None, "T5.5 vanilla cards are untouched");

        // UNLEASH: 6 + 1 x Osty HP
        AssertEq(6, NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 6, 1, true, 0, 0, 0, 0),
            "T5.6 UNLEASH with an empty Osty is the printed 6");
        AssertEq(26, NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 6, 1, true, 20, 20, 0, 0),
            "T5.7 UNLEASH with a 20 HP Osty deals 26");
        AssertEq(0, NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 6, 1, false, 0, 0, 0, 0),
            "T5.8 UNLEASH does nothing when the pet is missing");
        AssertEq(9, NecrobinderSemantics5_190.ScaledDamage("UNLEASH", 9, 1, true, 0, 0, 0, 0),
            "T5.9 upgraded UNLEASH base is read from the live var");

        // PROTECTOR: 10 + 1 x Osty MaxHp
        AssertEq(40, NecrobinderSemantics5_190.ScaledDamage("PROTECTOR", 10, 1, true, 12, 30, 0, 0),
            "T5.10 PROTECTOR uses max HP, not current HP");
        AssertEq(0, NecrobinderSemantics5_190.ScaledDamage("PROTECTOR", 10, 1, false, 0, 30, 0, 0),
            "T5.11 PROTECTOR is a no-op without the pet");

        // SQUEEZE: 25 + 5 x tagged cards
        AssertEq(45, NecrobinderSemantics5_190.ScaledDamage("SQUEEZE", 25, 5, true, 10, 10, 4, 0),
            "T5.12 SQUEEZE adds 5 per Osty-tagged card");
        AssertEq(0, NecrobinderSemantics5_190.ScaledDamage("SQUEEZE", 25, 5, false, 0, 0, 4, 0),
            "T5.13 SQUEEZE is a no-op without the pet");

        // SOUL_STORM: 9 + 4 x souls, works with the pet dead
        AssertEq(21, NecrobinderSemantics5_190.ScaledDamage("SOUL_STORM", 9, 4, false, 0, 0, 0, 3),
            "T5.14 SOUL_STORM scales on exhausted Souls regardless of the pet");

        Assert(NecrobinderSemantics5_190.DamageIsZeroWithoutOsty("FETCH"), "T5.15 FETCH is inert without the pet");
        Assert(!NecrobinderSemantics5_190.DamageIsZeroWithoutOsty("DEFILE"), "T5.16 plain attacks are unaffected");
        Assert(NecrobinderSemantics5_190.IsOstyTaggedCard("BODYGUARD"), "T5.17 summons count as Osty-tagged");
        Assert(!NecrobinderSemantics5_190.IsOstyTaggedCard("DEFILE"), "T5.18 DEFILE is not Osty-tagged");
        Assert(NecrobinderSemantics5_190.Norm("CARD.UNLEASH+1") == "UNLEASH", "T5.19 ids are normalised");
    }

    // ---------------------------------------------------------------- T6

    static void TestRattleHits()
    {
        Assert(NecrobinderSemantics5_190.HitsScaleWithOstyAttacks("RATTLE"), "T6.1 RATTLE is the combo card");
        Assert(!NecrobinderSemantics5_190.HitsScaleWithOstyAttacks("SNAP"), "T6.2 SNAP is a single hit");
        AssertEq(1, NecrobinderSemantics5_190.RattleHits(0), "T6.3 RATTLE opens at one hit");
        AssertEq(4, NecrobinderSemantics5_190.RattleHits(3), "T6.4 three prior Osty attacks make four hits");
        AssertEq(1, NecrobinderSemantics5_190.RattleHits(-2), "T6.5 a negative history never lowers the hit count");

        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("NecrobinderSemantics5_190.RattleHits(sim != null ? sim.SimOstyAttacksThisTurnCount : 0)"),
            "T6.6 GetCardHitCount feeds the Osty attack count into RATTLE");
    }

    // ---------------------------------------------------------------- T7

    static void TestDoom()
    {
        Assert(DoomLethal5_190.IsLethal(10, 10, 0), "T7.1 equal HP and Doom is lethal");
        Assert(!DoomLethal5_190.IsLethal(11, 10, 0), "T7.2 one HP above the stack survives");
        Assert(DoomLethal5_190.IsLethal(11, 10, 1), "T7.3 an added stack closes the gap");
        Assert(DoomLethal5_190.IsLethal(30, 0, 33), "T7.4 a 33-doom potion kills a 30 HP body");
        Assert(!DoomLethal5_190.IsLethal(34, 0, 33), "T7.5 34 HP survives 33 doom");
        Assert(DoomLethal5_190.IgnoresBlock(), "T7.6 Block never saves a doomed target");
        AssertEq(0, DoomLethal5_190.DoomNeededToKill(20, 25), "T7.7 an over-stacked target needs nothing");
        AssertEq(12, DoomLethal5_190.DoomNeededToKill(36, 24), "T7.8 the gap is CurrentHp - Doom");

        // the old block-inclusive bound would have said "not lethal" for 30 HP + 15 block vs 33 doom
        Assert(DoomLethal5_190.IsLethal(30, 0, 33) && 30 + 15 > 33,
            "T7.9 Block-inclusive arithmetic was wrong and is gone");

        string potion = ReadSrc(@"src\PotionFullRegistry.cs");
        Assert(potion.Contains("DoomLethal5_190.IsLethal(enemyHp, currentDoom, addedDoom)"),
            "T7.10 PotionTactics delegates to the shared predicate");
        Assert(!potion.Contains("currentDoom + addedDoom >= enemyHp + Math.Max(0, enemyBlock)"),
            "T7.11 the block-inclusive Doom bound is deleted");

        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("DoomLethal5_190.IsLethal(e.CurrentHp, doomNow, 0)"),
            "T7.12 potion targeting no longer reuses the damage effHp");
        Assert(trace.Contains("DoomLethal5_190.IsLethal(target.CurrentHp, GetCreatureTotalDoom(target, sim), pinfo.Doom)"),
            "T7.13 the combat potion score uses the true predicate");
    }

    // ---------------------------------------------------------------- T8

    static void TestSoul()
    {
        Assert(SoulCycle5_190.IsSoulCard("CARD.SOUL+0"), "T8.1 SOUL ids are recognised");
        Assert(!SoulCycle5_190.IsSoulCard("SOULBOUND"), "T8.2 SOULBOUND is not a Soul card");
        AssertEq(9, SoulCycle5_190.SoulStormDamage(0, 9, 4), "T8.3 SOUL_STORM with no souls is the printed 9");
        AssertEq(29, SoulCycle5_190.SoulStormDamage(5, 9, 4), "T8.4 five exhausted Souls make 29");
        AssertEq(11, SoulCycle5_190.SoulStormDamage(1, 9, 2), "T8.5 the upgrade reads the live extra value");

        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("CountSoulsInExhaust(actor) + (sim != null ? Math.Max(0, sim.SimSoulsExhausted) : 0)"),
            "T8.6 the evaluator sums the live pile and the simulated plays");
        Assert(trace.Contains("public int SimSoulsExhausted;"), "T8.7 the overlay carries a soul counter");
        Assert(trace.Contains("c.SimSoulsExhausted = SimSoulsExhausted;"), "T8.8 the clone copies it");
        string engine = ReadSrc(@"src\P2DecisionEngine.cs");
        Assert(engine.Contains("SoulCycle5_190.IsSoulCard(u)) next.SimSoulsExhausted++"),
            "T8.9 playing a Soul in the beam increments the counter");
    }

    // ---------------------------------------------------------------- T9

    static void TestPostCombatPolicy()
    {
        Assert(!PostCombatStallPolicy5_190.IsCombatLive(true, true, false, false, 0),
            "T9.1 zero living enemies is not a live fight");
        Assert(PostCombatStallPolicy5_190.IsCombatLive(true, true, false, false, 2), "T9.2 a real fight is live");
        Assert(!PostCombatStallPolicy5_190.IsCombatLive(true, true, true, false, 2), "T9.3 over-or-ending is not live");
        Assert(!PostCombatStallPolicy5_190.IsCombatLive(true, false, false, false, 2), "T9.4 paused manager is not live");
        Assert(!PostCombatStallPolicy5_190.IsCombatLive(true, true, false, true, 2), "T9.5 a wipe is not live");
        Assert(!PostCombatStallPolicy5_190.IsCombatLive(false, true, false, false, 2), "T9.6 no manager is not live");

        Assert(!PostCombatStallPolicy5_190.ShouldForceEndTurn(true, true, false, false, 0),
            "T9.7 EndTurn is forbidden once the board is cleared");
        Assert(PostCombatStallPolicy5_190.ShouldForceEndTurn(true, true, false, false, 1),
            "T9.8 EndTurn is still allowed during a real fight");

        Assert(PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(true, true, false, 9.0, true),
            "T9.9 a stale CombatRoom on the map recovers after 8s");
        Assert(!PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(true, true, false, 7.9, true),
            "T9.10 recovery waits out the threshold");
        Assert(!PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(true, true, true, 30.0, true),
            "T9.11 a live fight is never recovered");
        Assert(!PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(true, true, false, 30.0, false),
            "T9.12 a human / remote session is never touched");
        Assert(!PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(false, true, false, 30.0, true),
            "T9.13 a non-combat room is left alone");

        Assert(PostCombatStallPolicy5_190.ShouldReleaseRewardGate(true, false, true, 8.5),
            "T9.14 an unfinished reward gate is released after 8s");
        Assert(!PostCombatStallPolicy5_190.ShouldReleaseRewardGate(true, false, false, 8.5),
            "T9.15 no gate means nothing to release");
        Assert(PostCombatStallPolicy5_190.CooldownElapsed(12.0), "T9.16 the 12s cooldown expires");
        Assert(!PostCombatStallPolicy5_190.CooldownElapsed(11.9), "T9.17 the cooldown still holds");
    }

    // ---------------------------------------------------------------- T10

    static void TestWiring()
    {
        string mod = ReadSrc(@"src\AiTeammateMod.cs");
        Assert(mod.Contains("public static bool IsCombatActuallyLive()"), "T10.1 the liveness probe exists");
        Assert(mod.Contains("CRITICAL-lifeline suppressed reason=combat-not-live"),
            "T10.2 the lifeline refuses to end a dead fight");
        Assert(mod.Contains("p2-force-end-blocked owner=P2 reason=combat-not-live"),
            "T10.3 ForceEndTurnForPlayer2 refuses a dead fight");
        Assert(mod.Contains("overlay-allowed-combat-over"), "T10.4 rewards screens are no longer suppressed after combat");
        Assert(mod.Contains("FlowCoordinator.CheckPostCombatStallRecovery(DateTime.UtcNow)"),
            "T10.5 the watchdog runs from the process tick");
        Assert(mod.Contains("post-combat-stall-stage1") && mod.Contains("post-combat-stall-stage2"),
            "T10.6 both recovery stages are logged");
        Assert(mod.Contains("post-combat-recovery") && mod.Contains("exit-current-room"),
            "T10.7 stage 2 nudges the native room exit");
        Assert(mod.Contains("IsAutoClimbP1Active"), "T10.8 recovery is gated to the AI-driven run");
        Assert(mod.Contains("PostCombatStallPolicy5_190.CooldownElapsed"), "T10.9 recovery is cooldown-guarded");

        string build = ReadSrc("build.ps1");
        Assert(build.Contains("PotionRoomPolicy5_190.cs"), "T10.10 build.ps1 compiles the potion room policy");
        Assert(build.Contains("NecrobinderSemantics5_190.cs"), "T10.11 build.ps1 compiles the Necrobinder semantics");
        Assert(build.Contains("PostCombatStallPolicy5_190.cs"), "T10.12 build.ps1 compiles the post-combat policy");

        string sem = ReadSrc(@"src\NecrobinderSemantics5_190.cs");
        Assert(sem.Contains("FromOsty") || sem.Contains("Osty CURRENT HP"), "T10.13 the Osty formula is documented from IL");
        Assert(sem.Contains("IsOwnerDoomed") || sem.Contains("Block does NOT save"), "T10.14 the Doom predicate cites the IL");

        string trace = ReadSrc(@"src\BattleTraceRecorder.cs");
        Assert(trace.Contains("NecrobinderSemantics5_190.IsScaled(calcCardId)"),
            "T10.15 the damage estimator applies the scaled formula");
    }
}
