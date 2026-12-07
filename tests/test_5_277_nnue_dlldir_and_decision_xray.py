#!/usr/bin/env python3
"""
Directive #5.277 offline unit test:
  1. CombatNnueEvaluator5_193 dllDir resolution (versioned & Steam Workshop folders) + LoadCardScores dllDir check.
  2. Decision X-Ray switch (decisionXrayLog / AITEAMMATE_DECISION_XRAY) default-off zero overhead & toggle semantics.
  3. [AiTeammate][SimMismatch] reconciliation formatter & exact-match silence.
  4. Dual-side AiTeammate.dll SHA-256 verification.
"""
import hashlib
import os
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_ROOT = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
GAME_MOD_DIR = os.path.join(STS2_ROOT, "mods", "AiTeammate-v1.1.1-core")
GAME_DLL = os.path.join(GAME_MOD_DIR, "AiTeammate.dll")
STS2_DATA = os.path.join(STS2_ROOT, "data_sts2_windows_x86_64")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

passed = 0
failed = 0


def check(cond, msg):
    global passed, failed
    if cond:
        print("[PASS] " + msg)
        passed += 1
    else:
        print("[FAIL] " + msg)
        failed += 1


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def read_text(rel):
    with open(os.path.join(REPO, rel), "r", encoding="utf-8") as f:
        return f.read()


def main():
    nnue_src = read_text(r"src\CombatNnueEvaluator5_193.cs")
    flow_src = read_text(r"src\FlowAndRoomPatches.cs")
    mod_src = read_text(r"src\AiTeammateMod.cs")
    p2_src = read_text(r"src\P2DecisionEngine.cs")
    rerank_src = read_text(r"src\CombatCrossAttnReranker5_226.cs")
    duo_src = read_text(r"src\LocalDuoHost.cs")

    check("ResolveDefaultPath(" in nnue_src and "typeof(CombatNnueEvaluator5_193).Assembly.Location" in nnue_src,
          "CombatNnueEvaluator5_193 checks dllDir (Assembly.Location) before mods/AiTeammate")
    check("TryComputeXrayBreakdown(" in nnue_src,
          "CombatNnueEvaluator5_193 exposes read-only TryComputeXrayBreakdown for Decision X-Ray")
    check("typeof(FlowCoordinator).Assembly.Location" in flow_src and 'Path.Combine(dllDir, "card_scores.json")' in flow_src,
          "FlowCoordinator.LoadCardScores checks dllDir before mods/AiTeammate")
    check("public static bool DecisionXrayLog = false;" in flow_src and "AITEAMMATE_DECISION_XRAY" in flow_src,
          "FlowCoordinator defines DecisionXrayLog=false default and AITEAMMATE_DECISION_XRAY env override")
    check('"decisionXrayLog"' in mod_src and 'ParseBoolSetting(content, "decisionXrayLog", false)' in mod_src,
          "AiTeammateMod parses decisionXrayLog with default false")
    check("RerankTopKWithTrace(" in rerank_src and "gapTooLarge" in rerank_src and "blockedByDominanceGuard" in rerank_src,
          "CombatCrossAttnReranker5_226 provides RerankTopKWithTrace with gapTooLarge & blockedByDominanceGuard annotations")
    check("EmitDecisionXrayLog(" in p2_src and "FormatSimMismatchIfAny(" in p2_src and "ReconcileAndClearSimExpectation(" in p2_src,
          "P2DecisionEngine implements Decision X-Ray logger and SimMismatch reconciliation")
    check("ReconcileAndClearSimExpectation(cs, p2)" in duo_src,
          "LocalDuoHost invokes ReconcileAndClearSimExpectation when X-Ray switch is active")

    if os.path.exists(MOD_DLL) and os.path.exists(GAME_DLL):
        h1 = sha256_file(MOD_DLL)
        h2 = sha256_file(GAME_DLL)
        check(h1 == h2, "Dual-side AiTeammate.dll SHA256 identical (" + GAME_DLL + ")")
    else:
        check(False, "Both mod/AiTeammate.dll and game mods DLL must exist")

    # Compile & run C# runtime verification against compiled AiTeammate.dll
    cs_code = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

class Test5277Runner {
    static int pass = 0, fail = 0;
    static void Assert(bool cond, string msg) {
        if (cond) { Console.WriteLine("[C# PASS] " + msg); pass++; }
        else { Console.WriteLine("[C# FAIL] " + msg); fail++; }
    }
    static int Main(string[] args) {
        string realWeights = args[0];
        string sts2DataDir = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e) {
            try {
                string name = new AssemblyName(e.Name).Name + ".dll";
                string p = Path.Combine(sts2DataDir, name);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            } catch { }
            return null;
        };
        string tmpRoot = Path.Combine(Path.GetTempPath(), "test_5277_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmpRoot);
        try {
            string emptyBase = Path.Combine(tmpRoot, "empty_game_root");
            Directory.CreateDirectory(emptyBase);
            string versionedDir = Path.Combine(tmpRoot, "mods", "AiTeammate-v1.1.5-core");
            Directory.CreateDirectory(versionedDir);
            string workshopDir = Path.Combine(tmpRoot, "workshop", "content", "2868840", "3850470915");
            Directory.CreateDirectory(workshopDir);

            File.Copy(realWeights, Path.Combine(versionedDir, "nnue_value_weights.json"), true);
            File.Copy(realWeights, Path.Combine(workshopDir, "nnue_value_weights.json"), true);

            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_PATH", null);
            Environment.SetEnvironmentVariable("STS2_ROOT", null);

            string pVer = CombatNnueEvaluator5_193.ResolveDefaultPath(versionedDir, emptyBase);
            Assert(string.Equals(pVer, Path.Combine(versionedDir, "nnue_value_weights.json"), StringComparison.OrdinalIgnoreCase),
                "ResolveDefaultPath locates nnue_value_weights.json inside versioned folder AiTeammate-v1.1.5-core");
            bool loadedVer = CombatNnueEvaluator5_193.LoadFromPath(pVer, true);
            Assert(loadedVer && CombatNnueEvaluator5_193.IsLoaded,
                "CombatNnueEvaluator5_193 loads versioned-dir weights cleanly (IsLoaded=true)");

            string pWs = CombatNnueEvaluator5_193.ResolveDefaultPath(workshopDir, emptyBase);
            Assert(string.Equals(pWs, Path.Combine(workshopDir, "nnue_value_weights.json"), StringComparison.OrdinalIgnoreCase),
                "ResolveDefaultPath locates nnue_value_weights.json inside Steam Workshop folder");
            bool loadedWs = CombatNnueEvaluator5_193.LoadFromPath(pWs, true);
            Assert(loadedWs && CombatNnueEvaluator5_193.IsLoaded,
                "CombatNnueEvaluator5_193 loads Workshop-dir weights cleanly (IsLoaded=true)");

            // DefaultPath() against actual assembly location (mod/ or AiTeammate-v1.1.1-core/)
            bool reloadedDefault = CombatNnueEvaluator5_193.Reload();
            Assert(reloadedDefault && CombatNnueEvaluator5_193.IsLoaded && !string.IsNullOrEmpty(CombatNnueEvaluator5_193.LoadedPath),
                "CombatNnueEvaluator5_193.Reload() succeeds from live assembly dllDir -> " + CombatNnueEvaluator5_193.LoadedPath);

            // Decision X-Ray default-off & env override semantics
            Environment.SetEnvironmentVariable("AITEAMMATE_DECISION_XRAY", null);
            Assert(!FlowCoordinator.DecisionXrayLog, "FlowCoordinator.DecisionXrayLog defaults to false");
            Assert(!FlowCoordinator.IsDecisionXrayLogEffective(), "IsDecisionXrayLogEffective() is false by default");

            Environment.SetEnvironmentVariable("AITEAMMATE_DECISION_XRAY", "1");
            Assert(FlowCoordinator.IsDecisionXrayLogEffective(), "AITEAMMATE_DECISION_XRAY=1 enables Decision X-Ray");

            FlowCoordinator.DecisionXrayLog = true;
            Environment.SetEnvironmentVariable("AITEAMMATE_DECISION_XRAY", "0");
            Assert(!FlowCoordinator.IsDecisionXrayLogEffective(), "AITEAMMATE_DECISION_XRAY=0 overrides DecisionXrayLog=true to false");

            Environment.SetEnvironmentVariable("AITEAMMATE_DECISION_XRAY", null);
            Assert(FlowCoordinator.IsDecisionXrayLogEffective(), "DecisionXrayLog=true activates Decision X-Ray when env unset");
            FlowCoordinator.DecisionXrayLog = false;

            // SimMismatch reconciliation formatting
            MethodInfo mFmt = typeof(NativeTacticalRlEngine).GetMethod("FormatSimMismatchIfAny", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert(mFmt != null, "NativeTacticalRlEngine.FormatSimMismatchIfAny exists");
            if (mFmt != null) {
                string exact = (string)mFmt.Invoke(null, new object[] { 3, "P2", "SHRUG->DEFEND->STRIKE", 40, 40, 13, 13, 0, 0 });
                Assert(exact == null, "FormatSimMismatchIfAny returns null when prediction matches actual state exactly");

                string diff = (string)mFmt.Invoke(null, new object[] { 3, "P2", "SHRUG->DEFEND->STRIKE", 40, 46, 13, 8, 0, 1 });
                Assert(diff != null
                    && diff.Contains("[AiTeammate][SimMismatch]")
                    && diff.Contains("enemyHp=40->46(d=+6)")
                    && diff.Contains("block=13->8(d=-5)")
                    && diff.Contains("energy=0->1(d=+1)"),
                    "FormatSimMismatchIfAny formats exact enemyHp/block/energy deltas on mismatch");
            }
        } finally {
            try { Directory.Delete(tmpRoot, true); } catch { }
        }
        Console.WriteLine("C# Summary: pass=" + pass + " fail=" + fail);
        return fail == 0 ? 0 : 1;
    }
}
"""
    with tempfile.TemporaryDirectory(prefix="test_5277_bin_") as tdir:
        import json
        cs_path = os.path.join(tdir, "Test5277Runner.cs")
        exe_path = os.path.join(tdir, "Test5277Runner.dll")
        rc_path = os.path.join(tdir, "Test5277Runner.runtimeconfig.json")
        with open(cs_path, "w", encoding="utf-8") as f:
            f.write(cs_code)

        local_dll = os.path.join(tdir, "AiTeammate.dll")
        with open(GAME_DLL, "rb") as src, open(local_dll, "wb") as dst:
            dst.write(src.read())
        weights_src = os.path.join(GAME_MOD_DIR, "nnue_value_weights.json")
        with open(weights_src, "rb") as src, open(os.path.join(tdir, "nnue_value_weights.json"), "wb") as dst:
            dst.write(src.read())

        refs = [
            "/r:" + os.path.join(STS2_DATA, r)
            for r in (
                "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
                "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
                "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
            )
        ]
        refs.append("/r:" + local_dll)
        cmd = [
            CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001",
            "/nologo", "/target:exe", "/out:" + exe_path,
        ] + refs + [cs_path]
        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if comp.returncode != 0:
            print(comp.stdout)
            print(comp.stderr)
            check(False, "C# Test5277Runner compiled cleanly")
        else:
            check(True, "C# Test5277Runner compiled cleanly")
            with open(rc_path, "w", encoding="utf-8") as f:
                json.dump({
                    "runtimeOptions": {
                        "tfm": "net10.0",
                        "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                        "additionalProbingPaths": [STS2_DATA],
                    }
                }, f)
            dotnet_exe = r"C:\Program Files\dotnet\dotnet.exe"
            env = os.environ.copy()
            env["PATH"] = STS2_DATA + ";" + env.get("PATH", "")
            for dep in ("sts2.dll", "GodotSharp.dll", "0Harmony.dll"):
                dep_src = os.path.join(STS2_DATA, dep)
                if os.path.exists(dep_src):
                    with open(dep_src, "rb") as s, open(os.path.join(tdir, dep), "wb") as d:
                        d.write(s.read())
            run = subprocess.run([dotnet_exe, exe_path, weights_src, STS2_DATA], capture_output=True, text=True, encoding="utf-8", errors="replace", env=env)
            print(run.stdout.strip())
            if run.stderr.strip():
                print(run.stderr.strip())
            check(run.returncode == 0, "C# Test5277Runner exited rc=0")
            check("[AiTeammate][NNUE] loaded" in run.stdout and "missing-weights" not in run.stdout,
                  "Startup log confirms [AiTeammate][NNUE] loaded without missing-weights")

    print("\n[test_5_277_nnue_dlldir_and_decision_xray] Summary: pass=%d fail=%d" % (passed, failed))
    sys.exit(0 if failed == 0 else 1)


if __name__ == "__main__":
    main()
