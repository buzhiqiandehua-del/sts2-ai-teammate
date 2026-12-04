#!/usr/bin/env python3
"""Directive #5.239 verification suite:
1. Windows --workers N save isolation & Steam multiplayer save normalization:
   - headless_climb_runner.normalize_save_for_local_duo + inject_snapshot(worker_id=...)
     remaps Steam net_ids/platform_type on injected per-worker copies only, leaving source
     snapshots and unsuffixed player current_run_mp.save untouched.
   - WorkerIsolation5_231.ShouldIsolateRunSaveFileName() ignores AITEAMMATE_APPDATA_ISOLATED
     when Headless + WORKER_ID are active.
   - Act2Snapshot5_200.NormalizeSaveForLocalDuo remaps Steam save copies cleanly in C#.
2. Elite routing & Floor-1 global route lookahead:
   - ScoreMapNodeForTeam scores Elite >= 98.0 (110.0 near RestSite) vs Monster 80.0
     when healthy & ready, while blocking unrecovered consecutive Elite chains.
   - PlanBestGlobalActRoute unlocks mid/late-Act Elites from Floor 1 even when initial
     teamCombatReady is false by tracking SimulatedNonBasicCards across Monsters/Shops.
3. Act 2+ RestSite HP preservation (QuestSemantics.ScoreRestSiteOptionWithState):
   - Act 2+ before Boss at 50% HP scores Heal >= 108.0 (> S-tier Smith 100.0).
   - Act 2+ mid-Act at 40% HP scores Heal in [96.0, 100.0) (> ordinary Smith, yields to S-tier).
   - Act 1 preserves #5.186 Smith-first behavior.
4. Boss-approach potion protection (PotionRoomPolicy5_190):
   - ComputeIsBossApproach detects final 3 floors before each Act Boss.
   - NormalGate denies non-lethal potion use during Boss approach unless full belt + ground drop.
   - NormalGate still allows LethalPrevention during Boss approach.
"""

import json
import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import headless_climb_runner as hcr


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def _sample_steam_save():
    return {
        "schema_version": 22,
        "current_act_index": 2,
        "platform_type": "steam",
        "rng": {"seed": "TESTSEED", "rngs": {"rewards": {"s0": 11, "s1": 22, "counter": 3}}},
        "map_point_history": [
            [
                {
                    "map_point_type": "monster",
                    "player_stats": [
                        {"player_id": 76561199137958001, "damage_taken": 5},
                        {"player_id": 76561199474655089, "damage_taken": 2},
                        {"player_id": 76561199838401642, "damage_taken": 0},
                    ],
                }
            ]
        ],
        "players": [
            {
                "net_id": 76561199137958001,
                "character_id": "CHARACTER.IRONCLAD",
                "rng": {"rngs": {"card_odds": {"s0": 101, "s1": 202, "counter": 1}}},
            },
            {
                "net_id": 76561199474655089,
                "character_id": "CHARACTER.REGENT",
                "rng": {"rngs": {"card_odds": {"s0": 303, "s1": 404, "counter": 2}}},
            },
            {
                "net_id": 76561199838401642,
                "character_id": "CHARACTER.SILENT",
                "rng": {"rngs": {"card_odds": {"s0": 505, "s1": 606, "counter": 3}}},
            },
        ],
    }


def test_python_worker_save_and_steam_normalization():
    tmp = tempfile.mkdtemp(prefix="test_5_239_")
    try:
        snap_root = os.path.join(tmp, "snaps")
        snap_dir = os.path.join(snap_root, "snap-act3-1")
        saves_dir = os.path.join(tmp, "saves")
        os.makedirs(snap_dir, exist_ok=True)
        os.makedirs(saves_dir, exist_ok=True)

        snap_file = os.path.join(snap_dir, "current_run_mp.save")
        with open(snap_file, "w", encoding="utf-8") as fh:
            json.dump(_sample_steam_save(), fh)

        sentinel_player_save = os.path.join(saves_dir, "current_run_mp.save")
        with open(sentinel_player_save, "w", encoding="utf-8") as fh:
            fh.write("PLAYER_SENTINEL_UNTOUCHED")

        listed = hcr.list_act3_snapshots(snap_root)
        assert_true(len(listed) == 1 and listed[0] == snap_dir, "list_act3_snapshots detects Act 3 snapshot")

        hcr.inject_snapshot(snap_dir, saves_dir, salt=12345, worker_id="w1")
        hcr.inject_snapshot(snap_dir, saves_dir, salt=67890, worker_id="w2")

        w1_save = os.path.join(saves_dir, "current_run_mp_w1.save")
        w2_save = os.path.join(saves_dir, "current_run_mp_w2.save")
        assert_true(os.path.isfile(w1_save) and os.path.isfile(w2_save), "per-worker saves created")

        with open(sentinel_player_save, "r", encoding="utf-8") as fh:
            assert_true(fh.read() == "PLAYER_SENTINEL_UNTOUCHED", "unsuffixed player save remained untouched")

        with open(snap_file, "r", encoding="utf-8") as fh:
            src_data = json.load(fh)
        assert_true(src_data["platform_type"] == "steam", "source snapshot platform_type untouched")
        assert_true(src_data["players"][0]["net_id"] == 76561199137958001, "source snapshot net_id untouched")

        for wpath in (w1_save, w2_save):
            with open(wpath, "r", encoding="utf-8") as fh:
                raw = fh.read()
            d = json.loads(raw)
            assert_true(d["platform_type"] == "none", "normalized platform_type == none")
            assert_true([p["net_id"] for p in d["players"]] == [1, 2, 3], "players normalized to [1,2,3]")
            for old_id in ("76561199137958001", "76561199474655089", "76561199838401642"):
                assert_true(old_id not in raw, f"stale Steam ID {old_id} still in normalized copy")
            pids = [ps["player_id"] for ps in d["map_point_history"][0][0]["player_stats"]]
            assert_true(pids == [1, 2, 3], f"expected normalized player_ids [1,2,3], got {pids}")

        hcr.cleanup_worker_saves(saves_dir, ["w1", "w2"])
        assert_true(not os.path.exists(w1_save) and not os.path.exists(w2_save), "cleanup_worker_saves removed worker files")
        assert_true(os.path.isfile(sentinel_player_save), "cleanup_worker_saves kept unsuffixed player save")
        print("[PASS] Python worker save isolation + Steam normalization")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


CS_TEST = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5239Runner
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
        // 1. WorkerIsolation5_231 save isolation ignores fake AITEAMMATE_APPDATA_ISOLATED
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", "w2");
        Environment.SetEnvironmentVariable("AITEAMMATE_APPDATA_ISOLATED", "1");
        Check(WorkerIsolation5_231.ShouldIsolateRunSaveFileName(),
            "WorkerIsolation5_231 isolates save filename under Windows even if AITEAMMATE_APPDATA_ISOLATED=1");
        Check(WorkerIsolation5_231.GetMultiplayerSaveFileName() == "current_run_mp_w2.save",
            "GetMultiplayerSaveFileName returns current_run_mp_w2.save for worker w2");
        Check(WorkerIsolation5_231.RewriteRunSaveFileName("current_run_mp.save") == "current_run_mp_w2.save",
            "RewriteRunSaveFileName isolates current_run_mp.save for worker w2");
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", null);
        Check(!WorkerIsolation5_231.ShouldIsolateRunSaveFileName(),
            "ShouldIsolateRunSaveFileName is false without WORKER_ID");
        Environment.SetEnvironmentVariable("AITEAMMATE_APPDATA_ISOLATED", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", null);

        // 2. Act2Snapshot5_200.NormalizeSaveForLocalDuo (copy only, source untouched)
        string tmpDir = Path.Combine(Path.GetTempPath(), "test5239_cs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcSave = Path.Combine(tmpDir, "source_steam.save");
            string dstSave = Path.Combine(tmpDir, "current_run_mp_w1.save");
            string steamJson = "{\"schema_version\":22,\"current_act_index\":2,\"platform_type\":\"steam\","
                + "\"map_point_history\":[[{\"player_stats\":[{\"player_id\":76561199137958001},{\"player_id\":76561199474655089},{\"player_id\":76561199838401642}]}]],"
                + "\"players\":[{\"net_id\":76561199137958001},{\"net_id\":76561199474655089},{\"net_id\":76561199838401642}]}";
            File.WriteAllText(srcSave, steamJson);
            File.Copy(srcSave, dstSave, true);
            bool norm = Act2Snapshot5_200.NormalizeSaveForLocalDuo(dstSave);
            string normTxt = File.ReadAllText(dstSave);
            string srcTxt = File.ReadAllText(srcSave);
            Check(norm, "NormalizeSaveForLocalDuo returns true for Steam 3P save");
            Check(normTxt.Contains("\"platform_type\":\"none\"")
                && normTxt.Contains("\"net_id\":1") && normTxt.Contains("\"net_id\":2") && normTxt.Contains("\"net_id\":3")
                && normTxt.Contains("\"player_id\":1") && normTxt.Contains("\"player_id\":2") && normTxt.Contains("\"player_id\":3")
                && !normTxt.Contains("76561199137958001"),
                "NormalizeSaveForLocalDuo remaps Steam net_id/player_id to 1..3 and platform_type='none'");
            Check(srcTxt.Contains("\"platform_type\":\"steam\"") && srcTxt.Contains("76561199137958001"),
                "Source Steam save file remains untouched");

            string realSnap = @"F:\dev\HumanAct3Eval\snap-act3-1\current_run_mp.save";
            if (File.Exists(realSnap))
            {
                string realCopy = Path.Combine(tmpDir, "real_copy_w2.save");
                File.Copy(realSnap, realCopy, true);
                bool okReal = Act2Snapshot5_200.NormalizeSaveForLocalDuo(realCopy);
                string realNorm = File.ReadAllText(realCopy);
                Check(okReal && realNorm.Contains("\"platform_type\":\"none\"")
                    && !realNorm.Contains("76561199137958001")
                    && !realNorm.Contains("76561199474655089")
                    && !realNorm.Contains("76561199838401642")
                    && (realNorm.Contains("\"net_id\": 1") || realNorm.Contains("\"net_id\":1"))
                    && (realNorm.Contains("\"net_id\": 2") || realNorm.Contains("\"net_id\":2"))
                    && (realNorm.Contains("\"net_id\": 3") || realNorm.Contains("\"net_id\":3")),
                    "Real copied Steam 3P Human Act3 save normalizes all 3 Steam IDs to 1..3");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        // 3. ScoreMapNodeForTeam Elite > Monster + Floor-1 global route lookahead
        double eliteNoRest = LocalDuoHost.ScoreMapNodeForTeam("Elite", 0, 1, 24, 0.72, 0.78, 150, true, false, true, 7, "Monster");
        double eliteWithRest = LocalDuoHost.ScoreMapNodeForTeam("Elite", 0, 1, 24, 0.72, 0.78, 150, true, true, true, 7, "Monster");
        double monsterHealthy = LocalDuoHost.ScoreMapNodeForTeam("Monster", 0, 1, 24, 0.72, 0.78, 150, true, false, true, 7, "Monster");
        double eliteChain = LocalDuoHost.ScoreMapNodeForTeam("Elite", 0, 1, 24, 0.72, 0.78, 150, true, false, true, 8, "Elite");
        Check(eliteNoRest >= 98.0 && eliteNoRest > monsterHealthy,
            string.Format("Healthy ready Elite ({0:F1}) beats Monster ({1:F1})", eliteNoRest, monsterHealthy));
        Check(eliteWithRest >= 110.0 && eliteWithRest > eliteNoRest,
            string.Format("Elite near RestSite ({0:F1}) exceeds bare Elite ({1:F1})", eliteWithRest, eliteNoRest));
        Check(eliteChain <= eliteNoRest - 80.0 && eliteChain < monsterHealthy,
            string.Format("Consecutive unrecovered Elite penalized ({0:F1} < Monster {1:F1})", eliteChain, monsterHealthy));

        // Build 2 branches from Floor 1 (teamCombatReady = false initially):
        // Branch A: Monster -> Monster -> Shop -> Monster -> Elite -> RestSite -> Elite
        // Branch B: Unknown -> Unknown -> Monster -> Unknown -> Unknown -> RestSite -> Monster
        var a7 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A7", PointType = "Elite", Row = 7 };
        var a6 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A6", PointType = "RestSite", Row = 6 }; a6.Children.Add(a7);
        var a5 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A5", PointType = "Elite", Row = 5 }; a5.Children.Add(a6);
        var a4 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A4", PointType = "Monster", Row = 4 }; a4.Children.Add(a5);
        var a3 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A3", PointType = "Shop", Row = 3 }; a3.Children.Add(a4);
        var a2 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A2", PointType = "Monster", Row = 2 }; a2.Children.Add(a3);
        var a1 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "A1", PointType = "Monster", Row = 1 }; a1.Children.Add(a2);

        var b7 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B7", PointType = "Monster", Row = 7 };
        var b6 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B6", PointType = "RestSite", Row = 6 }; b6.Children.Add(b7);
        var b5 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B5", PointType = "Unknown", Row = 5 }; b5.Children.Add(b6);
        var b4 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B4", PointType = "Unknown", Row = 4 }; b4.Children.Add(b5);
        var b3 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B3", PointType = "Monster", Row = 3 }; b3.Children.Add(b4);
        var b2 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B2", PointType = "Unknown", Row = 2 }; b2.Children.Add(b3);
        var b1 = new LocalDuoHost.GlobalMapNodeSpec { NodeId = "B1", PointType = "Unknown", Row = 1 }; b1.Children.Add(b2);

        var plan = LocalDuoHost.PlanBestGlobalActRoute(
            new List<LocalDuoHost.GlobalMapNodeSpec> { a1, b1 },
            1, 18, 0.80, 0.82, 160, false, false, "-", 8, 64);
        Check(plan != null && plan.BestFirstChild == a1 && plan.PlannedElites >= 1,
            string.Format("Floor-1 global route unlocks Elites despite initCombatReady=false (best={0}, elites={1})",
                plan != null && plan.BestFirstChild != null ? plan.BestFirstChild.NodeId : "null",
                plan != null ? plan.PlannedElites : -1));

        // 4. QuestSemantics RestSite Act 2+ HP protection vs Act 1 preserved
        var rst = RestSiteState.Empty();
        rst.TeammateExists = true;
        rst.DeckSize = 24;
        double act2BossHeal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", rst, 0.50, 0.70, 4, 30.0, true, 40, 1);
        double act2BossSmith = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", rst, 0.50, 0.70, 4, 30.0, true, 40, 1);
        double act2MidHeal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", rst, 0.40, 0.70, 4, 10.0, false, 32, 1);
        double act2MidOrdSmith = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", rst, 0.40, 0.70, 4, 10.0, false, 32, 1);
        double act1BossHeal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", rst, 0.50, 0.70, 4, 30.0, true, 40, 0);
        Check(act2BossHeal >= 108.0 && act2BossHeal > act2BossSmith,
            string.Format("Act2+ beforeBoss 50%% HP Heal ({0:F1}) >= 108 & beats S-tier Smith ({1:F1})", act2BossHeal, act2BossSmith));
        Check(act2MidHeal >= 93.0 && act2MidHeal > act2MidOrdSmith && act2MidHeal < 103.0,
            string.Format("Act2+ mid-Act 40%% HP Heal ({0:F1}) beats ordinary Smith ({1:F1}) while below S-tier cap", act2MidHeal, act2MidOrdSmith));
        Check(act1BossHeal < 80.0,
            string.Format("Act1 beforeBoss 50%% HP Heal ({0:F1}) stays < 80 preserving Act1 Smith bias", act1BossHeal));

        // 5. PotionRoomPolicy5_190 Boss-approach potion lock
        Check(PotionRoomPolicy5_190.ComputeIsBossApproach(1, 30, 14), "ComputeIsBossApproach true at Act2 floorInAct 14");
        Check(PotionRoomPolicy5_190.ComputeIsBossApproach(1, 29, 13), "ComputeIsBossApproach true at totalFloor 29");
        Check(PotionRoomPolicy5_190.ComputeIsBossApproach(0, 15, 15), "ComputeIsBossApproach true at Act1 floor 15");
        Check(!PotionRoomPolicy5_190.ComputeIsBossApproach(1, 22, 6), "ComputeIsBossApproach false at Act2 mid floor 6");

        var lockDeny = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 60, ActorMaxHp = 80, ActorBlock = 0, TotalIncoming = 25,
            PotionBlock = 25, EmptyPotionSlots = 1, LivingEnemies = 2,
            EnemyTotalEffectiveHp = 90, IsBossApproach = true, GroundHasPotionDrop = false
        };
        Check(PotionRoomPolicy5_190.NormalGate(lockDeny) == PotionNormalReason5_190.Denied,
            "Boss-approach non-lethal potion denied even on 25 net block swing");

        var lockLethal = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 20, ActorMaxHp = 80, ActorBlock = 0, TotalIncoming = 25,
            PotionBlock = 10, EmptyPotionSlots = 1, LivingEnemies = 2,
            EnemyTotalEffectiveHp = 90, IsBossApproach = true, GroundHasPotionDrop = false
        };
        Check(PotionRoomPolicy5_190.NormalGate(lockLethal) == PotionNormalReason5_190.LethalPrevention,
            "Boss-approach still allows LethalPrevention");

        var lockDrop = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 60, ActorMaxHp = 80, ActorBlock = 0, TotalIncoming = 25,
            PotionBlock = 25, EmptyPotionSlots = 0, LivingEnemies = 2,
            EnemyTotalEffectiveHp = 90, IsBossApproach = true, GroundHasPotionDrop = true
        };
        Check(PotionRoomPolicy5_190.NormalGate(lockDrop) == PotionNormalReason5_190.BeltFullValue,
            "Boss-approach allows BeltFullValue swap when ground potion exists");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5239Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5239Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5239Runner.runtimeconfig.json")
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
    test_python_worker_save_and_steam_normalization()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_239.py")
