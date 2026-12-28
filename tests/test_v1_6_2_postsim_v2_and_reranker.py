#!/usr/bin/env python3
"""Directive B1 offline verification suite (postsim_v2 47-dim + PairwiseReranker5_315 + Python pipeline).

Covers:
1. PostSimCandidateFeatures5_313 (postsim_v2, 47-dim):
   - Schema version, dim=47, MaxSafeEnemyHp=5000 (covers 3275 HP Act 3 4P Boss).
   - 8 new features (indices 39..46), orthogonality between cf[20] and cf[40].
   - SimCombatOverlay.Clone() preserves SimArtifactWastedDebuffCount & SimEnrageStrGainedTotal.
2. PairwiseReranker5_315:
   - Inert when AITEAMMATE_PAIRWISE_WEIGHTS_PATH is unset.
   - Rejects postsim_v1 / 39-dim JSON; loads postsim_v2 47-dim JSON exported by constrained v2 trainer.
   - Exact Python-vs-C# parity on ComputeDeltaScore(cf, effAlpha, out rawScore).
   - Pure overblock guard integration (ShouldBlockPureOverblockOverride).
3. Python counterfactual & constrained training pipeline:
   - collect_counterfactual_pairs_v13: default workers=3, expected_cand_dim=47, expected_schema=postsim_v2,
     multi-dir snapshot merging + deduplication + FORBIDDEN_SEEDS hard rejection + old postsim_v1 cache rejection.
   - train_pairwise_reranker_constrained_v2: synthetic 47-dim end-to-end SPG convex solve,
     monotonic sign bounds verification (including dims 39,40,41,43,44,46), JSON export loaded directly by C#.
4. Guardrails:
   - 3x AiTeammate.dll SHA-256 identical.
   - Zero diff on mod/*.json & CombatNnueEvaluator5_193.cs; CombatCrossAttnReranker5_226.cs rs.Act untouched.
"""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any, Dict, List

import numpy as np

REPO = Path(r"F:\dev\AiTeammate")
SCRIPTS_DIR = REPO / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

import collect_counterfactual_pairs_v13 as p2c  # noqa: E402
import train_pairwise_reranker_constrained_v2 as p3c  # noqa: E402

try:
    import train_pairwise_reranker_v13 as p3a  # noqa: E402
except ModuleNotFoundError:
    p3a = None

STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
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


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def make_synthetic_v2_pairs(n_snaps: int = 15, pairs_per_snap: int = 2, seed: int = 123) -> List[Dict[str, Any]]:
    rng = np.random.default_rng(seed)
    rows: List[Dict[str, Any]] = []
    for s in range(n_snaps):
        sid = f"snap-syn-{s:03d}"
        for k in range(pairs_per_snap):
            cfa = rng.uniform(0.0, 1.0, size=47).astype(np.float64)
            cfb = cfa + rng.normal(0.0, 0.25, size=47)
            cfb = np.clip(cfb, 0.0, 2.0)
            # True physical signal: higher eff_block_ratio (39), lower overblock_waste (40),
            # lower art_waste (43), lower enrage_str (44), higher lethal_saved (46)
            true_adv = (
                8.0 * (cfb[39] - cfa[39])
                - 6.0 * (cfb[40] - cfa[40])
                - 7.0 * (cfb[43] - cfa[43])
                - 9.0 * (cfb[44] - cfa[44])
                + 12.0 * (cfb[46] - cfa[46])
                + 5.0 * (cfb[26] - cfa[26])
                - 8.0 * (cfb[4] - cfa[4])
            )
            delta_cost = float(-true_adv + rng.normal(0.0, 1.0))
            if abs(delta_cost) < 1.5:
                delta_cost = -5.0 if true_adv >= 0 else 5.0
            rows.append(
                {
                    "snapshot_id": sid,
                    "decision_id": f"{sid}-d{k}",
                    "margin": 3.5,
                    "base_score_a": 100.0,
                    "base_score_b": 96.5,
                    "delta_cost": round(delta_cost, 3),
                    "cf_a": [round(float(x), 5) for x in cfa],
                    "cf_b": [round(float(x), 5) for x in cfb],
                    "ctx_f": [0.7, 0.2, 1.0, 1.0, 1.0, 0.67, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0],
                    "cf_l1_diff": float(np.sum(np.abs(cfb - cfa))),
                }
            )
    return rows


def test_python_pipeline() -> Tuple[Dict[str, Any], List[float], float]:
    # 1. Collector defaults & multi-dir + FORBIDDEN_SEEDS + stale cache rejection
    args = p2c.parse_args([])
    check(args.workers == 3, f"Collector default --workers == 3 (got {args.workers})")
    check(args.expected_cand_dim == 47, f"Collector default --expected-cand-dim == 47 (got {args.expected_cand_dim})")
    check(args.expected_schema == "postsim_v2", f"Collector default --expected-schema == postsim_v2 (got {args.expected_schema})")

    with tempfile.TemporaryDirectory(prefix="test_b1_py_") as tmp_str:
        tmp = Path(tmp_str)
        # 1a. Multi-dir merge & dedup
        d1 = tmp / "dir1"
        d2 = tmp / "dir2"
        d1.mkdir()
        d2.mkdir()
        save_ok_1 = json.dumps({"seed": 50001, "players": [{}, {}, {}, {}], "current_act_index": 1})
        save_ok_2 = json.dumps({"seed": 50002, "players": [{}, {}, {}, {}], "current_act_index": 1})
        for d, name, body in [
            (d1, "snap-50001-a", save_ok_1),
            (d2, "snap-50001-a", save_ok_1),  # duplicate across dirs
            (d2, "snap-50002-b", save_ok_2),
        ]:
            sd = d / name
            sd.mkdir()
            (sd / "current_run_mp.save").write_text(body, encoding="utf-8")

        resolved = p2c.resolve_snapshot_dirs("", [f"{d1},{d2}"])
        check(len(resolved) == 2, f"resolve_snapshot_dirs parses comma-separated dirs (got {len(resolved)})")
        merged = p2c.collect_and_validate_snapshots(resolved, party_size=4)
        check(len(merged) == 2, f"collect_and_validate_snapshots deduplicates across dirs (got {len(merged)})")

        # 1b. FORBIDDEN_SEEDS hard rejection (Clean60 seed 30001)
        d_bad = tmp / "dir_bad"
        sd_bad = d_bad / "snap-30001-leak"
        sd_bad.mkdir(parents=True)
        (sd_bad / "current_run_mp.save").write_text(
            json.dumps({"seed": 30001, "players": [{}, {}, {}, {}], "current_act_index": 1}),
            encoding="utf-8",
        )
        leak_caught = False
        try:
            p2c.collect_and_validate_snapshots([d_bad], party_size=4)
        except ValueError as exc:
            leak_caught = "FORBIDDEN_SEEDS" in str(exc)
        check(leak_caught, "collect_and_validate_snapshots hard-rejects Clean60 seed 30001")

        # 1c. Stale postsim_v1 baseline_cache.jsonl rejection
        old_cache = tmp / "baseline_cache.jsonl"
        old_cache.write_text(
            json.dumps({"schema_ver": "postsim_v1", "snapshot_id": "snap-old", "selected_branches": []}) + "\n",
            encoding="utf-8",
        )
        stale_rejected = False
        try:
            p2c.validate_baseline_cache_schema(old_cache, expected_schema="postsim_v2", expected_cand_dim=47)
        except ValueError:
            stale_rejected = True
        check(stale_rejected, "validate_baseline_cache_schema refuses mixing postsim_v1 cache")

        # 2. train_pairwise_reranker_v13 schema & device resolution
        if p3a is not None:
            check(p3a.SCHEMA_VER == "postsim_v2" and p3a.CAND_DIM == 47, "train_pairwise_reranker_v13 upgraded to postsim_v2 / 47 dims")
            check(len(p3a.CAND_FEATURE_NAMES) == 47, "CAND_FEATURE_NAMES has 47 entries")
            dev_cpu = p3a.resolve_device("cpu")
            check(str(dev_cpu) == "cpu", "resolve_device('cpu') returns cpu")
        else:
            src_v13 = (SCRIPTS_DIR / "train_pairwise_reranker_v13.py").read_text(encoding="utf-8")
            check('SCHEMA_VER = "postsim_v2"' in src_v13 and "CAND_DIM = 47" in src_v13,
                  "train_pairwise_reranker_v13.py source defines SCHEMA_VER='postsim_v2' and CAND_DIM=47")
            check('"--device"' in src_v13 and "def resolve_device(" in src_v13,
                  "train_pairwise_reranker_v13.py supports --device auto|cuda|cpu")
            check(len(p3c.CAND_FEATURE_NAMES) == 47, "CAND_FEATURE_NAMES has 47 entries")

        # 3. End-to-end constrained v2 solver on synthetic 47-dim pairs
        rows = make_synthetic_v2_pairs(n_snaps=15, pairs_per_snap=2, seed=123)
        out_json = tmp / "reranker_v2_test.json"
        payload = p3c.train_and_export(rows=rows, out_json=out_json, l2_reg=0.8, alpha_train=10.0)
        w = np.array(payload["weights"], dtype=np.float64)
        check(payload["schema_ver"] == "postsim_v2" and len(w) == 47, "Constrained v2 exports 47-dim postsim_v2 JSON")
        check(
            w[0] >= -1e-6 and w[4] <= 1e-6 and w[20] <= 1e-6 and w[26] >= -1e-6
            and w[39] >= -1e-6 and w[40] <= 1e-6 and w[41] <= 1e-6
            and w[43] <= 1e-6 and w[44] <= 1e-6 and w[46] >= -1e-6,
            "Constrained v2 obeys all 47-dim monotonic physical sign bounds",
        )
        # Compute Python reference delta score for sample 0 cf_b
        sample_cf = rows[0]["cf_b"]
        mean = np.array(payload["cand_mean"], dtype=np.float64)
        std = np.array(payload["cand_std"], dtype=np.float64)
        raw_py = 0.0
        for i in range(47):
            if std[i] < 1e-4:
                continue
            z = max(-5.0, min(5.0, (sample_cf[i] - mean[i]) / std[i]))
            raw_py += w[i] * z
        delta_py = float(payload["alpha"]) * raw_py
        return payload, sample_cf, delta_py


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class TestB1Runner
{
    public static int Main(string[] args)
    {
        string modDir = args[0];
        string stsDir = args[1];
        string jsonPath = args[2];
        string samplePath = args[3];
        double expectedDelta = double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);

        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(modDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(stsDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        Type t = typeof(TestB1Runner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunAll", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, new object[] { jsonPath, samplePath, expectedDelta });
    }
}

public static class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int RunAll(string jsonPath, string samplePath, double expectedDelta)
    {
        // 1. Schema & HP cap
        Check(PostSimCandidateFeatures5_313.FeatureSchemaVersion == "postsim_v2", "Schema == postsim_v2");
        Check(PostSimCandidateFeatures5_313.CandFeatureDim == 47, "CandFeatureDim == 47");
        Check(PostSimCandidateFeatures5_313.CandFeatureNames.Length == 47, "CandFeatureNames.Length == 47");
        Check(PostSimCandidateFeatures5_313.MaxSafeEnemyHp == 5000, "MaxSafeEnemyHp == 5000");
        Check(PostSimCandidateFeatures5_313.ClampSafeEnemyHp(3275) == 3275, "ClampSafeEnemyHp(3275) == 3275");
        Check(PostSimCandidateFeatures5_313.ClampSafeEnemyHp(999999) == 5000, "ClampSafeEnemyHp(999999) == 5000");

        // 2. Orthogonality of cf[20] vs cf[40] + all 8 new features (39..46)
        float[] cf = new float[47];
        // Pre-existing baseBlock=30, incoming=10, candidate adds 0 Block -> new overblock waste = 0, eff_block_ratio = 0
        PostSimCandidateFeatures5_313.ComputeV2ExtraFeaturesPure(
            30, 0, 10.0, 0.0, false, 0.0, 0, 0, 1, 3, false, false, cf, 39);
        Check(cf[39] == 0f && cf[40] == 0f, "cf[39]=0 & cf[40]=0 when blockGain=0 despite baseBlock=30 > inc=10");

        // Candidate adds 20 Block against 10 unblocked incoming (baseBlock=0):
        // effective_block_ratio = 10/20 = 0.5; newOverblockWaste = 10/40 = 0.25
        // selfVuln=true, netLoss=25 -> cf[41]=0.5; multiHit=0.75; artWasted=3 -> 1.0; enrStr=6 -> 0.5; postEn=2/4 -> 0.5; lethalSaved=1
        PostSimCandidateFeatures5_313.ComputeV2ExtraFeaturesPure(
            0, 20, 10.0, 25.0, true, 0.75, 3, 6, 2, 4, true, false, cf, 39);
        Check(Math.Abs(cf[39] - 0.5f) < 1e-4f, "cf[39] effective_block_ratio == 0.5 (got " + cf[39] + ")");
        Check(Math.Abs(cf[40] - 0.25f) < 1e-4f, "cf[40] overblock_waste_norm == 0.25 (got " + cf[40] + ")");
        Check(Math.Abs(cf[41] - 0.5f) < 1e-4f, "cf[41] self_vulnerable_incoming_risk == 0.5 (got " + cf[41] + ")");
        Check(Math.Abs(cf[42] - 0.75f) < 1e-4f, "cf[42] multi_hit_incoming_ratio == 0.75 (got " + cf[42] + ")");
        Check(Math.Abs(cf[43] - 1.0f) < 1e-4f, "cf[43] artifact_wasted_debuff_cnt == 1.0 (got " + cf[43] + ")");
        Check(Math.Abs(cf[44] - 0.5f) < 1e-4f, "cf[44] enrage_triggered_str_gain == 0.5 (got " + cf[44] + ")");
        Check(Math.Abs(cf[45] - 0.5f) < 1e-4f, "cf[45] unspent_energy_ratio == 0.5 (got " + cf[45] + ")");
        Check(cf[46] == 1.0f, "cf[46] teammate_lethal_saved_flag == 1.0");

        // 3. SimCombatOverlay.Clone() preserves new v2 counters
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimArtifactWastedDebuffCount = 2;
        sim.SimEnrageStrGainedTotal = 9;
        var cloned = sim.Clone();
        Check(cloned.SimArtifactWastedDebuffCount == 2 && cloned.SimEnrageStrGainedTotal == 9,
            "SimCombatOverlay.Clone preserves SimArtifactWastedDebuffCount & SimEnrageStrGainedTotal");

        // 4. PairwiseReranker5_315 inert when env unset
        Environment.SetEnvironmentVariable(PairwiseReranker5_315.EnvWeightsPath, null);
        PairwiseReranker5_315.ResetForTest();
        Check(!PairwiseReranker5_315.IsEnabled() && !PairwiseReranker5_315.IsLoaded,
            "PairwiseReranker5_315 inert when env var unset");

        // 5. Rejects old postsim_v1 JSON
        string badV1 = "{\"schema_ver\":\"postsim_v1\",\"model_type\":\"linear_diff\",\"alpha\":10.0,\"cand_mean\":[0],\"cand_std\":[1],\"weights\":[0]}";
        Check(!PairwiseReranker5_315.LoadFromJsonStringForTest(badV1),
            "PairwiseReranker5_315 rejects postsim_v1 JSON");

        // 6. Loads exported 47-dim postsim_v2 JSON & matches Python score exactly
        string v2Json = File.ReadAllText(jsonPath);
        Check(PairwiseReranker5_315.LoadFromJsonStringForTest(v2Json),
            "PairwiseReranker5_315 loads 47-dim postsim_v2 JSON exported by Python");

        string[] toks = File.ReadAllText(samplePath).Trim().Split(',');
        float[] sampleCf = new float[47];
        for (int i = 0; i < 47; i++) sampleCf[i] = float.Parse(toks[i], System.Globalization.CultureInfo.InvariantCulture);
        double rawCs;
        double deltaCs = PairwiseReranker5_315.ComputeDeltaScore(sampleCf, PairwiseReranker5_315.JsonAlpha, out rawCs);
        Check(Math.Abs(deltaCs - expectedDelta) < 1e-3,
            "C# vs Python ComputeDeltaScore parity (cs=" + deltaCs + " py=" + expectedDelta + ")");

        // 7. Pure overblock guard blocks rank_k overblock flip when top0 deals more damage with 0 net loss
        MethodInfo mGuard = typeof(CombatCrossAttnReranker5_226).GetMethod(
            "ShouldBlockPureOverblockOverride", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(mGuard != null, "ShouldBlockPureOverblockOverride accessible via internal static");
        bool blocked = (bool)mGuard.Invoke(null, new object[] {
            false, 0.0, 0.0, false, false, 24.0, 12.0, 0, 0, 0.0, 0.0, 10, 22
        });
        Check(blocked, "ShouldBlockPureOverblockOverride blocks pure overblock override");

        Console.WriteLine("C# SUMMARY: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests(payload: Dict[str, Any], sample_cf: List[float], expected_delta: float) -> None:
    with tempfile.TemporaryDirectory(prefix="test_b1_cs_") as tmp_str:
        tmp = Path(tmp_str)
        cs_path = tmp / "TestB1Runner.cs"
        exe_path = tmp / "TestB1Runner.exe"
        rc_path = tmp / "TestB1Runner.runtimeconfig.json"
        json_path = tmp / "weights_v2.json"
        sample_path = tmp / "sample_cf.csv"

        cs_path.write_text(CS_RUNNER, encoding="utf-8")
        json_path.write_text(json.dumps(payload), encoding="utf-8")
        sample_path.write_text(",".join(f"{x:.6f}" for x in sample_cf), encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(res.returncode == 0, f"Compile C# B1 test harness (rc={res.returncode})")
        if res.returncode != 0:
            print(res.stdout)
            print(res.stderr)
            return

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        run_res = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(REPO_DLL.parent), str(STS2_DIR), str(json_path), str(sample_path), f"{expected_delta:.8f}"],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(run_res.stdout.strip())
        if run_res.stderr.strip():
            print(run_res.stderr.strip())
        check(run_res.returncode == 0, f"Execute C# B1 unit tests (rc={run_res.returncode})")


def run_guardrails() -> None:
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(h_repo == h_scratch == h_game, f"3x AiTeammate.dll SHA-256 identical ({h_repo[:16]}...)")

    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "main", "--", "mod/*.json"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    check(diff_json.returncode == 0 and diff_json.stdout.strip() == "", "mod/*.json zero diff vs main")

    diff_nnue = subprocess.run(
        ["git", "diff", "--name-only", "main", "--", "src/CombatNnueEvaluator5_193.cs"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    check(diff_nnue.returncode == 0 and diff_nnue.stdout.strip() == "", "CombatNnueEvaluator5_193.cs zero diff")

    diff_ca = subprocess.run(
        ["git", "diff", "main", "--", "src/CombatCrossAttnReranker5_226.cs"],
        cwd=str(REPO), capture_output=True, text=True,
    )
    changed_lines = [ln for ln in diff_ca.stdout.splitlines() if ln.startswith(("+", "-")) and not ln.startswith(("+++", "---"))]
    check(
        len(changed_lines) == 2 and "ComputeNodeNonBlockUtilityValue" in changed_lines[0] and "internal static" in changed_lines[1],
        "CombatCrossAttnReranker5_226.cs ONLY changed ComputeNodeNonBlockUtilityValue to internal static (rs.Act untouched)",
    )


def main() -> int:
    run_guardrails()
    payload, sample_cf, delta_py = test_python_pipeline()
    run_cs_tests(payload, sample_cf, delta_py)
    print(f"\nTOTAL: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
