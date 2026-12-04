#!/usr/bin/env python3
"""Directive #5.241 verification suite:
Tiered Regent Star Economy Gate (Unblock Act 1 Early Firepower):
- regGen=1, regSpend=1 (VENERATE + 1 spender):
  * cost=1 spender -> 0.0 (allows 2nd cheap Star card freely)
  * cost>=2 / StarX spender -> -12.0 (mild Act 1 caution)
- regGen=1, regSpend=2 (1 generator + 2 spenders):
  * cost=1 spender -> -18.0
  * cost>=2 / StarX spender -> -35.0 (hard gate prevents Act 2 overload)
- regGen=0, regSpend=1 (zero generators + 1+ spenders):
  * cost=1 spender -> -18.0
  * cost>=2 / StarX spender -> -35.0
- candIsGenerator=True:
  * regSpend == regGen -> +22.0
  * regSpend >= regGen + 2 -> +30.0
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

public class Test5241Runner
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
        // 1. Mild Act 1 caution: regGen=1, regSpend=1
        double g1s1_c1 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 1, false, 1, false);
        double g1s1_c2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 1, false, 2, false);
        double g1s1_sx = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 1, false, -1, true);
        Check(Math.Abs(g1s1_c1 - 0.0) < 1e-6,
            string.Format("regGen=1,regSpend=1 cost=1 -> 0.0 (got {0:F1})", g1s1_c1));
        Check(Math.Abs(g1s1_c2 - (-12.0)) < 1e-6 && Math.Abs(g1s1_sx - (-12.0)) < 1e-6,
            string.Format("regGen=1,regSpend=1 cost=2/StarX -> -12.0 (got {0:F1}/{1:F1})", g1s1_c2, g1s1_sx));

        // 2. Hard gate: regGen=1, regSpend=2
        double g1s2_c1 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, 1, false);
        double g1s2_c2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, 2, false);
        double g1s2_sx = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 2, false, -1, true);
        Check(Math.Abs(g1s2_c1 - (-18.0)) < 1e-6,
            string.Format("regGen=1,regSpend=2 cost=1 -> -18.0 (got {0:F1})", g1s2_c1));
        Check(Math.Abs(g1s2_c2 - (-35.0)) < 1e-6 && Math.Abs(g1s2_sx - (-35.0)) < 1e-6,
            string.Format("regGen=1,regSpend=2 cost=2/StarX -> -35.0 (got {0:F1}/{1:F1})", g1s2_c2, g1s2_sx));

        // 3. Hard gate: regGen=0, regSpend=1
        double g0s1_c1 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(0, 1, false, 1, false);
        double g0s1_c2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(0, 1, false, 2, false);
        double g0s1_sx = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(0, 1, false, -1, true);
        Check(Math.Abs(g0s1_c1 - (-18.0)) < 1e-6,
            string.Format("regGen=0,regSpend=1 cost=1 -> -18.0 (got {0:F1})", g0s1_c1));
        Check(Math.Abs(g0s1_c2 - (-35.0)) < 1e-6 && Math.Abs(g0s1_sx - (-35.0)) < 1e-6,
            string.Format("regGen=0,regSpend=1 cost=2/StarX -> -35.0 (got {0:F1}/{1:F1})", g0s1_c2, g0s1_sx));

        // 4. Generator boost preserved
        double genEq = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 1, true, 0, false);
        double genPlus2 = DeckSynergyEvaluator.EvaluateRegentStarEconomyGate(1, 3, true, 0, false);
        Check(Math.Abs(genEq - 22.0) < 1e-6,
            string.Format("candIsGenerator spend==gen -> +22.0 (got {0:F1})", genEq));
        Check(Math.Abs(genPlus2 - 30.0) < 1e-6,
            string.Format("candIsGenerator spend>=gen+2 -> +30.0 (got {0:F1})", genPlus2));

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5241Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5241Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5241Runner.runtimeconfig.json")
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
    print("[ALL PASS] test_5_241.py")
