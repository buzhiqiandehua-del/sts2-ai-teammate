using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AiTeammate;
using MegaCrit.Sts2.Core.Models;

// ============================================================================
// Directive #5.177 acceptance suite.
//   T1 - LocalDuoHost false-observer fix (local loopback duo is NOT remote).
//   T2 - Act 2 (Hive) registry audit (20 encounters / 26 monsters) + mechanics.
//   T3 - wiring checks (the semantics are actually reachable from the live scorer).
// ============================================================================
public static class Test5177Unit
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
    static void AssertNear(double a, double b, double eps, string name)
    {
        Assert(Math.Abs(a - b) <= eps, string.Format("{0} (left={1:F2} ~ right={2:F2})", name, a, b));
    }
    static string ReadFile(string p)
    {
        try { return File.ReadAllText(p); } catch { return ""; }
    }
    static Type[] StsTypes()
    {
        try { return typeof(CardModel).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(x => x != null).ToArray(); }
    }

    static int RunTests()
    {
        Console.WriteLine("========== 5.177 LocalDuoHost observer fix + Act 2 Hive ==========");

        // ---------------- T1: LocalDuoHost must never look like remote multiplayer ----------------
        ObserverModeConfig auto = new ObserverModeConfig();   // observerOnlyMode=false, auto=true

        ObserverRuntimeInfo duo = new ObserverRuntimeInfo();
        duo.HasNetService = true;
        duo.NetGameType = 2;                       // real NetHostGameService => Host
        duo.IsSingleplayerOrFakeMultiplayer = false;
        duo.PlayerCount = 2;
        duo.IsLocalDuoHostActive = true;
        Assert(!ObserverMode.IsRealRemoteMultiplayer(duo),
            "T1.1 local duo host (Host/2 players, not fake-singleplayer) is NOT real remote multiplayer");
        Assert(!ObserverMode.IsObserverOnlyActive(auto, duo),
            "T1.2 local duo host keeps AI/AutoClimb alive (no auto-remote-protection) -> Neow relic picked");
        Assert(ObserverMode.LastDecisionReason != "auto-remote-protection",
            "T1.3 local duo host never reports auto-remote-protection as the decision reason");

        ObserverRuntimeInfo duoClient = new ObserverRuntimeInfo();
        duoClient.HasNetService = true;
        duoClient.NetGameType = 3;
        duoClient.IsSingleplayerOrFakeMultiplayer = false;
        duoClient.PlayerCount = 4;
        duoClient.IsLocalDuoHostActive = true;
        Assert(!ObserverMode.IsRealRemoteMultiplayer(duoClient),
            "T1.4 local duo host is not remote even at 4 party slots / Client net type");

        ObserverRuntimeInfo realHost = new ObserverRuntimeInfo();
        realHost.HasNetService = true;
        realHost.NetGameType = 2;
        realHost.IsSingleplayerOrFakeMultiplayer = false;
        realHost.PlayerCount = 2;
        realHost.IsLocalDuoHostActive = false;
        Assert(ObserverMode.IsRealRemoteMultiplayer(realHost),
            "T1.5 genuine Steam Host room is still real remote multiplayer");
        Assert(ObserverMode.IsObserverOnlyActive(auto, realHost),
            "T1.6 genuine Steam Host room still auto-enters read-only observer (friend protected)");

        ObserverRuntimeInfo realClient = new ObserverRuntimeInfo();
        realClient.HasNetService = true;
        realClient.NetGameType = 3;
        realClient.IsSingleplayerOrFakeMultiplayer = false;
        realClient.PlayerCount = 2;
        realClient.IsLocalDuoHostActive = false;
        Assert(ObserverMode.IsObserverOnlyActive(auto, realClient),
            "T1.7 genuine Steam Client room still auto-enters read-only observer");

        ObserverModeConfig manual = new ObserverModeConfig();
        manual.ObserverOnlyMode = true;
        Assert(ObserverMode.IsObserverOnlyActive(manual, duo),
            "T1.8 manual observerOnlyMode is still respected inside a local duo room");

        // Local singleplayer unaffected.
        ObserverRuntimeInfo solo = new ObserverRuntimeInfo();
        Assert(!ObserverMode.IsObserverOnlyActive(auto, solo),
            "T1.9 local singleplayer still AI-controlled");

        // Wiring: the runtime detection actually consults LocalDuoHost.
        string observerSrc = ReadFile(@"F:\dev\AiTeammate\src\ObserverMode.cs");
        string duoSrc = ReadFile(@"F:\dev\AiTeammate\src\LocalDuoHost.cs");
        Assert(duoSrc.Contains("public static bool IsLocalDuoHostActive"),
            "T1.10 LocalDuoHost exposes IsLocalDuoHostActive");
        Assert(duoSrc.Contains("AITEAMMATE_AUTO_TEST_DUO") && duoSrc.Contains("AITEAMMATE_DUAL_AI_AUTOCLIMB")
            && duoSrc.Contains("AITEAMMATE_DUAL_AI_CLIMB"),
            "T1.11 IsLocalDuoHostActive honours the three dual-AI env flags");
        Assert(observerSrc.Contains("IsLocalDuoHostActive") && observerSrc.Contains("LocalDuoHost.IsLocalDuoHostActive"),
            "T1.12 ObserverMode.DetectRuntime reads LocalDuoHost.IsLocalDuoHostActive");
        Assert(observerSrc.Contains("IsLocalLoopbackNetService"),
            "T1.13 ObserverMode double-checks the run net service is our loopback host");
        Assert(observerSrc.Contains("[AiTeammate][Observer] active={0} reason={1} localDuo={2} netType={3} party={4}"),
            "T1.14 one-line observer diagnostic log with the exact directive format");

        // ---------------- T2: Act 2 (Hive) registry audit ----------------
        Assert(Act2HiveMonsterRegistry.EncounterCount == 20,
            "T2.1 registry declares exactly 20 Hive encounters (got " + Act2HiveMonsterRegistry.EncounterCount + ")");
        Assert(Act2HiveMonsterRegistry.MonsterCount == 26,
            "T2.2 registry declares exactly 26 Hive monsters (got " + Act2HiveMonsterRegistry.MonsterCount + ")");

        HashSet<string> uniqMon = new HashSet<string>();
        foreach (HiveMonsterSpec m in Act2HiveMonsterRegistry.Monsters) uniqMon.Add(m.Name);
        Assert(uniqMon.Count == 26, "T2.3 the 26 registry monster names are unique");
        HashSet<string> uniqEnc = new HashSet<string>();
        foreach (HiveEncounterSpec e in Act2HiveMonsterRegistry.Encounters) uniqEnc.Add(e.Encounter);
        Assert(uniqEnc.Count == 20, "T2.4 the 20 registry encounter names are unique");

        string[] unclassified;
        string[] missing;
        int uc = Act2HiveMonsterRegistry.FindUnclassifiedHiveMonsters(out unclassified, out missing);
        HiveAuditResult audit = Act2HiveMonsterRegistry.LastAudit;
        Console.WriteLine("   audit: encounters=" + audit.LiveEncounterCount + " monsters=" + audit.LiveMonsterCount
            + " unclassified=" + uc + " missing=" + missing.Length + " err=" + audit.Error);
        Assert(string.IsNullOrEmpty(audit.Error), "T2.5 reflection audit completed without error (" + audit.Error + ")");
        Assert(audit.LiveEncounterCount == 20,
            "T2.6 Hive.GenerateAllEncounters() yields 20 encounters (got " + audit.LiveEncounterCount + ")");
        Assert(audit.LiveMonsterCount == 26,
            "T2.7 Hive encounters spawn 26 distinct monsters (got " + audit.LiveMonsterCount + ")");
        Assert(uc == 0, "T2.8 FindUnclassifiedHiveMonsters == 0 (26/26 classified, got " + uc + ")");
        Assert(missing.Length == 0, "T2.9 no stale registry monsters missing from sts2.dll");
        Assert(audit.EncounterMismatch.Count == 0,
            "T2.10 registry encounter names match GenerateAllEncounters exactly");

        // Required monsters from the directive are all present.
        string[] required = new string[] { "ToughEgg", "Parafright", "DecimillipedeSegmentFront",
            "DecimillipedeSegmentMiddle", "DecimillipedeSegmentBack", "KnowledgeDemon", "TheInsatiable",
            "SpinyToad", "Chomper", "Myte", "Exoskeleton", "ThievingHopper", "Tunneler", "LouseProgenitor",
            "BowlbugRock", "HunterKiller", "Entomancer", "InfestedPrism", "Crusher", "Rocket", "TheObscura",
            "Ovicopter", "SlumberingBeetle" };
        int found = 0;
        foreach (string r in required)
        {
            HiveMonsterSpec spec;
            if (Act2HiveMonsterRegistry.TryGetMonster(r, out spec)) found++;
        }
        Assert(found == required.Length, "T2.11 all directive-named monsters are registered (" + found + "/" + required.Length + ")");

        // Every Act-2 power name must exist in sts2.dll.
        Type[] all = StsTypes();
        int powerFound = 0;
        foreach (string p in Act2HiveMonsterRegistry.HivePowers)
            if (all.Any(t => t != null && t.Name == p)) powerFound++;
        Assert(powerFound == Act2HiveMonsterRegistry.HivePowers.Length,
            "T2.12 every registered Act-2 power exists in sts2.dll (" + powerFound + "/" + Act2HiveMonsterRegistry.HivePowers.Length + ")");

        // ---------------- T2.13 HardToKillPower (Exoskeleton, cap 9) ----------------
        AssertNear(HiveMechanics.EstimateHardToKilledDamage(30, 1, 9), 9.0, 0.001,
            "T2.13 single 30-damage hit is capped to 9 by HardToKillPower(9)");
        AssertNear(HiveMechanics.EstimateHardToKilledDamage(5, 3, 9), 15.0, 0.001,
            "T2.14 3x5 multi-hit deals 15 > 9 into the same cap");
        AssertGt(HiveMechanics.EstimateHardToKilledDamage(5, 3, 9), HiveMechanics.EstimateHardToKilledDamage(30, 1, 9),
            "T2.15 multi-hit strictly beats the big single hit against a cap body");
        AssertNear(HiveMechanics.HardToKillOverflow(30, 1, 9), 21.0, 0.001,
            "T2.16 overflow waste is exactly 30-9 = 21");
        AssertNear(HiveMechanics.CapPerHit(30, 0), 30.0, 0.001,
            "T2.17 no cap when HardToKill is absent");

        // ---------------- T2.18 FlutterPower (ThievingHopper) ----------------
        int stripped; bool stun;
        double f1 = HiveMechanics.EstimateFlutterDamage(10, 1, 2, out stripped, out stun);
        AssertNear(f1, 5.0, 0.001, "T2.18 flutter halves a single hit (10 -> 5)");
        Assert(stripped == 1 && !stun, "T2.19 one hit strips one stack, no stun yet");
        double f2 = HiveMechanics.EstimateFlutterDamage(4, 4, 2, out stripped, out stun);
        AssertNear(f2, 12.0, 0.001, "T2.20 4x4 through 2 flutter stacks = 2*2 + 2*4 = 12");
        Assert(stripped == 2 && stun, "T2.21 two cheap hits break the flutter and stun the hopper");
        double f3 = HiveMechanics.EstimateFlutterDamage(4, 4, 0, out stripped, out stun);
        AssertNear(f3, 16.0, 0.001, "T2.22 broken flutter no longer halves damage");
        Assert(!stun, "T2.23 no double stun once the flutter is already gone");
        Assert(HiveMechanics.FlutterHitsNeeded(3) == 3, "T2.24 three more hits are needed at 3 stacks");

        // ---------------- T2.25 BurrowedPower (Tunneler) ----------------
        Assert(HiveMechanics.CanBreakBurrow(18, 15), "T2.25 burrow is breakable when this turn's damage >= block");
        Assert(!HiveMechanics.CanBreakBurrow(14, 15), "T2.26 burrow is not breakable below its block");
        AssertGt(HiveMechanics.BurrowPriorityFactor(18, 15, 0), 1.0,
            "T2.27 a shell-breaking card gets a priority boost (stun)");
        Assert(HiveMechanics.BurrowPriorityFactor(4, 20, 4) < 1.0,
            "T2.28 a hopeless poke into a 20-block shell is de-prioritised");
        AssertGt(HiveMechanics.BurrowPriorityFactor(18, 15, 0), HiveMechanics.BurrowPriorityFactor(4, 20, 4),
            "T2.29 break-stun ranks far above chip");

        // ---------------- T2.30 CurlUpPower / ImbalancedPower ----------------
        Assert(HiveMechanics.CurlUpBlock(5, false) == 5, "T2.30 curl-up grants its block on the first hit");
        Assert(HiveMechanics.CurlUpBlock(5, true) == 0, "T2.31 curl-up never grants twice");
        AssertNear(HiveMechanics.ImbalancedStunValue(12, 0), 24.0, 0.001,
            "T2.32 fully blocking BowlbugRock saves this attack AND the next (2x)");
        AssertNear(HiveMechanics.ImbalancedStunValue(12, 3), 0.0, 0.001,
            "T2.33 a partial block never stuns (no fake value)");

        // ---------------- T2.34 TenderPower (HunterKiller) ----------------
        Assert(HiveMechanics.TenderStrengthAfter(5, 1, 3) == 2,
            "T2.34 three cards under Tender(1) cost 3 Strength");
        Assert(HiveMechanics.TenderDexterityAfter(4, 1, 4) == 0,
            "T2.35 four cards under Tender(1) cost 4 Dexterity");
        AssertGt(HiveMechanics.TenderOrderingAdjustment(20, 0, 0, false), 0.0,
            "T2.36 a big attack wants to be played first on a Tender turn");
        Assert(HiveMechanics.TenderOrderingAdjustment(3, 0, 1, true) < 0.0,
            "T2.37 a 0-cost cantrip after the first card is penalised on a Tender turn");

        // ---------------- T2.38 PersonalHivePower (Entomancer) ----------------
        Assert(HiveMechanics.PersonalHiveDazed(4, 2) == 8, "T2.38 4 hits x 2 = 8 Dazed shuffled in");
        double hiveSingle = HiveMechanics.ScorePersonalHiveChoice(18, 1, 2);
        double hiveMulti = HiveMechanics.ScorePersonalHiveChoice(20, 4, 2);
        AssertNear(hiveSingle, 12.0, 0.001, "T2.39 a single 18 only pays 2 Dazed");
        AssertGt(hiveSingle, hiveMulti,
            "T2.40 18-damage single beats 4x5 against PersonalHive (Dazed pollution priced in)");

        // ---------------- T2.41 VitalSparkPower / Tainted ----------------
        Assert(HiveMechanics.VitalSparkTaintedDamage(2, 1, 1) == 2,
            "T2.41 two Tainted Skills cost 2 extra HP");
        Assert(HiveMechanics.VitalSparkTaintedDamage(0, 3, 2) == 0,
            "T2.42 no Skills => no Tainted damage");

        // ---------------- T2.43 SurroundedPower / BackAttack (KaiserCrab) ----------------
        AssertNear(HiveMechanics.BackAttackIncomingFactor(true), 1.5, 0.001,
            "T2.43 a back-attack arm hits for +50%");
        AssertNear(HiveMechanics.BackAttackIncomingFactor(false), 1.0, 0.001,
            "T2.44 a faced arm hits normally");
        AssertNear(HiveMechanics.SurroundedFlipSaving(20, true), 10.0, 0.001,
            "T2.45 turning to face a 20-damage arm saves exactly 10");
        AssertNear(HiveMechanics.SurroundedFlipSaving(20, false), 0.0, 0.001,
            "T2.46 no saving when we already face it");

        // ---------------- T2.47 IllusionPower / MinionPower (TheObscura) ----------------
        double illusionAdd = HiveMechanics.IllusionFocusFactor(true, true, false);
        double obscureLeader = HiveMechanics.IllusionFocusFactor(false, true, false);
        AssertGt(obscureLeader, illusionAdd * 3.0,
            "T2.47 TheObscura focus greatly outranks the reviving Parafright");
        AssertNear(illusionAdd, 0.25, 0.001, "T2.48 a reviving add is heavily discounted");
        AssertGt(HiveMechanics.IllusionFocusFactor(true, false, false), illusionAdd,
            "T2.49 once the mother dies the add stops reviving and becomes a normal target");

        // ---------------- T2.50 ReattachPower (Decimillipede) ----------------
        AssertGt(HiveMechanics.ReattachFocusFactor(1, 2, false), 1.5,
            "T2.50 one segment left after two kills is top priority (close it out)");
        AssertGt(HiveMechanics.ReattachFocusFactor(1, 2, false), HiveMechanics.ReattachFocusFactor(3, 0, false),
            "T2.51 finishing the last segment outranks even spreading damage at full health");
        AssertGt(HiveMechanics.ReattachFocusFactor(3, 0, true), HiveMechanics.ReattachFocusFactor(3, 0, false),
            "T2.52 AoE is preferred while all three segments stand");

        // ---------------- T2.53 HatchPower (Ovicopter + ToughEgg) ----------------
        AssertNear(HiveMechanics.HatchEggPriority(1, true, true, false), 1.5, 0.001,
            "T2.53 an egg that hatches next turn and dies to this card is a must-kill");
        Assert(HiveMechanics.HatchEggPriority(3, true, true, false) < 1.0,
            "T2.54 a healthy egg while the mother lives is a distraction");
        AssertNear(HiveMechanics.HatchEggPriority(1, true, true, true), 0.0, 0.001,
            "T2.55 a lethal line on the mother ignores the egg entirely");

        // ---------------- T2.56 SlumberPower (SlumberingBeetle) ----------------
        Assert(HiveMechanics.ShouldNotWakeSlumberingBeetle(true, 8, 86, false),
            "T2.56 poking the sleeping beetle while an awake bowlbug exists is a net loss");
        Assert(!HiveMechanics.ShouldNotWakeSlumberingBeetle(true, 90, 86, false),
            "T2.57 a lethal hit on the beetle is always allowed");
        Assert(!HiveMechanics.ShouldNotWakeSlumberingBeetle(false, 8, 86, false),
            "T2.58 with nothing else awake the beetle is a legal target");
        Assert(!HiveMechanics.ShouldNotWakeSlumberingBeetle(true, 8, 86, true),
            "T2.59 utility cards (block / debuff) are never suppressed");

        // ---------------- T2.60 Thorns (SpinyToad) ----------------
        AssertNear(HiveMechanics.ThornsSelfDamage(3, 3), 9.0, 0.001,
            "T2.60 3 hits into 3 Thorns costs 9 HP");

        // ---------------- T3: wiring ----------------
        string traceSrc = ReadFile(@"F:\dev\AiTeammate\src\BattleTraceRecorder.cs");
        string engineSrc = ReadFile(@"F:\dev\AiTeammate\src\P2DecisionEngine.cs");
        string hiveSrc = ReadFile(@"F:\dev\AiTeammate\src\Act2HiveSemantics.cs");

        Assert(traceSrc.Contains("public readonly Dictionary<Creature, int> SimFlutterRemaining"),
            "T3.1 SimCombatOverlay tracks SimFlutterRemaining");
        Assert(traceSrc.Contains("public readonly HashSet<Creature> SimStunnedEnemies"),
            "T3.2 SimCombatOverlay tracks SimStunnedEnemies");
        Assert(traceSrc.Contains("public int SimTenderPlays") && traceSrc.Contains("SimPersonalHiveHits")
            && traceSrc.Contains("SimSurroundedFlipped") && traceSrc.Contains("SimBurrowedBroken"),
            "T3.3 SimCombatOverlay tracks Tender/PersonalHive/Surrounded/Burrowed state");
        Assert(traceSrc.Contains("Act2HiveSemantics.FlutterRemaining(target, sim)"),
            "T3.4 EstimateCardEffectiveDamage uses the explicit Flutter tracker");
        Assert(traceSrc.Contains("Act2HiveSemantics.GetBackAttackMultiplier(enemy)"),
            "T3.5 enemy intent damage applies the KaiserCrab back-attack 1.5x");
        Assert(traceSrc.Contains("Act2HiveSemantics.ScorePlayAdjustment("),
            "T3.6 ScoreCombatCardPlay applies the Act-2 score adjustment");
        Assert(engineSrc.Contains("Act2HiveSemantics.ApplyCardPlayToSim("),
            "T3.7 the search tree applies Act-2 per-card reactions");
        Assert(hiveSrc.Contains("next.SimStrengthDelta -= tender") && hiveSrc.Contains("next.SimDexterityDelta -= tender")
            && hiveSrc.Contains("HiveMechanics.TenderOrderingAdjustment"),
            "T3.8 TenderPower drains SimStrengthDelta/SimDexterityDelta per card");
        Assert(hiveSrc.Contains("next.SimStunnedEnemies.Add(en)") && hiveSrc.Contains("next.SimEnemyStunned.Add(en)"),
            "T3.9 flutter/burrow breaks land in SimStunnedEnemies (and the legacy stun set)");
        Assert(hiveSrc.Contains("FindUnclassifiedHiveMonsters") && hiveSrc.Contains("GenerateAllEncounters"),
            "T3.10 registry audit is driven by Hive.GenerateAllEncounters()");

        Console.WriteLine("");
        Console.WriteLine("RESULT passed=" + Passed + " failed=" + Failed);
        return Failed == 0 ? 0 : 1;
    }
}
