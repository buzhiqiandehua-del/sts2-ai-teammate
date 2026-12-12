#!/usr/bin/env python3
"""Directive #5.267 (Wuppy REST:RESTORE OOD Guard & High-HP Rest Heal Gate) verification suite:
1. Wuppy Restore gate full matrix:
   - Healthy/lightly hurt Wuppy (29/30 = 97%, 20/30 = 67%) + canSmith=true -> ShouldAllowWuppyRestore == false
   - Healthy Wuppy with canSmith=false -> ShouldAllowWuppyRestore == true
   - Dead/critical Wuppy (0/30, 8/30 = 27%) + healthy self (0.80) -> ShouldAllowWuppyRestore == true
     and ShouldPrioritizeWuppyRestoreOod == true
   - Critical Wuppy (0/30) + critical self (0.35) -> ShouldAllowWuppyRestore == false (protect self first)
2. QuestSemantics RestSiteDecisionEvaluator Wuppy scoring:
   - WuppyHpRatio=0.80 -> scores 28.0 (strictly below Smith)
   - WuppyHpRatio=0.0 -> scores 92.0 (96.0 before boss), beating normal Smith
3. Vocab ContainsKey & BuildRestSiteFrame / EvaluateRestSite OOD parity:
   - AlphaDefectVocab.ContainsKey("REST:RESTORE") accurately reflects loaded vocab
   - Static audit confirms synchronized stripping of RestoreRestSiteOption when !vocab.ContainsKey("REST:RESTORE")
4. Self high-HP Heal-vs-Smith gate full matrix:
   - 0.97 / 0.75 / coop non-boss 0.65 -> ShouldBlockRestHealForSmith == true
   - Coop before-boss 0.65 / injured 0.40 / canSmith=false -> ShouldBlockRestHealForSmith == false
   - FlowAndRoomPatches.cs SpireStrategist high-HP heal threshold aligned to 0.75.
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


CS_HARNESS = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;
using AiTeammate.AlphaDefect;

public static class Test5267Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // 1. Wuppy restore gates
        bool w29 = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(29, 30, 0.90, true, false);
        bool w20Mid = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(20, 30, 0.90, true, false);
        bool w20Boss = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(20, 30, 0.90, true, true);
        bool wFull = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(30, 30, 0.90, false, false);
        bool wNoSmith = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(20, 30, 0.90, false, false);
        Check(!w29 && !w20Mid && !w20Boss && !wFull && wNoSmith,
            "Healthy Wuppy (29/30, 20/30) blocked when canSmith=true; full Wuppy blocked; no-smith allowed");

        bool wDeadHealthySelf = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(0, 30, 0.80, true, false);
        bool wCritHealthySelf = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(8, 30, 0.80, true, false);
        bool oodDead = AlphaDefectMacroEngine.ShouldPrioritizeWuppyRestoreOod(0, 30, 0.80, false);
        bool oodCrit = AlphaDefectMacroEngine.ShouldPrioritizeWuppyRestoreOod(8, 30, 0.80, false);
        bool oodHealthy = AlphaDefectMacroEngine.ShouldPrioritizeWuppyRestoreOod(29, 30, 0.90, false);
        Check(wDeadHealthySelf && wCritHealthySelf && oodDead && oodCrit && !oodHealthy,
            "Dead (0/30) or critical (8/30) Wuppy with healthy self allowed & prioritized in OOD fallback");

        bool wDeadLowSelf = AlphaDefectMacroEngine.ShouldAllowWuppyRestore(0, 30, 0.35, true, false);
        bool oodLowSelf = AlphaDefectMacroEngine.ShouldPrioritizeWuppyRestoreOod(0, 30, 0.35, false);
        Check(!wDeadLowSelf && !oodLowSelf,
            "Critical self (35% HP) forbids sacrificing campfire for dead Wuppy (0/30)");

        // 2. QuestSemantics RestSiteDecisionEvaluator Wuppy scoring
        var stHealthyWuppy = new RestSiteState { WuppyNeedsRestore = true, WuppyHpRatio = 0.80 };
        double sRestoreHealthy = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("restore", stHealthyWuppy, 0.85, 1.0, 5, 10.0, false);
        double sSmithNormal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", stHealthyWuppy, 0.85, 1.0, 5, 10.0, false);
        Check(sRestoreHealthy < sSmithNormal && sRestoreHealthy <= 31.0,
            string.Format("QuestSemantics scores healthy Wuppy (0.80) restore={0:F1} << smith={1:F1}", sRestoreHealthy, sSmithNormal));

        var stDeadWuppy = new RestSiteState { WuppyNeedsRestore = true, WuppyHpRatio = 0.0 };
        double sRestoreDead = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("restore", stDeadWuppy, 0.85, 1.0, 5, 10.0, false);
        double sSmithPlain = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", stDeadWuppy, 0.85, 1.0, 5, 10.0, false);
        Check(sRestoreDead > sSmithPlain && sRestoreDead >= 89.0,
            string.Format("QuestSemantics scores dead Wuppy (0.0) restore={0:F1} > plain smith={1:F1}", sRestoreDead, sSmithPlain));

        var stNoWuppy = new RestSiteState { WuppyNeedsRestore = false, WuppyHpRatio = 1.0 };
        double sRestoreNone = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("restore", stNoWuppy, 0.85, 1.0, 5, 10.0, false);
        Check(sRestoreNone < -500.0, "QuestSemantics rejects restore when !WuppyNeedsRestore");

        // 3. AlphaDefectVocab.ContainsKey on real deployed vocab files
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core";
        string defectVocabPath = Path.Combine(modDir, "vocab_defect_v19.json");
        string ironcladVocabPath = Path.Combine(modDir, "vocab_ironclad_v28.json");
        var defectVocab = AlphaDefectVocab.LoadFromFile(defectVocabPath);
        var ironcladVocab = AlphaDefectVocab.LoadFromFile(ironcladVocabPath);
        Check(!defectVocab.ContainsKey("REST:RESTORE") && defectVocab.ContainsKey("REST:HEAL"),
            "AlphaDefectVocab.ContainsKey reports REST:RESTORE absent in defect_v19 & REST:HEAL present");
        Check(ironcladVocab.ContainsKey("REST:HEAL") && ironcladVocab.ContainsKey("REST:SMITH"),
            "AlphaDefectVocab.ContainsKey confirms REST:HEAL & REST:SMITH in ironclad_v28");

        // 4. Self high-HP rest Heal vs Smith gate
        bool b97 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.97, true, 15, 0, false, true);
        bool b75 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.75, true, 20, 0, true, false);
        bool b65CoopMid = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.65, true, 20, 0, false, true);
        bool b65CoopBoss = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.65, true, 20, 0, true, true);
        bool b40Low = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.40, true, 25, 0, false, true);
        bool bNoSmith = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.95, false, 10, 0, false, true);
        bool bExtraTentLow = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.75, true, 20, 10, false, true);
        bool bExtraTentHigh = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.86, true, 20, 10, false, true);
        Check(b97 && b75 && b65CoopMid && !b65CoopBoss && !b40Low && !bNoSmith && !bExtraTentLow && bExtraTentHigh,
            "ShouldBlockRestHealForSmith enforces 0.75/0.62 coop mid-act blocks and spares boss/low-hp/no-smith/RegalPillow<0.85");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    obs_cs = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroObs.cs").read_text(encoding="utf-8", errors="replace")
    eng_cs = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs").read_text(encoding="utf-8", errors="replace")
    frp_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")

    idx_obs_rest = obs_cs.find("public static MacroEncodedFrame BuildRestSiteFrame(")
    obs_rest_slice = obs_cs[idx_obs_rest:idx_obs_rest + 1800] if idx_obs_rest >= 0 else ""
    idx_eng_rest = eng_cs.find("public static MacroDecisionResult EvaluateRestSite(")
    idx_eng_smith = eng_cs.find("public static MacroDecisionResult EvaluateSmithUpgrade(")
    eng_rest_slice = eng_cs[idx_eng_rest:idx_eng_smith] if (idx_eng_rest >= 0 and idx_eng_smith > idx_eng_rest) else ""

    check('ContainsKey("REST:RESTORE")' in obs_rest_slice and "RestoreRestSiteOption" in obs_rest_slice,
          "AlphaDefectMacroObs.BuildRestSiteFrame strips RestoreRestSiteOption when !vocab.ContainsKey('REST:RESTORE')")
    check('ContainsKey("REST:RESTORE")' in eng_rest_slice and "IsRestoreRestOption(ro)" in eng_rest_slice,
          "AlphaDefectMacroEngine.EvaluateRestSite strips RestoreRestSiteOption in sync with BuildRestSiteFrame")
    check("ShouldAllowWuppyRestore" in eng_rest_slice and "ShouldPrioritizeWuppyRestoreOod" in eng_rest_slice and "ShouldBlockRestHealForSmith" in eng_rest_slice,
          "EvaluateRestSite enforces Wuppy restore & self high-HP heal gates")
    check("num5 >= 0.75 && num7 >= 0 && flag2" in frp_cs,
          "FlowAndRoomPatches.cs SpireStrategist high-HP heal threshold aligned to 0.75")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5267Runner.cs"
    exe_path = scratch_bin / "Test5267Runner.exe"
    rc_path = scratch_bin / "Test5267Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5267Runner exited rc={proc.returncode}")

    print(f"\n[test_5_267_rest_wuppy_and_smith_guard] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
