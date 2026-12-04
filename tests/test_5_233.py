#!/usr/bin/env python3
"""Directive #5.233 unit & wiring tests:
Act 2 Boss curriculum (--act2-boss-curriculum), Act 3 auto-snapshot & curriculum (--act3-curriculum),
Act 1 Boss -> Act 2 snapshot feedback, 4-way mutual exclusion, and WorkerIsolation5_231 compatibility.
"""

import json
import os
import py_compile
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


def test_runner_cli_and_mutual_exclusion():
    py_compile.compile(os.path.join(SCRIPTS_DIR, "headless_climb_runner.py"), doraise=True)

    args2b = hcr.parse_args(["--runs", "4", "--workers", "2", "--act2-boss-curriculum", "--act2-boss-snapshot-dir", r"C:\tmp\a2boss"])
    assert_true(args2b.act2_boss_curriculum is True and args2b.workers == 2, "act2_boss_curriculum / workers not parsed")
    env2b = hcr.build_worker_env(args2b, 2, r"C:\tmp\s_w1.jsonl", worker_id="w1")
    assert_true(env2b.get("AITEAMMATE_ACT2_BOSS_CURRICULUM") == "1", "missing AITEAMMATE_ACT2_BOSS_CURRICULUM=1")
    assert_true(env2b.get("AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR") == r"C:\tmp\a2boss", "missing AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR")

    args3 = hcr.parse_args(["--runs", "2", "--act3-curriculum", "--act3-snapshot-dir", r"C:\tmp\a3"])
    assert_true(args3.act3_curriculum is True, "act3_curriculum not parsed")
    env3 = hcr.build_env(args3, 2, r"C:\tmp\s.jsonl")
    assert_true(env3.get("AITEAMMATE_ACT3_CURRICULUM") == "1", "missing AITEAMMATE_ACT3_CURRICULUM=1")
    assert_true(env3.get("AITEAMMATE_ACT3_SNAPSHOT_DIR") == r"C:\tmp\a3", "missing AITEAMMATE_ACT3_SNAPSHOT_DIR")

    # 4-way mutual exclusion checks
    for pair in (
        ["--act2-curriculum", "--act2-boss-curriculum"],
        ["--act1-boss-curriculum", "--act2-boss-curriculum"],
        ["--act2-boss-curriculum", "--act3-curriculum"],
        ["--act2-curriculum", "--act3-curriculum"],
    ):
        rc = hcr.main(["--runs", "1"] + pair)
        assert_true(rc == 2, f"expected rc=2 for mutually exclusive {pair}, got {rc}")

    # Empty snapshot dir fails cleanly (exit code 2)
    with tempfile.TemporaryDirectory() as empty_dir:
        assert_true(hcr.main(["--runs", "1", "--act2-boss-curriculum", "--act2-boss-snapshot-dir", empty_dir]) == 2,
                    "empty act2-boss snapshot dir must return 2")
        assert_true(hcr.main(["--runs", "1", "--act3-curriculum", "--act3-snapshot-dir", empty_dir]) == 2,
                    "empty act3 snapshot dir must return 2")

        # Act filter check in list_act2_boss_snapshots & list_act3_snapshots
        s_act1 = os.path.join(empty_dir, "snap-01-bad")
        s_act2 = os.path.join(empty_dir, "snap-02-ok")
        s_act3 = os.path.join(empty_dir, "snap-03-a3")
        for d, act_idx in ((s_act1, 0), (s_act2, 1), (s_act3, 2)):
            os.makedirs(d, exist_ok=True)
            with open(os.path.join(d, "current_run_mp.save"), "w", encoding="utf-8") as fh:
                json.dump({"current_act_index": act_idx}, fh)
        assert_true(hcr.list_act2_boss_snapshots(empty_dir) == [s_act2], "list_act2_boss_snapshots must filter act==1")
        assert_true(hcr.list_act3_snapshots(empty_dir) == [s_act3], "list_act3_snapshots must filter act>=2")

    print("[PASS] headless_climb_runner.py 4-curriculum CLI, mutual exclusion, filters & worker env")


CS_TEST = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class Test5233Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5233Runner()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string p = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
    }

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static string MakeSaveJson(int actIdx, string seed, ulong s0)
    {
        return "{\"current_act_index\":" + actIdx +
               ",\"seed\":\"" + seed + "\"" +
               ",\"players\":[{\"character_id\":\"IRONCLAD\"},{\"character_id\":\"SILENT\"}]" +
               ",\"rng\":{\"rngs\":{\"ai\":{\"counter\":3,\"s0\":" + s0 + ",\"s1\":99}}}}";
    }

    public static int Main(string[] args)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "test_5233_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            string savesDir = Path.Combine(tmp, "saves");
            string snapA2 = Path.Combine(tmp, "Act2Snapshots");
            string snapA2B = Path.Combine(tmp, "Act2BossSnapshots");
            string snapA3 = Path.Combine(tmp, "Act3Snapshots");
            string sumPath = Path.Combine(tmp, "summary.jsonl");
            Directory.CreateDirectory(savesDir);

            // 1. WorkerIsolation5_231 suffix mode: Act2BossSnapshot5_233 capture & dedup under --act2-curriculum
            Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
            Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", "w2");
            Environment.SetEnvironmentVariable("AITEAMMATE_APPDATA_ISOLATED", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_SAVES_DIR", savesDir);
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", "1");
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_BOSS_CURRICULUM", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT3_CURRICULUM", null);
            HeadlessClimbRuntime.ResetForTests();

            string w2Save = Path.Combine(savesDir, "current_run_mp_w2.save");
            File.WriteAllText(w2Save, MakeSaveJson(1, "SEED_A2B_1", 101));

            string outDir;
            Act2BossSnapshot5_233.ResetForNewRun();
            Check(!Act2BossSnapshot5_233.TryCaptureAct2BossSnapshot(1, 28, "IRONCLAD", "SILENT", savesDir, snapA2B, out outDir),
                "floor 28 rejected for Act2BossSnapshot");
            Check(Act2BossSnapshot5_233.TryCaptureAct2BossSnapshot(1, 29, "IRONCLAD", "SILENT", savesDir, snapA2B, out outDir)
                && Directory.Exists(outDir),
                "floor 29 captured under AITEAMMATE_ACT2_CURRICULUM=1");

            // Dedup check on same seed+chars in a fresh run
            Act2BossSnapshot5_233.ResetForNewRun();
            Check(!Act2BossSnapshot5_233.TryCaptureAct2BossSnapshot(1, 30, "IRONCLAD", "SILENT", savesDir, snapA2B, out outDir),
                "duplicate seed+chars rejected by Act2BossSnapshot dedup");

            // 2. Act2Boss injection filters current_act_index == 1, perturbs RNG, writes to worker save file
            string badSnap = Path.Combine(snapA2B, "snap-00000000-000000-000-BAD");
            Directory.CreateDirectory(badSnap);
            File.WriteAllText(Path.Combine(badSnap, "current_run_mp.save"), MakeSaveJson(0, "WRONG_ACT", 77));
            var listedA2B = Act2BossSnapshot5_233.ListCurriculumSnapshots(snapA2B);
            Check(listedA2B.Count == 1, "ListCurriculumSnapshots filters strictly current_act_index == 1");

            File.Delete(w2Save);
            string injDir;
            Check(Act2BossSnapshot5_233.InjectNextCurriculumSnapshot(snapA2B, savesDir, out injDir),
                "InjectNextCurriculumSnapshot succeeds");
            Check(File.Exists(w2Save), "Injected save respects WorkerIsolation5_231 filename (current_run_mp_w2.save)");
            string perturbedTxt = File.ReadAllText(w2Save);
            Check(!perturbedTxt.Contains("\"s0\":101,"), "PerturbSaveRng modified RNG seed");

            // 3. Act3Snapshot5_233 captures act >= 2 even during AITEAMMATE_ACT2_BOSS_CURRICULUM=1, then early-stops as win
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_BOSS_CURRICULUM", "1");
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR", snapA2B);
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT3_SNAPSHOT_DIR", snapA3);
            Environment.SetEnvironmentVariable("AITEAMMATE_SUMMARY_PATH", sumPath);
            HeadlessClimbRuntime.ResetForTests();
            HeadlessClimbRuntime.OnRunEntered("IRONCLAD", "SILENT");

            // Write an Act 3 save (current_act_index == 2) as if Act 2 Boss was just defeated
            File.WriteAllText(w2Save, MakeSaveJson(2, "SEED_A3_1", 202));
            HeadlessClimbRuntime.OnFloorProgress(2, 33);
            var listedA3 = Act3Snapshot5_233.ListCurriculumSnapshots(snapA3);
            Check(listedA3.Count == 1, "Act3Snapshot captured on Act 3 entry during act2-boss-curriculum");
            string sumTxt = File.Exists(sumPath) ? File.ReadAllText(sumPath) : "";
            Check(sumTxt.Contains("\"result\":\"win\"") && sumTxt.Contains("\"reason\":\"act2_boss_cleared\""),
                "act2-boss-curriculum early-stopped with win / act2_boss_cleared");

            // 4. Act 1 Boss curriculum feeds winning Act 1 Boss deck into Act2Snapshots before early-stop
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_BOSS_CURRICULUM", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT1_BOSS_CURRICULUM", "1");
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_SNAPSHOT_DIR", snapA2);
            string sumPath2 = Path.Combine(tmp, "summary_a1b.jsonl");
            Environment.SetEnvironmentVariable("AITEAMMATE_SUMMARY_PATH", sumPath2);
            HeadlessClimbRuntime.ResetForTests();
            HeadlessClimbRuntime.OnRunEntered("IRONCLAD", "SILENT");
            File.WriteAllText(w2Save, MakeSaveJson(1, "SEED_A1B_FEED", 303));
            HeadlessClimbRuntime.OnFloorProgress(1, 17);
            var listedA2 = Act2Snapshot5_200.ListCurriculumSnapshots(snapA2);
            string sumTxt2 = File.Exists(sumPath2) ? File.ReadAllText(sumPath2) : "";
            Check(listedA2.Count == 1 && sumTxt2.Contains("\"reason\":\"act1_boss_cleared\""),
                "Act1Boss victory feeds Act2Snapshots before act1_boss_cleared early-stop");
        }
        finally
        {
            foreach (string k in new[] {
                "AITEAMMATE_HEADLESS", "AITEAMMATE_WORKER_ID", "AITEAMMATE_APPDATA_ISOLATED",
                "AITEAMMATE_WORKER_SAVES_DIR", "AITEAMMATE_ACT1_BOSS_CURRICULUM",
                "AITEAMMATE_ACT2_CURRICULUM", "AITEAMMATE_ACT2_BOSS_CURRICULUM",
                "AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR", "AITEAMMATE_ACT3_CURRICULUM",
                "AITEAMMATE_ACT3_SNAPSHOT_DIR", "AITEAMMATE_ACT2_SNAPSHOT_DIR",
                "AITEAMMATE_SUMMARY_PATH"
            })
            {
                Environment.SetEnvironmentVariable(k, null);
            }
            HeadlessClimbRuntime.ResetForTests();
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5233Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5233Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5233Runner.runtimeconfig.json")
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
    test_runner_cli_and_mutual_exclusion()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_233.py")
