#!/usr/bin/env python3
"""Directive #5.237 verification suite:
1. PotionRoomPolicy5_190:
   - Elite room denies PotionKillsAllRemaining when unblocked==0 / preventedElite < 8 / unblocked < 20,
     and allows when unblocked >= 20, preventedElite >= 8, or IsLethalNow.
   - Normal room full belt denies kill/damage potion when unblocked <= 0 && EnemyTotalEffectiveHp <= 20
     (unless EnemySnowballThreatNextTurn == true).
2. LearnedValueStore.ApplyCombatAttackIntentModifiers Weak damage calculation:
   - existingWeak == true with raw base 8.0 returns exact 6.0 (floor(8*0.75)), NOT 8.0.
   - Multi-hit Weak floors per-hit (10 over 2 hits => floor(5*0.75)*2 = 6.0).
   - baseAlreadyIncludesExistingWeak == true prevents double-Weak (6.0 stays 6.0).
   - LocalDuoHost.InvalidateBotCombatPlans increments CoopPlanStateVersion immediately.
3. FlowPatches.TreasureVoteRetryPolicy5_237:
   - Rendered 0.5s polling gate.
   - Retry allowed after >= 1.5s when voteReceived == false (cooldown < 1.5s suppresses spam; voteReceived == true stops retries).
   - P1-taken index avoidance selects highest unclaimed relic index when alternatives exist.
"""

import json
import os
import subprocess

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"


CS_TEST = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5237Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(stsDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(modDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. PotionRoomPolicy5_190: Elite & Normal full-belt kill-all guard
        var eliteBlockedLow = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            ActorHp = 55,
            ActorBlock = 15,
            TotalIncoming = 12.0,
            EmptyPotionSlots = 1,
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 18,
            PotionDamage = 20,
            PotionKillsAllRemaining = true
        };
        Check(!PotionRoomPolicy5_190.Allows(eliteBlockedLow),
            "Elite room denies kill-all potion when unblocked == 0 & blocked completely");

        var eliteSmallUnblocked = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            ActorHp = 55,
            ActorBlock = 10,
            TotalIncoming = 15.0, // unblocked = 5 < 8
            EmptyPotionSlots = 1,
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 15,
            PotionDamage = 20,
            PotionKillsAllRemaining = true
        };
        Check(!PotionRoomPolicy5_190.Allows(eliteSmallUnblocked),
            "Elite room denies kill-all potion when prevented < 8 and unblocked < 20");

        var eliteHeavySwing = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            ActorHp = 55,
            ActorBlock = 0,
            TotalIncoming = 22.0, // unblocked = 22 >= 20
            EmptyPotionSlots = 1,
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 18,
            PotionDamage = 20,
            PotionKillsAllRemaining = true
        };
        Check(PotionRoomPolicy5_190.Allows(eliteHeavySwing),
            "Elite room allows kill-all potion when unblocked >= 20");

        var eliteLethal = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            ActorHp = 6,
            ActorBlock = 0,
            TotalIncoming = 7.0, // lethal now (prevented=7 < 8, unblocked < 20)
            EmptyPotionSlots = 1,
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 12,
            PotionDamage = 20,
            PotionKillsAllRemaining = true
        };
        Check(PotionRoomPolicy5_190.Allows(eliteLethal),
            "Elite room allows kill-all potion when IsLethalNow is true");

        var normalFullBeltBlockedTrash = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 60,
            ActorBlock = 10,
            TotalIncoming = 8.0, // unblocked = 0
            EmptyPotionSlots = 0, // full belt
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 16, // <= 20
            PotionDamage = 20,
            PotionKillsAllRemaining = true
        };
        Check(!PotionRoomPolicy5_190.Allows(normalFullBeltBlockedTrash),
            "Normal full-belt room denies kill potion on blocked <= 20 HP trash");

        var normalFullBeltHighHp = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 60,
            ActorBlock = 10,
            TotalIncoming = 8.0,
            EmptyPotionSlots = 0,
            LivingEnemies = 1,
            EnemyTotalEffectiveHp = 35,
            PotionDamage = 20, // >= 35/2
            PotionKillsAllRemaining = false
        };
        Check(PotionRoomPolicy5_190.Allows(normalFullBeltHighHp),
            "Normal full-belt room allows meaningful potion when EnemyTotalEffectiveHp > 20");

        // 2. Weak damage calculation & plan cache invalidation
        double raw8ExistingWeak = LearnedValueStore.ApplyCombatAttackIntentModifiers(
            8.0, 1, 0, false, true, false, false, 0);
        Check(Math.Abs(raw8ExistingWeak - 6.0) < 1e-6,
            "ApplyCombatAttackIntentModifiers(8.0, existingWeak=true) == 6.0 (got " + raw8ExistingWeak + ")");

        double multi5x2ExistingWeak = LearnedValueStore.ApplyCombatAttackIntentModifiers(
            10.0, 2, 0, false, true, false, false, 0);
        Check(Math.Abs(multi5x2ExistingWeak - 6.0) < 1e-6,
            "Multi-hit Weak floors per-hit: 5x2 with existingWeak == 6.0 (got " + multi5x2ExistingWeak + ")");

        double liveAlreadyWeakened = LearnedValueStore.ApplyCombatAttackIntentModifiers(
            6.0, 1, 0, false, true, false, false, 0, true);
        Check(Math.Abs(liveAlreadyWeakened - 6.0) < 1e-6,
            "baseAlreadyIncludesExistingWeak=true preserves exact 6.0 without double-Weak");

        int vBefore = LocalDuoHost.CoopPlanStateVersion;
        LocalDuoHost.InvalidateBotCombatPlans("unit-test-weak");
        Check(LocalDuoHost.CoopPlanStateVersion == vBefore + 1,
            "InvalidateBotCombatPlans immediately increments CoopPlanStateVersion");

        // 3. TreasureRoom rendered 0.5s polling + 1.5s retry on voteReceived==false + P1-taken index avoidance
        Check(!FlowPatches.TreasureVoteRetryPolicy5_237.ShouldPollRenderedTreasureRoom(true, false, true, true, true, 10.2, 10.0),
            "Rendered treasure poll throttles calls within 0.5s");
        Check(FlowPatches.TreasureVoteRetryPolicy5_237.ShouldPollRenderedTreasureRoom(true, false, true, true, true, 10.55, 10.0),
            "Rendered treasure poll triggers after 0.5s when collection open and bot unvoted");
        Check(!FlowPatches.TreasureVoteRetryPolicy5_237.ShouldPollRenderedTreasureRoom(true, false, true, true, false, 12.0, 10.0),
            "Rendered treasure poll stops once all bots voted");

        FlowPatches.TreasureVoteRetryPolicy5_237.Reset();
        int att1, att2, att3, att4;
        bool try1 = FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 100.0, out att1);
        bool try2TooSoon = FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 100.8, out att2);
        bool try3After15s = FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 101.6, out att3);
        bool try4Confirmed = FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, true, 102.0, out att4);
        Check(try1 && att1 == 1, "Treasure vote permits initial attempt (attempt=1)");
        Check(!try2TooSoon, "Treasure vote applies 1.5s cooldown backoff while voteReceived==false");
        Check(try3After15s && att3 == 2, "Treasure vote retries automatically after 1.5s when voteReceived stays false");
        Check(!try4Confirmed, "Treasure vote locks cleanly once voteReceived==true");

        double[] scores = new double[] { 95.0, 80.0 };
        int p2PickWhenP1Took0 = FlowPatches.TreasureVoteRetryPolicy5_237.PickPreferredRelicIndexExcludingTaken(scores, new int[] { 0 });
        int p2PickSingleRelic = FlowPatches.TreasureVoteRetryPolicy5_237.PickPreferredRelicIndexExcludingTaken(new double[] { 95.0 }, new int[] { 0 });
        Check(p2PickWhenP1Took0 == 1, "P2 avoids P1-selected relic index 0 and picks unclaimed index 1");
        Check(p2PickSingleRelic == 0, "Single-relic pool falls back cleanly to index 0");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5237Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5237Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5237Runner.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as fh:
        fh.write(CS_TEST)
    refs = [f"/r:{os.path.join(STS2_DIR, r)}" for r in (
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "System.IO.dll", "System.IO.FileSystem.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
    )]
    refs.append(f"/r:{MOD_DLL}")
    subprocess.run([CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [cs_path], check=True)
    with open(rc_path, "w", encoding="utf-8") as fh:
        json.dump({
            "runtimeOptions": {
                "tfm": "net9.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
                "rollForward": "LatestMajor",
            }
        }, fh)
    dotnet = r"C:\Program Files\dotnet\dotnet.exe"
    proc = subprocess.run([dotnet, "exec", "--additionalprobingpath", STS2_DIR, "--additionalprobingpath", os.path.dirname(MOD_DLL), exe_path], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            os.remove(tmp)
        except OSError:
            pass
    return proc.returncode


if __name__ == "__main__":
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_237.py")
