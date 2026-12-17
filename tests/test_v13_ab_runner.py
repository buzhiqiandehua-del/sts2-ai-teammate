#!/usr/bin/env python3
"""Unit tests for AiTeammate v1.3 paired A/B runner (mocked, no game launch)."""

from __future__ import annotations

import json
import os
import py_compile
import subprocess
import sys
import tempfile
import types
import unittest
from unittest import mock

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import headless_climb_runner as hcr  # noqa: E402
import run_ab_weights_v13 as ab  # noqa: E402


def _make_snapshot(root: str, name: str, chars: list[str], act_index: int = 1) -> str:
    snap_dir = os.path.join(root, name)
    os.makedirs(snap_dir, exist_ok=True)
    save_obj = {
        "current_act_index": act_index,
        "platform_type": "none",
        "rng": {"seed": name, "rngs": {"rewards": {"s0": 11, "s1": 22, "counter": 1}}},
        "players": [
            {"net_id": idx + 1, "character_id": f"CHARACTER.{c}"}
            for idx, c in enumerate(chars)
        ],
    }
    with open(os.path.join(snap_dir, "current_run_mp.save"), "w", encoding="utf-8") as fh:
        json.dump(save_obj, fh)
    return snap_dir


class TestV13AbRunner(unittest.TestCase):
    def test_syntax_compile(self):
        py_compile.compile(os.path.join(SCRIPTS_DIR, "run_ab_weights_v13.py"), doraise=True)
        py_compile.compile(os.path.join(SCRIPTS_DIR, "headless_climb_runner.py"), doraise=True)

    def test_deterministic_lineup_resolution(self):
        # Same (seed, party_size) always yields identical 4P distinct characters
        lu1 = ab.resolve_lineup(1001, 4, lineup_mode="seed_deterministic")
        lu2 = ab.resolve_lineup(1001, 4, lineup_mode="seed_deterministic")
        self.assertEqual(lu1, lu2)
        self.assertEqual(len(lu1), 4)
        self.assertEqual(len(set(lu1)), 4)
        for c in lu1:
            self.assertIn(c, ab.OFFICIAL_CHARACTERS)

        # Partial pin preserves pinned slots and fills remaining deterministically without duplicates
        partial = ab.resolve_lineup(2025, 4, lineup_mode="seed_deterministic", explicit_lineup="DEFECT,RANDOM,SILENT,RANDOM")
        self.assertEqual(partial[0], "DEFECT")
        self.assertEqual(partial[2], "SILENT")
        self.assertEqual(len(set(partial)), 4)

        # Fixed mode requires exact non-RANDOM lineup
        fixed = ab.resolve_lineup(999, 4, lineup_mode="fixed", explicit_lineup="IRONCLAD,SILENT,DEFECT,NECROBINDER")
        self.assertEqual(fixed, ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])
        with self.assertRaises(ValueError):
            ab.resolve_lineup(999, 4, lineup_mode="fixed", explicit_lineup="IRONCLAD,RANDOM,DEFECT,NECROBINDER")

    def test_snapshot_pairing_alignment_and_order(self):
        with tempfile.TemporaryDirectory() as tmp:
            for i in range(1, 7):
                _make_snapshot(tmp, f"snap-{i:03d}", ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])

            _, sorted_snaps = ab.select_curriculum_snapshots(tmp, party_size=4, limit=4, order="sorted", seed_base=500)
            self.assertEqual([os.path.basename(p) for p in sorted_snaps], ["snap-001", "snap-002", "snap-003", "snap-004"])

            _, shuf_a = ab.select_curriculum_snapshots(tmp, party_size=4, limit=4, order="seeded_shuffle", seed_base=777)
            _, shuf_b = ab.select_curriculum_snapshots(tmp, party_size=4, limit=4, order="seeded_shuffle", seed_base=777)
            self.assertEqual(shuf_a, shuf_b)
            self.assertEqual(len(shuf_a), 4)

            args = types.SimpleNamespace(
                act2_curriculum=True,
                party_size=4,
                seed_base=777,
                lineup_mode="seed_deterministic",
                lineup=None,
                p1="RANDOM", p2="RANDOM", p3="RANDOM", p4="RANDOM",
            )
            tasks = ab.build_paired_tasks(args, [777, 778, 779, 780], snapshots=shuf_a)
            self.assertEqual(len(tasks), 4)
            self.assertEqual(tasks[0]["lineup"], ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])
            self.assertEqual(tasks[0]["seed"], 777)

    def test_paired_bootstrap_ci_and_gate(self):
        # Deterministic Bootstrap CI
        ci1 = ab.bootstrap_ci_mean([-4.0, -2.0, -6.0, -3.0, -5.0], n_boot=2000, seed=ab.DEFAULT_BOOTSTRAP_SEED)
        ci2 = ab.bootstrap_ci_mean([-4.0, -2.0, -6.0, -3.0, -5.0], n_boot=2000, seed=ab.DEFAULT_BOOTSTRAP_SEED)
        self.assertEqual(ci1, ci2)
        self.assertLess(ci1[0], -2.0)
        self.assertLess(ci1[1], 0.0)

        # Paired records: 6 pairs (4 both_win where B saves HP & turns, 1 B_only_win, 1 both_lose)
        recs_a = [
            {"pair_idx": 0, "snapshot_id": "s0", "seed": 100, "result": "win", "avg_hp_loss": 20.0, "turns": 5},
            {"pair_idx": 1, "snapshot_id": "s1", "seed": 101, "result": "win", "avg_hp_loss": 18.0, "turns": 4},
            {"pair_idx": 2, "snapshot_id": "s2", "seed": 102, "result": "win", "avg_hp_loss": 22.0, "turns": 6},
            {"pair_idx": 3, "snapshot_id": "s3", "seed": 103, "result": "win", "avg_hp_loss": 16.0, "turns": 4},
            {"pair_idx": 4, "snapshot_id": "s4", "seed": 104, "result": "win", "avg_hp_loss": 14.0, "turns": 4},
            {"pair_idx": 5, "snapshot_id": "s5", "seed": 105, "result": "lose", "avg_hp_loss": 80.0, "turns": 7},
        ]
        recs_b = [
            {"pair_idx": 0, "snapshot_id": "s0", "seed": 100, "result": "win", "avg_hp_loss": 12.0, "turns": 4},
            {"pair_idx": 1, "snapshot_id": "s1", "seed": 101, "result": "win", "avg_hp_loss": 14.0, "turns": 4},
            {"pair_idx": 2, "snapshot_id": "s2", "seed": 102, "result": "win", "avg_hp_loss": 15.0, "turns": 5},
            {"pair_idx": 3, "snapshot_id": "s3", "seed": 103, "result": "win", "avg_hp_loss": 11.0, "turns": 3},
            {"pair_idx": 4, "snapshot_id": "s4", "seed": 104, "result": "win", "avg_hp_loss": 10.0, "turns": 3},
            {"pair_idx": 5, "snapshot_id": "s5", "seed": 105, "result": "win", "avg_hp_loss": 35.0, "turns": 6},
        ]
        d_a = {"flip_rate": 0.0, "decision_avg_ms": 12.0}
        d_b = {"flip_rate": 15.0, "decision_avg_ms": 13.0}
        ps = ab.compute_paired_stats(recs_a, recs_b, d_a=d_a, d_b=d_b)
        self.assertEqual(ps["contingency"], {"both_win": 5, "B_only_win": 1, "A_only_win": 0, "both_lose": 0})
        self.assertAlmostEqual(ps["win_rate_delta"], 100.0 / 6.0, places=3)
        self.assertLess(ps["paired_hp_loss_delta"]["both_win"]["ci95_high"], 0.0)
        self.assertLess(ps["paired_turns_delta"]["both_win"]["mean"], 0.0)

        m_a = {"runs": 6, "stalls": 0, "act2_rate": 100.0, "records": recs_a}
        m_b = {"runs": 6, "stalls": 0, "act2_rate": 100.0, "records": recs_b}
        verdict, passed, _ = ab.evaluate_release_gate(m_a, d_a, m_b, d_b, paired_stats=ps, gate_mode="curriculum")
        self.assertTrue(passed, verdict)
        self.assertTrue(verdict.startswith("PASS"))

        # Stall in Arm B forces FAIL
        m_b_stall = dict(m_b, stalls=1)
        verdict_fail, passed_fail, _ = ab.evaluate_release_gate(m_a, d_a, m_b_stall, d_b, paired_stats=ps, gate_mode="curriculum")
        self.assertFalse(passed_fail)
        self.assertTrue(verdict_fail.startswith("FAIL"))

    def test_max_wall_sec_none_compat(self):
        self.assertEqual(ab.resolve_max_wall_sec(4, runs=1, workers=1, explicit_max_wall_sec=None), 1200.0)
        self.assertEqual(ab.resolve_max_wall_sec(2, runs=1, workers=1, explicit_max_wall_sec=None), 900.0)

        clock = hcr.RunClock(None, 120.0)
        self.assertGreater(clock.max_wall_sec, 0.0)

        args = types.SimpleNamespace(
            party_size=4, workers=2, timescale=10.0, max_wall_sec=None,
            lineup_mode="seed_deterministic", lineup=None,
            p1="RANDOM", p2="RANDOM", p3="RANDOM", p4="RANDOM",
            act2_curriculum=False, gate_mode="climb", max_battles=0,
            max_floors=0, stall_timeout=90.0, sts2_root=None, seed_base=1000,
        )
        cmds = ab.describe_arm_commands("Arm A", ab.build_arm_env(None, None), [1000, 1001], True, args)
        self.assertTrue(len(cmds) >= 1)
        self.assertIn("--max-wall-sec", cmds[0])

    def test_cli_build_env_and_mocked_arm_execution(self):
        with tempfile.TemporaryDirectory() as tmp:
            snap_dir = os.path.join(tmp, "snaps")
            _make_snapshot(snap_dir, "snap-001", ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])
            _make_snapshot(snap_dir, "snap-002", ["REGENT", "FOOL", "IRONCLAD", "SILENT"])
            report_json = os.path.join(tmp, "report.json")

            captured_arm_args = []

            def fake_run_batch(arm_args):
                captured_arm_args.append(arm_args)
                os.makedirs(os.path.dirname(arm_args.summary_path), exist_ok=True)
                with open(arm_args.summary_path, "w", encoding="utf-8") as fh:
                    for t in arm_args.snapshot_tasks:
                        rec = {
                            "ts": "2026-12-15T00:00:00Z",
                            "run_idx": t["pair_idx"] + 1,
                            "party_size": 4,
                            "p1_char": t["lineup"][0],
                            "p2_char": t["lineup"][1],
                            "p3_char": t["lineup"][2],
                            "p4_char": t["lineup"][3],
                            "result": "win",
                            "act": 1,
                            "floor": 18,
                            "battles": 1,
                            "turns": 4,
                            "avg_hp_loss": 10.0,
                            "duration_sec": 12.0,
                            "wall_sec": 12.5,
                            "reason": "max_battles_reached",
                            "snapshot_id": t["snapshot_id"],
                            "seed": t["seed"],
                            "pair_idx": t["pair_idx"],
                            "lineup": t["lineup"],
                        }
                        fh.write(json.dumps(rec) + "\n")
                return 0

            with mock.patch.object(hcr, "run_batch", side_effect=fake_run_batch):
                rc = ab.main([
                    "--act2-curriculum",
                    "--snapshot-dir", snap_dir,
                    "--snapshot-limit", "2",
                    "--party-size", "4",
                    "--workers", "4",
                    "--seed-base", "3000",
                    "--report-json", report_json,
                ])
            self.assertEqual(rc, 0)
            self.assertEqual(len(captured_arm_args), 2)
            self.assertEqual(captured_arm_args[0].snapshot_tasks, captured_arm_args[1].snapshot_tasks)
            self.assertEqual(captured_arm_args[0].max_battles, 1)
            self.assertTrue(os.path.isfile(report_json))

            with open(report_json, "r", encoding="utf-8") as fh:
                rep = json.load(fh)
            self.assertTrue(rep["gate"]["passed"])
            self.assertTrue(rep["gate"]["verdict"].startswith("PASS"))
            self.assertEqual(rep["paired"]["contingency"]["both_win"], 2)

            # Check headless_climb_runner.build_env P1..P4 + max_battles + pinned_snapshot_dir
            env_args = hcr.parse_args([
                "--runs", "1", "--party-size", "4",
                "--p1", "IRONCLAD", "--p2", "SILENT", "--p3", "DEFECT", "--p4", "NECROBINDER",
                "--max-battles", "1",
            ])
            env_args.pinned_snapshot_dir = os.path.join(snap_dir, "snap-001")
            env_args.snapshot_salt = 3000
            env = hcr.build_env(env_args, 1, os.path.join(tmp, "out.jsonl"))
            self.assertEqual(env["AITEAMMATE_P1_CHAR"], "IRONCLAD")
            self.assertEqual(env["AITEAMMATE_P2_CHAR"], "SILENT")
            self.assertEqual(env["AITEAMMATE_P3_CHAR"], "DEFECT")
            self.assertEqual(env["AITEAMMATE_P4_CHAR"], "NECROBINDER")
            self.assertEqual(env["AITEAMMATE_MAX_BATTLES"], "1")
            self.assertEqual(env["AITEAMMATE_PINNED_SNAPSHOT_DIR"], os.path.join(snap_dir, "snap-001"))
            self.assertEqual(env["AITEAMMATE_SNAPSHOT_ID"], "snap-001")
            self.assertEqual(env["AITEAMMATE_SNAPSHOT_SEED"], "3000")

    def test_contamination_flagging(self):
        recs_a = [
            {"pair_idx": 0, "snapshot_id": "s0", "seed": 10, "result": "win", "avg_hp_loss": 10.0, "turns": 3, "duration_sec": 10.0, "wall_sec": 11.0},
            {"pair_idx": 1, "snapshot_id": "s1", "seed": 11, "result": "stall", "avg_hp_loss": 0.0, "turns": 0, "duration_sec": 900.0, "wall_sec": 905.0, "reason": "launcher_wall_clock"},
        ]
        recs_b = [
            {"pair_idx": 0, "snapshot_id": "s0", "seed": 10, "result": "win", "avg_hp_loss": 10.0, "turns": 3, "duration_sec": 10.0, "wall_sec": 11.0},
            {"pair_idx": 1, "snapshot_id": "s1", "seed": 11, "result": "win", "avg_hp_loss": 12.0, "turns": 4, "duration_sec": 12.0, "wall_sec": 12.5},
        ]
        ann_a = [ab._annotate_contamination(r, 900.0) for r in recs_a]
        ann_b = [ab._annotate_contamination(r, 900.0) for r in recs_b]
        self.assertFalse(ann_a[0]["contaminated"])
        self.assertTrue(ann_a[1]["contaminated"])
        ps = ab.compute_paired_stats(ann_a, ann_b)
        self.assertEqual(ps["n_paired_total"], 2)
        self.assertEqual(ps["n_paired_clean"], 1)
        self.assertEqual(len(ps["contaminated_pairs"]), 1)

    def test_csharp_headless_extensions(self):
        sts2_dir = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
        csc = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
        dotnet = r"C:\Program Files\dotnet\dotnet.exe"
        repo_dll = os.path.join(REPO_ROOT, "mod", "AiTeammate.dll")
        scratch_bin = os.path.join(REPO_ROOT, "scratch", "bin")
        if not (os.path.isfile(csc) and os.path.isfile(dotnet) and os.path.isfile(repo_dll) and os.path.isdir(sts2_dir)):
            self.skipTest("C# build/runtime tools not available")

        cs_code = r"""
using System;
using System.IO;
using AiTeammate;

public static class TestV13CSharpRunner
{
    public static int Main(string[] args)
    {
        string tmp = args[0];
        string sts2Dir = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs ra)
        {
            try
            {
                string name = new System.Reflection.AssemblyName(ra.Name).Name + ".dll";
                string cand = Path.Combine(sts2Dir, name);
                if (File.Exists(cand)) return System.Reflection.Assembly.LoadFrom(cand);
            }
            catch { }
            return null;
        };
        return RunTests(tmp);
    }

    private static int RunTests(string tmp)
    {
        string summaryPath = Path.Combine(tmp, "cs_summary.jsonl");
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_MAX_RUNS", "2");
        Environment.SetEnvironmentVariable("AITEAMMATE_MAX_BATTLES", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_SUMMARY_PATH", summaryPath);
        Environment.SetEnvironmentVariable("AITEAMMATE_SNAPSHOT_ID", "snap-cs-test");
        Environment.SetEnvironmentVariable("AITEAMMATE_SEED_BASE", "4242");

        HeadlessClimbRuntime.ResetForTests();
        HeadlessClimbRuntime.OnRunEntered("IRONCLAD", "SILENT");
        HeadlessClimbRuntime.OnFloorProgress(1, 18);
        HeadlessClimbRuntime.OnCombatStarted(120);
        HeadlessClimbRuntime.OnCombatEnded(108, 4, true);

        if (HeadlessClimbRuntime.IsRunActive) throw new Exception("Expected run to finish on battle 1 win");
        if (HeadlessClimbRuntime.CompletedRuns != 1) throw new Exception("Expected CompletedRuns==1");

        // Second run: combatWon=false should NOT finish as win on OnCombatEnded
        HeadlessClimbRuntime.OnRunEntered("DEFECT", "NECROBINDER");
        HeadlessClimbRuntime.OnFloorProgress(1, 18);
        HeadlessClimbRuntime.OnCombatStarted(100);
        HeadlessClimbRuntime.OnCombatEnded(0, 5, false);
        if (!HeadlessClimbRuntime.IsRunActive) throw new Exception("Expected run still active until GameOver settles lose");
        HeadlessClimbRuntime.OnRunFinished(HeadlessClimbRuntime.ResultLose, "defeat", 1, 18);

        string[] lines = File.ReadAllLines(summaryPath);
        if (lines.Length != 2) throw new Exception("Expected 2 summary lines, got " + lines.Length);
        if (!lines[0].Contains("\"result\":\"win\"") || !lines[0].Contains("\"turns\":4") || !lines[0].Contains("\"snapshot_id\":\"snap-cs-test\""))
            throw new Exception("Unexpected line 0: " + lines[0]);
        if (!lines[1].Contains("\"result\":\"lose\"") || !lines[1].Contains("\"turns\":5"))
            throw new Exception("Unexpected line 1: " + lines[1]);

        // Test pinned snapshot + deterministic RNG perturbation
        string snapRoot = Path.Combine(tmp, "snaps");
        string snap1 = Path.Combine(snapRoot, "snap-001");
        string snap2 = Path.Combine(snapRoot, "snap-002");
        Directory.CreateDirectory(snap1);
        Directory.CreateDirectory(snap2);
        string rawSave = "{\"current_act_index\":1,\"rng\":{\"seed\":\"S1\",\"rngs\":{\"rewards\":{\"s0\":111,\"s1\":222,\"counter\":3}}},\"players\":[{\"net_id\":1,\"character_id\":\"CHARACTER.IRONCLAD\"},{\"net_id\":2,\"character_id\":\"CHARACTER.SILENT\"}]}";
        File.WriteAllText(Path.Combine(snap1, "current_run_mp.save"), rawSave);
        File.WriteAllText(Path.Combine(snap2, "current_run_mp.save"), rawSave);

        string savesA = Path.Combine(tmp, "savesA");
        string savesB = Path.Combine(tmp, "savesB");
        Environment.SetEnvironmentVariable("AITEAMMATE_PINNED_SNAPSHOT_DIR", snap2);
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", null);
        string injA, injB;
        if (!Act2Snapshot5_200.InjectNextCurriculumSnapshot(snapRoot, savesA, out injA))
            throw new Exception("Inject A failed");
        if (!Act2Snapshot5_200.InjectNextCurriculumSnapshot(snapRoot, savesB, out injB))
            throw new Exception("Inject B failed");
        if (!string.Equals(injA, snap2, StringComparison.OrdinalIgnoreCase) || !string.Equals(injB, snap2, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Expected pinned snap2");
        string saveA = File.ReadAllText(Path.Combine(savesA, "current_run_mp.save"));
        string saveB = File.ReadAllText(Path.Combine(savesB, "current_run_mp.save"));
        if (!string.Equals(saveA, saveB, StringComparison.Ordinal))
            throw new Exception("Expected deterministic identical RNG perturbation across arms");
        if (string.Equals(saveA, rawSave, StringComparison.Ordinal))
            throw new Exception("Expected RNG perturbation to modify save");

        Environment.SetEnvironmentVariable("AITEAMMATE_PINNED_SNAPSHOT_DIR", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_ACT2_CURRICULUM", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_MAX_BATTLES", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_SNAPSHOT_ID", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_SEED_BASE", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", null);

        // 1. CrossAttn alpha multiplier parsing, clamping [0, 10], and default 1.0 equivalence
        CombatCrossAttnReranker5_226.UnloadForTest();
        CombatCrossAttnReranker5_226.InitZeroHeadForTest(45.0);
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA", null);
        if (CombatCrossAttnReranker5_226.GetAlphaMult() != 1.0) throw new Exception("Expected CA mult default 1.0");
        if (CombatCrossAttnReranker5_226.GetEffectiveAlpha() != 45.0) throw new Exception("Expected CA effective alpha == 45.0 when unset");
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", "2.5");
        if (Math.Abs(CombatCrossAttnReranker5_226.GetAlphaMult() - 2.5) > 1e-9) throw new Exception("Expected CA mult 2.5");
        if (Math.Abs(CombatCrossAttnReranker5_226.GetEffectiveAlpha() - 112.5) > 1e-9) throw new Exception("Expected CA effective alpha 112.5");
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", "-3.0");
        if (CombatCrossAttnReranker5_226.GetAlphaMult() != 0.0) throw new Exception("Expected CA mult clamped to 0.0");
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", "999.0");
        if (CombatCrossAttnReranker5_226.GetAlphaMult() != 10.0) throw new Exception("Expected CA mult clamped to 10.0");
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", "not_a_num");
        if (CombatCrossAttnReranker5_226.GetAlphaMult() != 1.0) throw new Exception("Expected CA mult garbage fallback 1.0");
        Environment.SetEnvironmentVariable("AITEAMMATE_CA_ALPHA_MULT", null);
        CombatCrossAttnReranker5_226.UnloadForTest();

        // 2. NNUE residual multiplier parsing, clamping [0, 5], and TerminalResidual scaling
        CombatNnueEvaluator5_193.ResetOverrideLogForTest();
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", null);
        if (CombatNnueEvaluator5_193.GetResidualMult() != 1.0) throw new Exception("Expected NNUE mult default 1.0");
        if (CombatNnueEvaluator5_193.ParseResidualMult("-2.0") != 0.0) throw new Exception("Expected NNUE mult clamped to 0.0");
        if (CombatNnueEvaluator5_193.ParseResidualMult("42.0") != 5.0) throw new Exception("Expected NNUE mult clamped to 5.0");
        if (CombatNnueEvaluator5_193.ParseResidualMult("NaN") != 1.0) throw new Exception("Expected NNUE mult NaN fallback 1.0");
        if (Math.Abs(CombatNnueEvaluator5_193.ParseResidualMult("2.0") - 2.0) > 1e-9) throw new Exception("Expected NNUE mult 2.0");

        string nnueTmpPath = Path.Combine(tmp, "test_nnue_v2.json");
        string zeroMean = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 56)) + "]";
        string oneStd = "[" + string.Join(",", System.Linq.Enumerable.Repeat("1", 56)) + "]";
        string zeroW1 = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 56 * 64)) + "]";
        string zeroB1 = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 64)) + "]";
        string zeroW2 = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 64 * 32)) + "]";
        string zeroB2 = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 32)) + "]";
        string zeroW3 = "[" + string.Join(",", System.Linq.Enumerable.Repeat("0", 32)) + "]";
        string nnueJson = "{\"nnue_version\":2,\"alpha\":15.0,\"scale\":1.0,\"mean\":" + zeroMean
            + ",\"std\":" + oneStd + ",\"w1\":" + zeroW1 + ",\"b1\":" + zeroB1
            + ",\"w2\":" + zeroW2 + ",\"b2\":" + zeroB2 + ",\"w3\":" + zeroW3 + ",\"b3\":[2.0]}";
        File.WriteAllText(nnueTmpPath, nnueJson);
        if (!CombatNnueEvaluator5_193.LoadFromPath(nnueTmpPath, true)) throw new Exception("Failed to load test NNUE json");
        double resDefault = CombatNnueEvaluator5_193.TerminalResidual(null, null, null, 3, 0.0, 0.0, false, false, 0.0);
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", "1.0");
        double resOne = CombatNnueEvaluator5_193.TerminalResidual(null, null, null, 3, 0.0, 0.0, false, false, 0.0);
        if (resDefault != resOne || resDefault <= 10.0) throw new Exception("Expected NNUE 1.0 equivalence and >10 residual, got " + resDefault + " vs " + resOne);
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", "2.0");
        double resTwo = CombatNnueEvaluator5_193.TerminalResidual(null, null, null, 3, 0.0, 0.0, false, false, 0.0);
        if (Math.Abs(resTwo - (resDefault * 2.0)) > 1e-6) throw new Exception("Expected NNUE 2.0x scaling beyond MaxResidual, got " + resTwo);
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", "0.0");
        double resZero = CombatNnueEvaluator5_193.TerminalResidual(null, null, null, 3, 0.0, 0.0, false, false, 0.0);
        if (resZero != 0.0) throw new Exception("Expected NNUE 0.0x == 0.0, got " + resZero);
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", null);

        // 3. Headless strict sequential slot order P1 -> P2 -> P3 -> P4 (independent of list order)
        var slots = new System.Collections.Generic.List<LocalSquadManager5_209.BotTurnSnapshot>
        {
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 1UL, IsAlive = true, IsReadyToEndTurn = false },
            new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = true, IsReadyToEndTurn = false },
        };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 1UL) throw new Exception("Expected P1 first");
        slots[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 1UL, IsAlive = true, IsReadyToEndTurn = true };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 2UL) throw new Exception("Expected P2 after P1 ready");
        slots[1] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 2UL, IsAlive = true, IsReadyToEndTurn = true };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 3UL) throw new Exception("Expected P3 after P2 ready");
        slots[3] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 3UL, IsAlive = false, IsReadyToEndTurn = false };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 4UL) throw new Exception("Expected P4 when P3 dead");
        // UndoEndTurn by P1 brings P1 back ahead of P4 deterministically
        slots[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 1UL, IsAlive = true, IsReadyToEndTurn = false };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 1UL) throw new Exception("Expected P1 re-selected after undo");
        slots[2] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 1UL, IsAlive = true, IsReadyToEndTurn = true };
        slots[0] = new LocalSquadManager5_209.BotTurnSnapshot { NetId = 4UL, IsAlive = true, IsReadyToEndTurn = true };
        if (LocalSquadManager5_209.PickNextHeadlessSlot(slots) != 0UL) throw new Exception("Expected 0 when all slots ready/dead");

        // 4. P1EmergencyPotionRescue bypasses 600ms wall-clock debounce only in headless mode
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
        HeadlessClimbRuntime.ResetForTests();
        P1EmergencyPotionRescue.ResetAll();
        P1EmergencyPotionRescue.MarkRescueUndoExecuted(1, 1, 2UL, 100L);
        if (!P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 1, 2UL, 101L))
            throw new Exception("Expected headless rescue potion to bypass 600ms wall debounce");
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "0");
        HeadlessClimbRuntime.ResetForTests();
        P1EmergencyPotionRescue.ResetAll();
        P1EmergencyPotionRescue.MarkRescueUndoExecuted(1, 1, 2UL, 100L);
        if (P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 1, 2UL, 101L))
            throw new Exception("Expected non-headless rescue potion to preserve 600ms wall debounce");
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", null);
        HeadlessClimbRuntime.ResetForTests();

        // 5. Headless 4P slot tag isolation (P2/P3/P4 isolated only in headless mode)
        if (NativeTacticalRlEngine.ResolveBotActorTag(false, 2UL) != "P2" ||
            NativeTacticalRlEngine.ResolveBotActorTag(false, 3UL) != "P2" ||
            NativeTacticalRlEngine.ResolveBotActorTag(false, 4UL) != "P2")
            throw new Exception("Expected non-headless bot tags to remain P2");
        if (NativeTacticalRlEngine.ResolveBotActorTag(true, 1UL) != "P1" ||
            NativeTacticalRlEngine.ResolveBotActorTag(true, 2UL) != "P2" ||
            NativeTacticalRlEngine.ResolveBotActorTag(true, 3UL) != "P3" ||
            NativeTacticalRlEngine.ResolveBotActorTag(true, 4UL) != "P4")
            throw new Exception("Expected headless tags to isolate P1/P2/P3/P4");
        NativeTacticalRlEngine.ResetExecutedStepsForTurn();
        NativeTacticalRlEngine.MarkStepExecuted("P2");
        NativeTacticalRlEngine.MarkStepExecuted("P2");
        NativeTacticalRlEngine.MarkStepExecuted("P3");
        if (NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer["P2"] != 2 ||
            NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer["P3"] != 1)
            throw new Exception("Expected P2 and P3 executed steps to stay isolated");
        NativeTacticalRlEngine.ClearPlanCachesForSlotSwitch("P2");
        if (NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer["P2"] != 2)
            throw new Exception("ClearPlanCachesForSlotSwitch must preserve per-slot step counts within same round");
        NativeTacticalRlEngine.ResetExecutedStepsForTurn();

        // 6. Combat ActionDelay bypass and ActionExecutor.IsRunning slot gate
        if (!LocalDuoHost.ShouldBypassCombatActionDelay(true, true, false))
            throw new Exception("Expected bypass during active headless combat");
        if (LocalDuoHost.ShouldBypassCombatActionDelay(false, true, false) ||
            LocalDuoHost.ShouldBypassCombatActionDelay(true, false, false) ||
            LocalDuoHost.ShouldBypassCombatActionDelay(true, true, true))
            throw new Exception("Expected no ActionDelay bypass outside active headless combat");
        if (!LocalDuoHost.CanAdvanceHeadlessCombatSlot(true, true, false, 0))
            throw new Exception("Expected slot advance when queue empty, executor idle, no overlay");
        if (LocalDuoHost.CanAdvanceHeadlessCombatSlot(true, true, true, 0))
            throw new Exception("Expected executorIsRunning=true to block slot advance even when queueIsEmpty=true");
        if (LocalDuoHost.CanAdvanceHeadlessCombatSlot(true, false, false, 0) ||
            LocalDuoHost.CanAdvanceHeadlessCombatSlot(true, true, false, 1) ||
            LocalDuoHost.CanAdvanceHeadlessCombatSlot(false, true, false, 0))
            throw new Exception("Expected queue/overlay/phase guards to block slot advance");

        // 7. PendingChoice validation: non-headless uses wall-clock TTL; headless uses (combatGen, round)
        if (LocalDuoHost.IsHeadlessPendingChoiceValid(false, 2000L, 100L, 1500, 1, 1, true, 1, 1))
            throw new Exception("Expected non-headless choice to expire on wall clock");
        if (!LocalDuoHost.IsHeadlessPendingChoiceValid(true, 999999L, 100L, 1500, 3, 2, true, 3, 2))
            throw new Exception("Expected headless choice to ignore wall-clock elapsed time");
        if (LocalDuoHost.IsHeadlessPendingChoiceValid(true, 200L, 100L, 1500, 3, 2, true, 4, 2) ||
            LocalDuoHost.IsHeadlessPendingChoiceValid(true, 200L, 100L, 1500, 3, 2, true, 3, 3) ||
            LocalDuoHost.IsHeadlessPendingChoiceValid(true, 200L, 100L, 1500, 3, 2, true, 3, -1))
            throw new Exception("Expected headless combat choice to invalidate across combatGen/round/out-of-combat");
        if (!LocalDuoHost.IsHeadlessPendingChoiceValid(true, 999999L, 100L, 15000, 3, -1, false, 3, -1))
            throw new Exception("Expected headless non-combat choice to stay valid within same combatGen");

        // 8. Deterministic headless end-turn backoff frame counter
        LocalDuoHost.ResetAllP2EndTurnBackoffForNewRound();
        if (LocalDuoHost.TryConsumeHeadlessEndTurnBackoffFrame(2UL))
            throw new Exception("Expected clean initial backoff state");

        Console.WriteLine("CSHARP_V13_AB_PASS");
        return 0;
    }
}
"""
        os.makedirs(scratch_bin, exist_ok=True)
        cs_path = os.path.join(scratch_bin, "TestV13CSharpRunner.cs")
        exe_path = os.path.join(scratch_bin, "TestV13CSharpRunner.exe")
        rc_path = os.path.join(scratch_bin, "TestV13CSharpRunner.runtimeconfig.json")
        try:
            with open(cs_path, "w", encoding="utf-8") as fh:
                fh.write(cs_code)
            refs = [
                "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
                "System.Collections.dll", "System.Linq.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
                "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
            ]
            cmd = [
                csc, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
                "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
                f"/out:{exe_path}", f"/r:{repo_dll}",
            ]
            for r in refs:
                rp = os.path.join(sts2_dir, r)
                if os.path.isfile(rp):
                    cmd.append(f"/r:{rp}")
            cmd.append(cs_path)
            comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
            self.assertEqual(comp.returncode, 0, f"csc failed: {comp.stdout}\n{comp.stderr}")

            with open(rc_path, "w", encoding="utf-8") as fh:
                json.dump({
                    "runtimeOptions": {
                        "tfm": "net10.0",
                        "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                        "additionalProbingPaths": [sts2_dir, os.path.join(REPO_ROOT, "mod")],
                    }
                }, fh)

            with tempfile.TemporaryDirectory() as run_tmp:
                run = subprocess.run([dotnet, exe_path, run_tmp, sts2_dir], capture_output=True, text=True, encoding="utf-8", errors="replace")
                self.assertEqual(run.returncode, 0, f"dotnet runner failed: {run.stdout}\n{run.stderr}")
                self.assertIn("CSHARP_V13_AB_PASS", run.stdout)
        finally:
            for p in (cs_path, exe_path, rc_path):
                try:
                    if os.path.isfile(p):
                        os.remove(p)
                except OSError:
                    pass


    def test_multiplier_env_passthrough_and_report_config(self):
        env_default = ab.build_arm_env(None, None)
        self.assertIsNone(env_default["AITEAMMATE_CA_ALPHA_MULT"])
        self.assertIsNone(env_default["AITEAMMATE_NNUE_RESIDUAL_MULT"])

        env_scaled = ab.build_arm_env(None, None, ca_alpha_mult=2.5, nnue_mult=2.0)
        self.assertEqual(env_scaled["AITEAMMATE_CA_ALPHA_MULT"], "2.5")
        self.assertEqual(env_scaled["AITEAMMATE_NNUE_RESIDUAL_MULT"], "2")

        prev = ab.apply_env_overrides(env_scaled)
        try:
            self.assertEqual(os.environ.get("AITEAMMATE_CA_ALPHA_MULT"), "2.5")
            self.assertEqual(os.environ.get("AITEAMMATE_NNUE_RESIDUAL_MULT"), "2")
            prev_default = ab.apply_env_overrides(env_default)
            self.assertNotIn("AITEAMMATE_CA_ALPHA_MULT", os.environ)
            self.assertNotIn("AITEAMMATE_NNUE_RESIDUAL_MULT", os.environ)
            ab.restore_env(prev_default)
        finally:
            ab.restore_env(prev)

        with tempfile.TemporaryDirectory() as tmp:
            snap_dir = os.path.join(tmp, "snaps")
            _make_snapshot(snap_dir, "snap-001", ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])
            report_json = os.path.join(tmp, "report_mult.json")
            seen_envs = []

            def fake_run_batch(arm_args):
                seen_envs.append((
                    os.environ.get("AITEAMMATE_CA_ALPHA_MULT"),
                    os.environ.get("AITEAMMATE_NNUE_RESIDUAL_MULT"),
                ))
                os.makedirs(os.path.dirname(arm_args.summary_path), exist_ok=True)
                with open(arm_args.summary_path, "w", encoding="utf-8") as fh:
                    t = arm_args.snapshot_tasks[0]
                    fh.write(json.dumps({
                        "ts": "2026-12-16T00:00:00Z", "run_idx": 1, "party_size": 4,
                        "result": "win", "act": 1, "floor": 18, "battles": 1, "turns": 4,
                        "avg_hp_loss": 8.0, "duration_sec": 5.0, "wall_sec": 5.5,
                        "snapshot_id": t["snapshot_id"], "seed": t["seed"], "pair_idx": 0,
                    }) + "\n")
                return 0

            with mock.patch.object(hcr, "run_batch", side_effect=fake_run_batch):
                rc = ab.main([
                    "--act2-curriculum", "--snapshot-dir", snap_dir, "--snapshot-limit", "1",
                    "--party-size", "4", "--workers", "1",
                    "--baseline-ca-alpha-mult", "1.0", "--baseline-nnue-mult", "0.5",
                    "--cand-ca-alpha-mult", "2.5", "--cand-nnue-mult", "2.0",
                    "--report-json", report_json,
                ])
            self.assertEqual(rc, 0)
            self.assertEqual(seen_envs, [(None, "0.5"), ("2.5", "2")])
            with open(report_json, "r", encoding="utf-8") as fh:
                rep = json.load(fh)
            cfg = rep["config"]
            self.assertEqual(cfg["baseline_ca_alpha_mult"], 1.0)
            self.assertEqual(cfg["baseline_nnue_mult"], 0.5)
            self.assertEqual(cfg["cand_ca_alpha_mult"], 2.5)
            self.assertEqual(cfg["cand_nnue_mult"], 2.0)

    def test_keep_logs_dir_preserves_arm_logs_and_static_headless_gates(self):
        with tempfile.TemporaryDirectory() as tmp:
            snap_dir = os.path.join(tmp, "snaps")
            _make_snapshot(snap_dir, "snap-001", ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"])
            keep_dir = os.path.join(tmp, "kept_logs")
            report_json = os.path.join(tmp, "report_keep.json")

            def fake_run_batch(arm_args):
                arm_dir = os.path.dirname(arm_args.summary_path)
                os.makedirs(arm_dir, exist_ok=True)
                with open(os.path.join(arm_dir, "headless_batch_w0_attempt0.log"), "w", encoding="utf-8") as lfh:
                    lfh.write("[AiTeammate][CombatCrossAttn][Stats] calls=100 changed=2\n")
                with open(arm_args.summary_path, "w", encoding="utf-8") as fh:
                    t = arm_args.snapshot_tasks[0]
                    fh.write(json.dumps({
                        "ts": "2026-12-16T00:00:00Z", "run_idx": 1, "party_size": 4,
                        "result": "win", "act": 1, "floor": 18, "battles": 1, "turns": 4,
                        "avg_hp_loss": 8.0, "duration_sec": 5.0, "wall_sec": 5.5,
                        "snapshot_id": t["snapshot_id"], "seed": t["seed"], "pair_idx": 0,
                    }) + "\n")
                return 0

            with mock.patch.object(hcr, "run_batch", side_effect=fake_run_batch):
                rc = ab.main([
                    "--act2-curriculum", "--snapshot-dir", snap_dir, "--snapshot-limit", "1",
                    "--party-size", "4", "--workers", "1",
                    "--keep-logs-dir", keep_dir,
                    "--report-json", report_json,
                ])
            self.assertEqual(rc, 0)
            self.assertTrue(os.path.isfile(os.path.join(keep_dir, "arm_a", "headless_batch_w0_attempt0.log")))
            self.assertTrue(os.path.isfile(os.path.join(keep_dir, "arm_b", "headless_batch_w0_attempt0.log")))
            self.assertTrue(os.path.isfile(os.path.join(keep_dir, "arm_a", "headless_runs.jsonl")))
            self.assertTrue(os.path.isfile(os.path.join(keep_dir, "arm_b", "headless_runs.jsonl")))

        # Verify key IsHeadlessActive determinism guards in C# sources
        with open(os.path.join(REPO_ROOT, "src", "AiTeammateMod.cs"), "r", encoding="utf-8") as fh:
            mod_src = fh.read()
        self.assertIn("if (HeadlessClimbRuntime.IsHeadlessActive) return;", mod_src)
        self.assertIn("!TurnCoordinator.IsDeploying && !HeadlessClimbRuntime.IsHeadlessActive", mod_src)
        with open(os.path.join(REPO_ROOT, "src", "LocalDuoHost.cs"), "r", encoding="utf-8") as fh:
            duo_src = fh.read()
        self.assertIn("actionExecutor != null && actionExecutor.IsRunning", duo_src)
        self.assertIn("IsHeadlessCombatInProgress()", duo_src)
        self.assertIn("NativeTacticalRlEngine.ClearPlanCachesForSlotSwitch", duo_src)
        with open(os.path.join(REPO_ROOT, "src", "P2DecisionEngine.cs"), "r", encoding="utf-8") as fh:
            eng_src = fh.read()
        self.assertIn("ResolveBotActorTag(HeadlessClimbRuntime.IsHeadlessActive", eng_src)
        self.assertIn("node.Sim.SimAddedFlanking.TryGetValue(fkEnemy", eng_src)


if __name__ == "__main__":
    unittest.main(verbosity=2)
