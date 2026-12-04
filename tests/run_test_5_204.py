import json
import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

sys.path.insert(0, os.path.join(REPO, "scripts"))
import headless_climb_runner as hcr  # noqa: E402

py_pass = 0
py_fail = 0


def py_check(cond, msg):
    global py_pass, py_fail
    if cond:
        py_pass += 1
        print("[PASS] " + msg)
    else:
        py_fail += 1
        print("[FAIL] " + msg)


# 1. Python-side: inject_snapshot perturbs working copy RNG without touching source snapshot
with tempfile.TemporaryDirectory() as td:
    snaps = os.path.join(td, "snaps")
    s1 = os.path.join(snaps, "snap-20261124-000001-FOOL_REGENT")
    saves = os.path.join(td, "saves")
    os.makedirs(s1)
    os.makedirs(saves)
    orig_save = {
        "current_act_index": 1,
        "players": [{"character_id": "CHARACTER.FOOL"}, {"character_id": "CHARACTER.REGENT"}],
        "rng": {
            "seed": "ABC123456789",
            "rngs": {
                "shuffle": {"counter": 29, "s0": 12215478393284470114, "s1": 12106314931192990667},
                "monster_ai": {"counter": 10, "s0": 9876543210, "s1": 1234567890},
            },
        },
    }
    src_mp = os.path.join(s1, "current_run_mp.save")
    with open(src_mp, "w", encoding="utf-8") as f:
        json.dump(orig_save, f)
    src_bytes_before = open(src_mp, "rb").read()

    hcr.inject_snapshot(s1, saves, salt=17)
    dst_mp = os.path.join(saves, "current_run_mp.save")
    dst_data = json.load(open(dst_mp, encoding="utf-8"))
    src_bytes_after = open(src_mp, "rb").read()

    py_check(src_bytes_before == src_bytes_after, "Python inject_snapshot never modifies source snapshot")
    py_check(
        dst_data["rng"]["rngs"]["shuffle"]["counter"] != 29
        and dst_data["rng"]["rngs"]["shuffle"]["s0"] != 12215478393284470114,
        "Python inject_snapshot perturbs RNG counters/state in working save",
    )

# 2. Retention check in BattleTraceRecorder.cs
btr_txt = open(os.path.join(REPO, "src", "BattleTraceRecorder.cs"), encoding="utf-8").read()
py_check("EnforceRetention(dir, 20000);" in btr_txt, "BattleTraceRecorder.cs EnforceRetention raised to 20000")
py_check("SearchOption.TopDirectoryOnly" in btr_txt, "BattleTraceRecorder.cs EnforceRetention restricted to TopDirectoryOnly (preserves HumanArchive)")


# 3. C#-side tests via compiled unit harness
CS_CODE = r"""
using System;
using System.IO;
using AiTeammate;

public class Test5204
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
        string tmp = Path.Combine(Path.GetTempPath(), "test_5_204_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string snapRoot = Path.Combine(tmp, "snaps");
            string savesDir = Path.Combine(tmp, "saves");
            Directory.CreateDirectory(snapRoot);
            Directory.CreateDirectory(savesDir);

            string sampleJson = "{\"current_act_index\":1,\"players\":[{\"character_id\":\"CHARACTER.FOOL\"},{\"character_id\":\"CHARACTER.REGENT\"}],\"rng\":{\"seed\":\"SEED1234\",\"rngs\":{\"shuffle\":{\"counter\":29,\"s0\":12215478393284470114,\"s1\":12106314931192990667},\"monster_ai\":{\"counter\":5,\"s0\":111,\"s1\":222}}}}";
            File.WriteAllText(Path.Combine(savesDir, "current_run_mp.save"), sampleJson);

            // 1. Curriculum mode blocks TryCaptureAct2Snapshot
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", "1");
            Act2Snapshot5_200.ResetForNewRun();
            string savedDir;
            bool capBlocked = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 18, "FOOL", "REGENT", savesDir, snapRoot, out savedDir);
            Check(!capBlocked, "TryCaptureAct2Snapshot blocked when AITEAMMATE_ACT2_CURRICULUM=1");

            // 2. Normal mode captures once and deduplicates same seed+pair
            Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", null);
            Act2Snapshot5_200.ResetForNewRun();
            bool cap1 = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 18, "FOOL", "REGENT", savesDir, snapRoot, out savedDir);
            Check(cap1 && Directory.Exists(savedDir), "TryCaptureAct2Snapshot captures unique Act 2 snapshot");
            Act2Snapshot5_200.ResetForNewRun();
            string savedDir2;
            bool capDup = Act2Snapshot5_200.TryCaptureAct2Snapshot(1, 18, "FOOL", "REGENT", savesDir, snapRoot, out savedDir2);
            Check(!capDup, "TryCaptureAct2Snapshot skips duplicate seed+pair snapshot");

            // 3. DeduplicateSnapshots removes extra duplicate dirs
            string dupDir = Path.Combine(snapRoot, "snap-20261124-000001-FOOL_REGENT");
            Directory.CreateDirectory(dupDir);
            File.WriteAllText(Path.Combine(dupDir, "current_run_mp.save"), sampleJson);
            int removed = Act2Snapshot5_200.DeduplicateSnapshots(snapRoot);
            Check(removed == 1 && Directory.GetDirectories(snapRoot, "snap-*").Length == 1,
                "DeduplicateSnapshots cleans duplicate snapshot dirs");

            // 4. InjectNextCurriculumSnapshot perturbs working RNG while preserving source
            string srcSave = Path.Combine(snapRoot, Directory.GetDirectories(snapRoot, "snap-*")[0], "current_run_mp.save");
            string srcBefore = File.ReadAllText(srcSave);
            string injDir;
            bool injOk = Act2Snapshot5_200.InjectNextCurriculumSnapshot(snapRoot, savesDir, out injDir);
            string dstAfter = File.ReadAllText(Path.Combine(savesDir, "current_run_mp.save"));
            string srcAfter = File.ReadAllText(srcSave);
            Check(injOk && srcBefore == srcAfter && dstAfter != srcBefore,
                "InjectNextCurriculumSnapshot perturbs working RNG without altering source");

            // 5. InfestedPrism skill penalty
            double defendVsWhirlwind = Act2EliteTactics5_204.EvaluateInfestedPrismSkillPenalty(3, 2, 5, true, false, false, true);
            double wailVsWhirlwind = Act2EliteTactics5_204.EvaluateInfestedPrismSkillPenalty(3, 2, 0, true, true, false, true);
            double bigBlockVsSingle = Act2EliteTactics5_204.EvaluateInfestedPrismSkillPenalty(1, 1, 20, true, false, false, true);
            Check(defendVsWhirlwind < -15.0, "InfestedPrism suppresses net-negative Defend vs 3-hit Whirlwind");
            Check(Math.Abs(wailVsWhirlwind) < 1e-6, "InfestedPrism exempts Strength-loss skill (Piercing Wail)");
            Check(Math.Abs(bigBlockVsSingle) < 1e-6, "InfestedPrism allows large net-mitigation skill");

            // 6. Crusher + Rocket tactical scoring
            double aoeScore = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(true, false, false, false, false, false, false, true, 120, 110, 0);
            double earlyKill = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(false, false, true, false, true, false, false, true, 100, 20, 1);
            double lateKill = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(false, false, true, false, true, false, false, true, 25, 20, 1);
            double weakCrusher = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(false, true, false, true, false, false, false, true, 100, 100, 3);
            Check(aoeScore > 10.0, "Crusher+Rocket rewards AoE when both alive");
            Check(earlyKill < 0.0 && lateKill > 15.0, "Crusher+Rocket avoids premature CrabRage when partner healthy, rewards finish when low");
            Check(weakCrusher > 15.0, "Crusher+Rocket rewards Weak/StrLoss on multi-attacking Crusher");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

with tempfile.TemporaryDirectory() as td:
    cs_path = os.path.join(td, "Test5204.cs")
    exe_path = os.path.join(td, "Test5204.dll")
    rc_path = os.path.join(td, "Test5204.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as f:
        f.write(CS_CODE)
    shutil.copy2(MOD_DLL, os.path.join(td, "AiTeammate.dll"))
    with open(rc_path, "w", encoding="utf-8") as f:
        json.dump({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [STS2_DIR, os.path.dirname(MOD_DLL)],
            }
        }, f)

    cmd = [
        CSC, "/nologo", "/nostdlib+", "/target:exe", "/out:" + exe_path,
        "/r:" + os.path.join(STS2_DIR, "mscorlib.dll"),
        "/r:" + os.path.join(STS2_DIR, "netstandard.dll"),
        "/r:" + os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        "/r:" + os.path.join(STS2_DIR, "System.Runtime.dll"),
        "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
        "/r:" + os.path.join(STS2_DIR, "System.IO.FileSystem.dll"),
        "/r:" + MOD_DLL,
        "/r:" + os.path.join(STS2_DIR, "sts2.dll"),
        "/r:" + os.path.join(STS2_DIR, "0Harmony.dll"),
        "/r:" + os.path.join(STS2_DIR, "GodotSharp.dll"),
        cs_path,
    ]
    c_res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if c_res.returncode != 0:
        print(c_res.stdout)
        print(c_res.stderr)
        sys.exit(1)

    r_res = subprocess.run(["dotnet", exe_path], capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(r_res.stdout)
    if r_res.stderr:
        print(r_res.stderr)
    if r_res.returncode != 0 or py_fail > 0:
        sys.exit(1)

print("ALL_5_204_TESTS_PASSED")
