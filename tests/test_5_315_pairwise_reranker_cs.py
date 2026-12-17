#!/usr/bin/env python3
"""Directive v1.3.0 Phase 3B verification suite (#5.315):
1. Strict C# 5 syntax redline check on src/PairwiseReranker5_315.cs
2. 3-DLL SHA-256 parity + 4 frozen weights SHA-256 invariance
3. Numerical bit-alignment test (csc.exe + dotnet exec):
   - 20 real samples from scratch/exp_v13/phase2_full/clean_pairs_v13.jsonl
     plus synthetic constant-masked & extreme-clipping stress vectors
   - Compare C# PairwiseReranker5_315.ComputeDeltaScore vs Python reference
   - Assert max absolute error < 1e-5
   - Verify AITEAMMATE_PAIRWISE_ALPHA env override
4. Hard lethal (boardCleared) guardrail unit tests:
   - Pure SelectBestIndexWithGuard (rank0 cleared, rank1 cleared, both cleared, none cleared)
   - End-to-end RerankTopKWithTrace with synthetic CombatState + BeamNode
5. Zero-invasion & fail-closed unit tests:
   - Unset/empty AITEAMMATE_PAIRWISE_WEIGHTS_PATH -> IsEnabled() == false, IsLoaded == false
   - Missing file / bad schema_ver / bad model_type / wrong dim -> safely disabled, no exception
6. run_ab_weights_v13.py pairwise CLI / env / log diagnostics tests
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import List, Tuple

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
MOD_DIR = REPO / "mod"
REPO_DLL = MOD_DIR / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DIR = REPO / "scratch" / "bin"
SCRATCH_DLL = SCRATCH_DIR / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

CANDIDATE_JSON = REPO / "scratch" / "exp_v13" / "phase3" / "reranker_v13_candidate.json"
CLEAN_PAIRS_JSONL = REPO / "scratch" / "exp_v13" / "phase2_full" / "clean_pairs_v13.jsonl"

PAIRWISE_CS = REPO / "src" / "PairwiseReranker5_315.cs"

FROZEN_WEIGHT_HASHES = {
    "nnue_value_weights.json": "d5cbe1a6c2a5de591670844cbe271ac5892d4eff659752b80cfbb680e001dc83",
    "combat_cross_attn_weights.json": "57879037593fd88f72dcbad9353a0023c58e8c6e2c2821c4b96f70719d753e54",
    "cross_attn_draft_weights.json": "261760c9d2d6101ac772e5ec2cb9fe182ff626f16f20805e00210379de14dd4e",
    "deepsets_draft_weights.json": "8aab1b062b2c84509dfbef6313cc6e962bb1e6af290841ed38906dc4bb3ccd6e",
}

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


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def strip_cs_comments_and_strings(src: str) -> str:
    # Remove block comments, line comments, and string literals for syntax redline scanning
    src = re.sub(r"/\*.*?\*/", " ", src, flags=re.S)
    src = re.sub(r"//[^\n]*", " ", src)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


def check_csharp5_redlines(cs_path: Path) -> None:
    raw = cs_path.read_text(encoding="utf-8")
    no_comments = re.sub(r"/\*.*?\*/", " ", raw, flags=re.S)
    no_comments = re.sub(r"//[^\n]*", " ", no_comments)
    # Check interpolated strings on code (after removing comments)
    has_interp = bool(re.search(r'(?<![A-Za-z0-9_])\$"', no_comments))
    check(not has_interp, f"C# 5 redline: no interpolated strings ($\"\") in {cs_path.name}")

    code = strip_cs_comments_and_strings(raw)
    patterns = [
        (r"\?\.", "null-conditional (?.)"),
        (r"\?\?=", "null-coalescing assignment (??=)"),
        (r"\bnameof\s*\(", "nameof(...)"),
        (r"\bout\s+var\b", "out var"),
        (r"\bnew\s*\(\s*\)", "target-typed new()"),
        (r"=>", "expression-bodied member / lambda (=>)"),
    ]
    for pat, label in patterns:
        m = re.search(pat, code)
        check(m is None, f"C# 5 redline: no {label} in {cs_path.name}")


def py_compute_delta(
    cf: List[float],
    mean: List[float],
    std: List[float],
    weights: List[float],
    alpha: float,
    std_eps: float = 1e-4,
    clip_val: float = 5.0,
) -> float:
    raw = 0.0
    for i in range(39):
        if std[i] < std_eps:
            norm = 0.0
        else:
            norm = (cf[i] - mean[i]) / std[i]
            if norm < -clip_val:
                norm = -clip_val
            elif norm > clip_val:
                norm = clip_val
        raw += weights[i] * norm
    return alpha * raw


def load_20_test_vectors() -> List[Tuple[str, List[float]]]:
    vectors: List[Tuple[str, List[float]]] = []
    lines = [ln.strip() for ln in CLEAN_PAIRS_JSONL.read_text(encoding="utf-8").splitlines() if ln.strip()]
    # Pick 18 real vectors evenly spread across clean_pairs_v13.jsonl (alternating cf_a / cf_b)
    step = max(1, len(lines) // 18)
    for k in range(18):
        rec = json.loads(lines[(k * step) % len(lines)])
        key = "cf_a" if (k % 2 == 0) else "cf_b"
        cf = [float(x) for x in rec[key]]
        vectors.append((f"real_{k:02d}_{rec.get('decision_id', '')}_{key}", cf))

    # Add 2 stress vectors testing constant-masked dims (std < 1e-4) and extreme clipping (+/-5)
    extreme_hi = [100.0] * 39  # triggers +5 clamp on active dims & 0 mask on std < 1e-4 dims
    extreme_lo = [-100.0] * 39  # triggers -5 clamp on active dims & 0 mask on std < 1e-4 dims
    vectors.append(("stress_extreme_hi_clip_and_const_mask", extreme_hi))
    vectors.append(("stress_extreme_lo_clip_and_const_mask", extreme_lo))
    return vectors


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public static class Test5315Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[CS PASS] " + msg); }
        else { _fail++; Console.WriteLine("[CS FAIL] " + msg); }
    }

    static T Uninit<T>()
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static Creature MakeCreature(int hp, int maxHp, int block)
    {
        Creature c = Uninit<Creature>();
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        return c;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block)
    {
        Player p = Uninit<Player>();
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        Creature c = MakeCreature(hp, maxHp, block);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        return p;
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { modDir, scratchBin, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string[] args)
    {
        string candJsonPath = args[0];
        string vecInPath = args[1];
        string scoreOutPath = args[2];

        // 1. Zero-invasion when env var unset
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, null);
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, null);
        PairwiseReranker5_315.ResetForTest();
        Check(!PairwiseReranker5_315.IsEnabled() && !PairwiseReranker5_315.IsLoaded,
            "Zero-invasion: disabled when AITEAMMATE_PAIRWISE_WEIGHTS_PATH is unset");

        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, "   ");
        Check(!PairwiseReranker5_315.IsEnabled() && !PairwiseReranker5_315.IsLoaded,
            "Zero-invasion: disabled when AITEAMMATE_PAIRWISE_WEIGHTS_PATH is whitespace");

        // 2. Safe fail-closed on missing / malformed JSON
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, @"F:\dev\AiTeammate\scratch\does_not_exist_5_315.json");
        Check(!PairwiseReranker5_315.IsEnabled() && !PairwiseReranker5_315.IsLoaded,
            "Fail-closed: missing file safely disables reranker without throwing");

        Check(!PairwiseReranker5_315.LoadFromJsonStringForTest("{\"schema_ver\":\"wrong\",\"model_type\":\"linear_diff\",\"alpha\":10.0}"),
            "Fail-closed: rejects wrong schema_ver");
        Check(!PairwiseReranker5_315.LoadFromJsonStringForTest("{\"schema_ver\":\"postsim_v1\",\"model_type\":\"mlp\",\"alpha\":10.0}"),
            "Fail-closed: rejects wrong model_type");
        Check(!PairwiseReranker5_315.LoadFromJsonStringForTest("{\"schema_ver\":\"postsim_v1\",\"model_type\":\"linear_diff\",\"alpha\":10.0,\"cand_mean\":[0],\"cand_std\":[1],\"weights\":[0]}"),
            "Fail-closed: rejects array length != 39");

        // 3. Load real candidate JSON via env var
        PairwiseReranker5_315.ResetForTest();
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, candJsonPath);
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, null);
        Check(PairwiseReranker5_315.IsEnabled() && PairwiseReranker5_315.IsLoaded,
            "Loaded reranker_v13_candidate.json via AITEAMMATE_PAIRWISE_WEIGHTS_PATH");
        Check(Math.Abs(PairwiseReranker5_315.GetEffectiveAlpha() - 10.0) < 1e-6,
            "Default alpha loaded from JSON == 10.0");

        // Score all 20 vectors and write out CSV: name,delta_default,delta_alpha5
        string[] lines = File.ReadAllLines(vecInPath, Encoding.UTF8);
        var outLines = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            string ln = lines[i].Trim();
            if (ln.Length == 0) continue;
            string[] parts = ln.Split('\t');
            string name = parts[0];
            string[] toks = parts[1].Split(',');
            float[] cf = new float[39];
            for (int j = 0; j < 39; j++)
            {
                cf[j] = float.Parse(toks[j], CultureInfo.InvariantCulture);
            }
            Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, null);
            double dDefault = PairwiseReranker5_315.ComputeDeltaScore(cf);

            Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, "5.0");
            double dAlpha5 = PairwiseReranker5_315.ComputeDeltaScore(cf);

            Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, "0.0");
            double dAlpha0 = PairwiseReranker5_315.ComputeDeltaScore(cf);
            Check(Math.Abs(dAlpha0) < 1e-9, "Alpha override 0.0 yields exact 0 delta for " + name);

            outLines.Add(string.Format(
                CultureInfo.InvariantCulture,
                "{0}\t{1:R}\t{2:R}",
                name, dDefault, dAlpha5));
        }
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, null);
        File.WriteAllLines(scoreOutPath, outLines.ToArray(), Encoding.UTF8);

        // 4. Pure SelectBestIndexWithGuard tests
        bool guardHit;
        // Case A: rank0 cleared, rank1 not cleared with +1000 delta -> rank0 must win
        int idxA = PairwiseReranker5_315.SelectBestIndexWithGuard(
            new double[] { 100.0, 99.0 },
            new double[] { -50.0, 1000.0 },
            new bool[] { true, false },
            out guardHit);
        Check(idxA == 0 && guardHit, "Guard Case A: rank0 boardCleared=true cannot be flipped by rank1 boardCleared=false");

        // Case B: rank1 cleared, rank0/rank2 not cleared with huge delta -> rank1 must win
        int idxB = PairwiseReranker5_315.SelectBestIndexWithGuard(
            new double[] { 100.0, 90.0, 95.0 },
            new double[] { 500.0, -20.0, 1000.0 },
            new bool[] { false, true, false },
            out guardHit);
        Check(idxB == 1 && guardHit, "Guard Case B: any boardCleared=true candidate beats all boardCleared=false candidates");

        // Case C: both rank0 and rank1 cleared -> higher finalScore wins, guard not triggered
        int idxC = PairwiseReranker5_315.SelectBestIndexWithGuard(
            new double[] { 100.0, 98.0 },
            new double[] { 0.0, 5.0 },
            new bool[] { true, true },
            out guardHit);
        Check(idxC == 1 && !guardHit, "Guard Case C: among two boardCleared=true candidates, higher finalScore wins");

        // Case D: none cleared -> normal rerank flip
        int idxD = PairwiseReranker5_315.SelectBestIndexWithGuard(
            new double[] { 100.0, 98.0 },
            new double[] { -1.0, 5.0 },
            new bool[] { false, false },
            out guardHit);
        Check(idxD == 1 && !guardHit, "Guard Case D: normal flip when no candidate clears board");

        // 5. End-to-end RerankTopKWithTrace lethal guard test with synthetic CombatState
        CombatState cs = Uninit<CombatState>();
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 2);
        Player p1 = MakePlayer(1UL, 60, 80, 0);
        Creature e0 = MakeCreature(20, 20, 0);
        SetFieldOrProp(cs, "_allies", new List<Creature> { p1.Creature });
        SetFieldOrProp(cs, "_enemies", new List<Creature> { e0 });

        // Cand 0: kills e0 (boardCleared == true), 0 block
        var simKill = new LearnedValueStore.SimCombatOverlay { SimEnergy = 0, SimCardsPlayedThisTurn = 2 };
        simKill.SimExtraDamage[e0] = 25;
        var nodeKill = new NativeTacticalRlEngine.BeamNode { Energy = 0, Steps = new List<NativePlannedAction>(), Sim = simKill };

        // Cand 1: does NOT kill e0 (boardCleared == false), huge block (+40) so pairwise delta favors it heavily
        var simBlock = new LearnedValueStore.SimCombatOverlay { SimEnergy = 0, SimActorBlock = 40, SimCardsPlayedThisTurn = 2 };
        var nodeBlock = new NativeTacticalRlEngine.BeamNode { Energy = 0, Steps = new List<NativePlannedAction>(), Sim = simBlock };

        // Craft extreme alpha so nodeBlock's delta overwhelms baseScore gap
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, "500.0");
        CombatCrossAttnReranker5_226.RerankTraceSummary trace;
        var winner = PairwiseReranker5_315.RerankTopKWithTrace(
            cs, p1,
            new List<NativeTacticalRlEngine.BeamNode> { nodeKill, nodeBlock },
            new List<double> { 100.0, 99.0 },
            out trace);
        Check(object.ReferenceEquals(winner, nodeKill),
            "End-to-end RerankTopKWithTrace preserves boardCleared=true winner even under alpha=500");
        Check(trace != null && trace.BlockedByDominanceGuard && trace.WinnerBeforeRank == 0,
            "End-to-end trace records BlockedByDominanceGuard=true and WinnerBeforeRank=0");

        // Unset env var -> RerankTopK becomes inert and returns rank0 without incrementing decisions
        long decBefore = PairwiseReranker5_315.TotalDecisions;
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, null);
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvAlphaOverride, null);
        var inertWinner = PairwiseReranker5_315.RerankTopK(
            cs, p1,
            new List<NativeTacticalRlEngine.BeamNode> { nodeBlock, nodeKill },
            new List<double> { 100.0, 99.0 });
        Check(object.ReferenceEquals(inertWinner, nodeBlock) && PairwiseReranker5_315.TotalDecisions == decBefore,
            "Unsetting env var immediately disables PairwiseReranker5_315 with zero side effects");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def test_ab_script_pairwise_wiring() -> None:
    sys.path.insert(0, str(REPO / "scripts"))
    import run_ab_weights_v13 as ab  # noqa: E402

    env_a = ab.build_arm_env(None, None, pairwise_path=None, pairwise_alpha=None)
    check(env_a.get("AITEAMMATE_PAIRWISE_WEIGHTS_PATH") is None, "Arm A env forces AITEAMMATE_PAIRWISE_WEIGHTS_PATH=None")
    check(env_a.get("AITEAMMATE_PAIRWISE_ALPHA") is None, "Arm A env forces AITEAMMATE_PAIRWISE_ALPHA=None")

    env_b = ab.build_arm_env(None, None, pairwise_path=str(CANDIDATE_JSON), pairwise_alpha=7.5)
    check(
        env_b.get("AITEAMMATE_PAIRWISE_WEIGHTS_PATH") == os.path.abspath(str(CANDIDATE_JSON)),
        "Arm B env sets absolute AITEAMMATE_PAIRWISE_WEIGHTS_PATH",
    )
    check(env_b.get("AITEAMMATE_PAIRWISE_ALPHA") == "7.5", "Arm B env sets AITEAMMATE_PAIRWISE_ALPHA=7.5")

    env_b_def = ab.build_arm_env(None, None, pairwise_path=str(CANDIDATE_JSON), pairwise_alpha=None)
    check(env_b_def.get("AITEAMMATE_PAIRWISE_ALPHA") is None, "Arm B env leaves AITEAMMATE_PAIRWISE_ALPHA unset by default")

    # Test log diagnostics parsing for PairwiseReranker summary line
    with tempfile.NamedTemporaryFile("w", suffix=".log", delete=False, encoding="utf-8") as tf:
        tf.write("[AiTeammate][PairwiseReranker][Summary] pairwise_enabled=1 decisions=42 flips=5 flip_rate=11.90% guard_blocks=1 avg_ms=0.123 alpha=10.000\n")
        tmp_log = tf.name
    try:
        diag = ab.extract_log_diagnostics([tmp_log])
        check(diag["calls"] == 42 and diag["changed"] == 5, f"Log diag parses pairwise decisions=42 flips=5 (got {diag})")
        check(diag["pairwise_guard_blocks"] == 1, "Log diag parses pairwise_guard_blocks=1")
    finally:
        try:
            os.remove(tmp_log)
        except OSError:
            pass

    # Dry-run CLI test
    rc = ab.main([
        "--act2-curriculum", "--party-size", "4", "--snapshot-limit", "2",
        "--arm-b-pairwise-weights", str(CANDIDATE_JSON),
        "--arm-b-pairwise-alpha", "10.0",
        "--dry-run",
    ])
    check(rc == 0, f"run_ab_weights_v13.py --dry-run with pairwise flags exited 0 (got {rc})")


def main() -> int:
    # 1. C# 5 redline check
    check_csharp5_redlines(PAIRWISE_CS)

    # 2. 3-DLL SHA-256 parity
    h_repo = sha256_file(REPO_DLL)
    h_game = sha256_file(GAME_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    check(h_repo == h_game == h_scratch, f"3-DLL SHA-256 identical ({h_repo})")

    # 3. 4 frozen weights unchanged
    for fname, expected_hash in FROZEN_WEIGHT_HASHES.items():
        actual_hash = sha256_file(MOD_DIR / fname)
        check(actual_hash == expected_hash, f"Frozen weight unchanged: {fname}")

    # 4. Prepare 20 test vectors & compile/run C# harness
    model = json.loads(CANDIDATE_JSON.read_text(encoding="utf-8"))
    mean = [float(x) for x in model["cand_mean"]]
    std = [float(x) for x in model["cand_std"]]
    weights = [float(x) for x in model["weights"]]
    alpha = float(model["alpha"])

    vectors = load_20_test_vectors()
    check(len(vectors) == 20, f"Loaded 20 test vectors (18 real + 2 stress)")

    vec_in = SCRATCH_DIR / "test_5_315_vectors.tsv"
    score_out = SCRATCH_DIR / "test_5_315_scores.tsv"
    vec_lines = [f"{name}\t" + ",".join(f"{v:.8g}" for v in cf) for name, cf in vectors]
    vec_in.write_text("\n".join(vec_lines) + "\n", encoding="utf-8")

    runner_cs = SCRATCH_DIR / "Test5315Runner.cs"
    runner_exe = SCRATCH_DIR / "Test5315Runner.exe"
    runner_cs.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll",
        "System.Console.dll", "System.Runtime.Serialization.Formatters.dll",
        "GodotSharp.dll", "sts2.dll",
    ]
    cmd = [CSC, "/nostdlib", "/noconfig", "/target:exe", "/utf8output", "/nowarn:1685,1701,1702", f"/out:{runner_exe}"]
    for r in refs:
        p = STS2_DIR / r
        if p.exists():
            cmd.append(f"/r:{p}")
    cmd.append(f"/r:{SCRATCH_DLL}")
    cmd.append(str(runner_cs))

    res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(res.returncode == 0, f"Compiled C# test harness Test5315Runner (exit={res.returncode})")
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        return 1

    runtime_cfg = SCRATCH_DIR / "Test5315Runner.runtimeconfig.json"
    runtime_cfg.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
        }
    }), encoding="utf-8")

    run_res = subprocess.run(
        [DOTNET, "exec", str(runner_exe), str(CANDIDATE_JSON), str(vec_in), str(score_out)],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
    )
    print(run_res.stdout.strip())
    if run_res.stderr.strip():
        print(run_res.stderr.strip())
    check(run_res.returncode == 0, f"C# test harness passed (exit={run_res.returncode})")

    # 5. Numerical bit-alignment check across all 20 vectors (default alpha=10.0 and override alpha=5.0)
    out_rows = [ln.strip() for ln in score_out.read_text(encoding="utf-8-sig").splitlines() if ln.strip()]
    check(len(out_rows) == 20, f"C# harness produced 20 score rows (got {len(out_rows)})")

    max_err_default = 0.0
    max_err_alpha5 = 0.0
    for (name, cf), row in zip(vectors, out_rows):
        parts = row.split("\t")
        cs_default = float(parts[1])
        cs_alpha5 = float(parts[2])
        py_default = py_compute_delta(cf, mean, std, weights, alpha)
        py_alpha5 = py_compute_delta(cf, mean, std, weights, 5.0)
        err_def = abs(cs_default - py_default)
        err_a5 = abs(cs_alpha5 - py_alpha5)
        if err_def > max_err_default:
            max_err_default = err_def
        if err_a5 > max_err_alpha5:
            max_err_alpha5 = err_a5

    max_err = max(max_err_default, max_err_alpha5)
    check(
        max_err < 1e-5,
        f"Numerical alignment C# vs Python across 20 vectors: max_abs_err={max_err:.3e} (default={max_err_default:.3e}, alpha5={max_err_alpha5:.3e}) < 1e-5",
    )

    # 6. run_ab_weights_v13.py wiring checks
    test_ab_script_pairwise_wiring()

    print(f"\n=== Summary: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
