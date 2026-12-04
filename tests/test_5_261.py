#!/usr/bin/env python3
r"""Directive #5.261 verification suite (v1.0 Release Freeze):
1. Search Tree UI & [F6] hotkey disabled by default unless AITEAMMATE_DEBUG_SEARCH_TREE=1.
2. All 6 re-exported ONNX files (FP32 & FP16) contain 0 baked_content nodes/initializers and 100.0% Top-1 parity.
3. Zero hardcoded F:\ or C:\Users\ paths in production src/ files compiled by build.ps1.
4. Runtime AlphaDefectContentExtractor reflects over sts2.dll and runs end-to-end on clean FP16 ONNX.
5. Missing-ONNX directory gracefully falls back without throwing.
6. GitHub OSS standard files (.gitignore, LICENSE, THIRD_PARTY_LICENSES.txt, bilingual README.md, packager)
   and dist/ release zips contain zero forbidden assets.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

import onnx

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
ML_DIR = REPO / "ml" / "alphadefect"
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
using MegaCrit.Sts2.Core.Models;

public static class Test5261Runner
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
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return System.Reflection.Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args[0]);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll(string emptyTempDir)
    {
        // 1. Search Tree UI gating
        Environment.SetEnvironmentVariable("AITEAMMATE_DEBUG_SEARCH_TREE", null);
        Check(!FlowCoordinator.ShowSearchTreeUi && !AiTeammateUiToggleOverlay.IsSearchTreeDebugEnabled(),
            "SearchTreeUI & F6 hotkey disabled by default");
        AiTeammateUiToggleOverlay.ToggleSearchTreeUi("test");
        Check(!FlowCoordinator.ShowSearchTreeUi,
            "ToggleSearchTreeUi is a no-op when AITEAMMATE_DEBUG_SEARCH_TREE is unset");
        Environment.SetEnvironmentVariable("AITEAMMATE_DEBUG_SEARCH_TREE", "1");
        Check(AiTeammateUiToggleOverlay.IsSearchTreeDebugEnabled(),
            "IsSearchTreeDebugEnabled turns true when AITEAMMATE_DEBUG_SEARCH_TREE=1");
        Environment.SetEnvironmentVariable("AITEAMMATE_DEBUG_SEARCH_TREE", null);

        Environment.SetEnvironmentVariable("AITEAMMATE_DEBUG_REVIEW_UI", null);
        Check(AiTeammateUiToggleOverlay.SupportedToggleButtons.Length == 2 && !AiTeammateUiToggleOverlay.IsReviewUiDebugEnabled(),
            "Review UI hidden by default (2 player HUD buttons)");
        AiTeammateUiToggleOverlay.ToggleReviewPause("test");
        Check(FlowCoordinator.CurrentReviewMode == FlowCoordinator.CombatReviewMode.Off,
            "ToggleReviewPause is a no-op and stays Off when AITEAMMATE_DEBUG_REVIEW_UI is unset");

        // 2. Ensure ModelDb static init runs cleanly so AlphaDefectContentExtractor reflects over sts2.dll
        try { System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(ModelDb).TypeHandle); } catch { }
        try { ModelDb.Init(); } catch { }

        string metaPath = @"F:\dev\AiTeammate\ml\alphadefect\macro_ironclad_v28_meta.json";
        string vocabPath = @"F:\dev\AiTeammate\ml\alphadefect\vocab_ironclad_v28.json";
        var vocab = AlphaDefectVocab.LoadFromFile(vocabPath);
        AlphaDefectContentExtractor.ClearCache();
        var matrix = AlphaDefectContentExtractor.GetOrBuildContentMatrix("IRONCLAD", vocab, metaPath);
        int nzCount = 0;
        if (matrix != null && matrix.Data != null)
        {
            for (int i = 0; i < matrix.Data.Length; i++) if (matrix.Data[i] != 0.0f) nzCount++;
        }
        Check(matrix != null && matrix.VocabRows == 2557 && matrix.FeatureCols == 1195 && nzCount > 5000,
            "AlphaDefectContentExtractor builds [2557, 1195] from sts2.dll (nonzero=" + nzCount + ")");

        // 3. Load clean FP16 IRONCLAD model and evaluate a synthetic frame
        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_PRECISION", "fp16");
        Environment.SetEnvironmentVariable("AITEAMMATE_ALPHADEFECT_MODEL_DIR", @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate");
        var sess = AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD");
        Check(sess != null && sess.RequiresContentFeats && sess.ContentMatrix != null && sess.ModelPath.EndsWith("_fp16.onnx"),
            "Loaded dynamic FP16 IRONCLAD session requiring content_feats (" + (sess != null ? Path.GetFileName(sess.ModelPath) : "null") + ")");

        var frame = new MacroEncodedFrame();
        frame.Header = new long[34];
        frame.Header[0] = 28; frame.Header[1] = 0; frame.Header[2] = 2; frame.Header[3] = 2;
        frame.Header[6] = 0; frame.Header[7] = 1; frame.Header[8] = 75; frame.Header[9] = 80;
        frame.Header[10] = 99; frame.Header[25] = 1; frame.Header[26] = 1;
        frame.NumTokens = 2;
        frame.TokInts = new long[] {
            10, 0, 0, -1, 0,
            0, vocab.IdQuiet("CARD.BASH"), 6, 0, 0
        };
        frame.TokFeatsStride = 22;
        frame.TokFeats = new float[2 * 22];
        frame.NumCands = 2;
        frame.CandInts = new long[] {
            0, 1, -1, vocab.IdQuiet("CARD.ANGER"), 0,
            5, -1, -1, vocab.IdQuiet("ALT:SKIP"), 0
        };
        frame.CandFeatsStride = 14;
        frame.CandFeats = new float[2 * 14];
        frame.CandidateLabels = new string[] { "CARD.ANGER", "ALT:SKIP" };
        var evalRes = AlphaDefectMacroEngine.EvaluateFrame(sess, frame);
        Check(evalRes != null && evalRes.Success && evalRes.AllLogits != null && evalRes.AllLogits.Length == 2,
            "EvaluateFrame succeeded on dynamic FP16 ONNX (chosen=" + (evalRes != null ? evalRes.ChosenLabel : "null") + ")");

        // 4. Missing ONNX graceful fallback test
        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_ALPHADEFECT_MODEL_DIR", emptyTempDir);
        var missingSess = AlphaDefectSessionManager.GetOrLoadByModelSpec("IRONCLAD_MISSING_TEST", null, null, null);
        Check(missingSess == null,
            "Missing ONNX directory returns null cleanly without throwing");

        Environment.SetEnvironmentVariable("AITEAMMATE_ALPHADEFECT_MODEL_DIR", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_PRECISION", null);

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def test_onnx_and_paths() -> None:
    # 1. All 6 ONNX models (FP32 & FP16) have 0 baked_content and 100% Top-1 parity
    chars = [
        ("defect", 19),
        ("regent", 20),
        ("silent", 23),
        ("fool", 27),
        ("ironclad", 28),
        ("necrobinder", 28),
    ]
    for ch, fmt in chars:
        meta = json.loads((ML_DIR / f"macro_{ch}_v{fmt}_meta.json").read_text(encoding="utf-8"))
        check(meta.get("has_baked_content") is False, f"{ch} meta declares has_baked_content=False")
        p = meta["parity"]
        check(p["top1_matches"] == p["num_frames"] and p["fp16_top1_matches"] == p["num_frames"],
              f"{ch} FP32 ({p['top1_matches']}/{p['num_frames']}) and FP16 ({p['fp16_top1_matches']}/{p['num_frames']}) hit 100% Top-1 parity")
        for prec in ("fp32", "fp16"):
            op = ML_DIR / f"macro_{ch}_v{fmt}_{prec}.onnx"
            m = onnx.load(str(op), load_external_data=False)
            bad_i = [i.name for i in m.graph.initializer if "baked_content" in i.name.lower()]
            bad_n = [n.name for n in m.graph.node if "baked_content" in (n.name or "").lower()]
            has_cf = any(inp.name == "content_feats" for inp in m.graph.input)
            check(not bad_i and not bad_n and has_cf,
                  f"{op.name} has 0 baked_content and accepts dynamic content_feats")

    # 2. Mod install dir has zero catalog.json and zero legacy _fp32.onnx
    leaked_cat = list(MOD_DIR.rglob("*catalog*.json"))
    leaked_fp32 = list(MOD_DIR.glob("macro_*_fp32.onnx"))
    check(not leaked_cat and not leaked_fp32,
          f"mods/AiTeammate has 0 catalog.json and 0 legacy _fp32.onnx (cat={len(leaked_cat)}, fp32={len(leaked_fp32)})")

    # 3. Production C# sources compiled by build.ps1 contain zero hardcoded F:\ or C:\Users\ paths
    build_txt = (REPO / "build.ps1").read_text(encoding="utf-8")
    prod_files = re.findall(r'Join-Path \$RepoRoot "([^"]+\.cs)"', build_txt)
    check(len(prod_files) >= 40, f"Parsed {len(prod_files)} production .cs files from build.ps1")
    hardcoded_hits = []
    for rel in prod_files:
        txt = (REPO / rel).read_text(encoding="utf-8", errors="replace")
        for idx, line in enumerate(txt.splitlines(), 1):
            if ("F:\\" in line or "C:\\Users\\" in line) and not line.strip().startswith("//"):
                hardcoded_hits.append(f"{rel}:{idx}")
    check(len(hardcoded_hits) == 0, f"Zero hardcoded F:\\ or C:\\Users\\ paths in production src/ ({hardcoded_hits})")


def test_github_release_kit() -> None:
    gi = (REPO / ".gitignore").read_text(encoding="utf-8")
    for pat in ("*.onnx", "*.pt", "scratch/", "dist/", "sts2.dll", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll"):
        check(pat in gi, f".gitignore ignores {pat}")

    lic = (REPO / "LICENSE").read_text(encoding="utf-8")
    tp = (REPO / "THIRD_PARTY_LICENSES.txt").read_text(encoding="utf-8")
    rm = (REPO / "README.md").read_text(encoding="utf-8")
    pk = REPO / "scripts" / "package_release_v1_0.ps1"

    check("MIT License" in lic, "LICENSE contains MIT License")
    check("Qiyue Chen" in tp and "Microsoft.ML.OnnxRuntime" in tp and "Harmony" in tp,
          "THIRD_PARTY_LICENSES.txt covers AlphaDefect, OnnxRuntime, and Harmony")
    check("84.6%" in rm and "52.5%" in rm and "22.5%" in rm and "AlphaDefect" in rm and "v1.1" in rm,
          "Bilingual README.md contains v1.0 benchmarks, AlphaDefect credit, and v1.1 roadmap")
    check(pk.exists(), "scripts/package_release_v1_0.ps1 exists")

    # Verify packaged zips in dist/ if present
    core_zip = REPO / "dist" / "AiTeammate-v1.0.0-core.zip"
    w_zip = REPO / "dist" / "AiTeammate-v1.0.0-alphadefect-weights.zip"
    check(core_zip.exists() and core_zip.stat().st_size > 0, f"Core release zip exists: {core_zip.name}")
    check(w_zip.exists() and w_zip.stat().st_size > 0, f"Weights release zip exists: {w_zip.name}")
    if core_zip.exists() and w_zip.exists():
        forbidden = {"sts2.dll", "spirestrategist.dll", "combatsolver.dll", "sts2-ritsulib.dll", "0harmony.dll"}
        with zipfile.ZipFile(core_zip) as zf:
            names = [n.lower() for n in zf.namelist()]
            check(not any("catalog" in n or n in forbidden or n.endswith(".onnx") for n in names),
                  "Core zip has zero catalog.json, game DLLs, or ONNX weights")
            check("aiteammate.dll" in names and "third_party_licenses.txt" in names and "readme.md" in names,
                  "Core zip includes AiTeammate.dll, THIRD_PARTY_LICENSES.txt, and README.md")
        with zipfile.ZipFile(w_zip) as zf:
            names = [n.lower() for n in zf.namelist()]
            onnx_names = [n for n in names if n.endswith(".onnx")]
            check(len(onnx_names) == 6 and all(n.endswith("_fp16.onnx") for n in onnx_names),
                  f"Weights zip includes all 6 clean FP16 ONNX files ({len(onnx_names)})")


def run_cs_tests() -> None:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5261Runner.cs"
    exe_path = scratch_bin / "Test5261Runner.exe"
    rc_path = scratch_bin / "Test5261Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Linq.dll", "System.Text.Json.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    with tempfile.TemporaryDirectory() as empty_td:
        proc = subprocess.run([DOTNET, "exec", str(exe_path), empty_td], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5261Runner exited rc={proc.returncode}")


def main() -> int:
    test_onnx_and_paths()
    test_github_release_kit()
    run_cs_tests()
    print(f"\n[test_5_261] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
