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


# 1. NNUE weights JSON + train_nnue_value.py alpha == 15.0
for p in (
    os.path.join(REPO, "mod", "nnue_value_weights.json"),
    r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\nnue_value_weights.json",
):
    d = json.load(open(p, encoding="utf-8"))
    py_check(abs(float(d.get("alpha", 0.0)) - 15.0) < 1e-6, "weights alpha == 15.0 in " + p)

train_py = open(os.path.join(REPO, "scripts", "rl_worker", "train_nnue_value.py"), encoding="utf-8").read()
py_check("ALPHA = 15.0" in train_py, "train_nnue_value.py ALPHA == 15.0")


# 2. C#-side tests
CS_CODE = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public class Test5205
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5205()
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

    public static int Main(string[] args)
    {
        return RunTests();
    }

    private static int RunTests()
    {
        // 1. Team-Aware Vulnerable (cap <= 16.0)
        double vFresh = CoopTurnSynergy5_205.EvaluateTeamVulnerableBonus(60.0, 120.0, false);
        double vCap = CoopTurnSynergy5_205.EvaluateTeamVulnerableBonus(200.0, 200.0, false);
        double vAlready = CoopTurnSynergy5_205.EvaluateTeamVulnerableBonus(60.0, 120.0, true);
        double vZeroAlly = CoopTurnSynergy5_205.EvaluateTeamVulnerableBonus(0.0, 120.0, false);
        Check(vFresh > 10.0 && vCap <= 16.0 + 1e-6 && vAlready < vFresh * 0.5 && Math.Abs(vZeroAlly) < 1e-6,
            "Team Vulnerable capped <=16, gives bonus when ally has burst and decays when already Vulnerable");

        // 2. Team-Aware Weak / StrengthLoss (cap <= 20.0)
        double wTeam = CoopTurnSynergy5_205.EvaluateTeamWeakOrStrLossBonus(18.0, 45.0);
        double wCap = CoopTurnSynergy5_205.EvaluateTeamWeakOrStrLossBonus(80.0, 100.0);
        double wSafe = CoopTurnSynergy5_205.EvaluateTeamWeakOrStrLossBonus(0.0, 0.0);
        Check(wTeam > 9.0 && wCap <= 20.0 + 1e-6 && Math.Abs(wSafe) < 1e-6,
            "Team Weak/StrLoss capped <=20 and rewards ally incoming damage saved");

        // 3. Joint Lethal & Shared Focus (+10.0)
        bool jlTrue = CoopTurnSynergy5_205.IsJointLethalTarget(35.0, 40.0, 70.0);
        bool jlSolo = CoopTurnSynergy5_205.IsJointLethalTarget(80.0, 40.0, 70.0);
        bool jlShort = CoopTurnSynergy5_205.IsJointLethalTarget(20.0, 20.0, 70.0);
        double jlBonus = CoopTurnSynergy5_205.EvaluateJointLethalFocusBonus(12.0, jlTrue);
        Check(jlTrue && !jlSolo && !jlShort && Math.Abs(jlBonus - 10.0) < 1e-6,
            "Joint Lethal triggers only when self+ally>=effHp and self<effHp, awarding +10 focus bonus");

        // 4. Scaling Horizon Policy (Normal=0, Elite/Boss<=18, 0.4x decay on high dmg/low hp)
        int bossTurns = ScalingHorizonPolicy5_205.EstimateExpectedRemainingTurns(450, 2, 1);
        int normalTurns = ScalingHorizonPolicy5_205.EstimateExpectedRemainingTurns(90, 0, 1);
        double echoVal = ScalingHorizonPolicy5_205.GetCoreScalingPerTurnValue("ECHO_FORM", true);
        double fumesVal = ScalingHorizonPolicy5_205.GetCoreScalingPerTurnValue("NOXIOUS_FUMES", true);
        double normalBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, normalTurns, 1, false, false, 0, 0.0, 1.0);
        double t1BossBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, bossTurns, 1, false, false, 2, 0.0, 1.0);
        double highDmgBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, bossTurns, 1, false, false, 2, 15.0, 1.0);
        double lowHpBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, bossTurns, 1, false, false, 2, 0.0, 0.45);
        double lethalTurnBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, bossTurns, 1, true, false, 2, 0.0, 1.0);
        double dyingTurnBonus = ScalingHorizonPolicy5_205.EvaluateScalingPowerHorizonBonus(echoVal, bossTurns, 1, false, true, 2, 0.0, 1.0);
        Check(bossTurns == 9 && normalTurns <= 3 && Math.Abs(normalBonus) < 1e-6,
            "Remaining turns cap respects Normal<=3, Boss<=9, and Normal room scaling bonus == 0");
        Check(echoVal >= 14.0 && fumesVal >= 11.0 && t1BossBonus > 15.0 && t1BossBonus <= 18.0 + 1e-6,
            "Core scaling powers receive T1 Boss multi-turn discounted bonus capped <=18");
        Check(Math.Abs(highDmgBonus - t1BossBonus * 0.4) < 1e-6 && Math.Abs(lowHpBonus - t1BossBonus * 0.4) < 1e-6,
            "Scaling bonus applies 0.4x decay when netIncoming>10 or hpRatio<0.55");
        Check(Math.Abs(lethalTurnBonus) < 1e-6 && Math.Abs(dyingTurnBonus) < 1e-6,
            "Scaling bonus suppresses on board-clear or fatal incoming turn");

        // 5. NNUE MaxResidual == 15.0 & hard veto guardrail
        Check(Math.Abs(CombatNnueEvaluator5_193.MaxResidual - 15.0) < 1e-6,
            "CombatNnueEvaluator5_193.MaxResidual == 15.0");
        double vetoRes = CombatNnueEvaluator5_193.TerminalResidual(null, null, null, 0, 0.0, 0.0, false, false, -950.0);
        Check(Math.Abs(vetoRes) < 1e-6,
            "CombatNnueEvaluator5_193 preserves hard veto guardrail at currentScore <= -900");

        Console.WriteLine(string.Format("CSHARP_SUMMARY pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""

SCRATCH_BIN = os.path.join(REPO, "scratch", "bin")
os.makedirs(SCRATCH_BIN, exist_ok=True)
cs_path = os.path.join(SCRATCH_BIN, "Test5205.cs")
exe_path = os.path.join(SCRATCH_BIN, "Test5205.dll")
rc_path = os.path.join(SCRATCH_BIN, "Test5205.runtimeconfig.json")
src_rc = os.path.join(SCRATCH_BIN, "probe_5_138.runtimeconfig.json")
with open(cs_path, "w", encoding="utf-8") as f:
    f.write(CS_CODE)
if os.path.isfile(src_rc):
    shutil.copy2(src_rc, rc_path)
else:
    with open(rc_path, "w", encoding="utf-8") as f:
        json.dump({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [STS2_DIR, SCRATCH_BIN],
            }
        }, f)

cmd = [
    CSC, "/nologo", "/nostdlib+", "/target:exe", "/out:" + exe_path,
    "/r:" + os.path.join(STS2_DIR, "mscorlib.dll"),
    "/r:" + os.path.join(STS2_DIR, "netstandard.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Runtime.dll"),
    "/r:" + os.path.join(STS2_DIR, "System.Console.dll"),
    "/r:" + MOD_DLL,
    "/r:" + os.path.join(STS2_DIR, "sts2.dll"),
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

print("ALL_5_205_TESTS_PASSED")
