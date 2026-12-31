#!/usr/bin/env python3
"""Offline unit tests for P2-Clean60-Paired-Roster in scripts/headless_climb_runner.py.

Zero game launches: all subprocesses are mocked in-memory.
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO_ROOT / "scripts"))

import headless_climb_runner as runner  # noqa: E402

CLEAN60_MANIFEST = REPO_ROOT / "scratch" / "exp_v16" / "v16_routeA_clean60" / "runs.jsonl"


class TestPairedRoster(unittest.TestCase):
    def test_01_deterministic_lineup_and_cross_worker_invariance(self):
        first = [runner.derive_deterministic_lineup(s, 4) for s in range(30001, 30061)]
        second = [runner.derive_deterministic_lineup(s, 4) for s in range(30001, 30061)]
        self.assertEqual(first, second, "Repeated calls must be 100% identical")
        official = set(runner.OFFICIAL_CHARACTERS)
        for seed, lineup in zip(range(30001, 30061), first):
            self.assertEqual(len(lineup), 4, f"seed={seed} must have 4 chars")
            self.assertEqual(len(set(lineup)), 4, f"seed={seed} must have 4 distinct chars")
            self.assertTrue(set(lineup).issubset(official))

        args_w1 = runner.parse_args([
            "--paired-roster", "--seed-base", "30001", "--runs", "60", "--party-size", "4", "--workers", "1",
        ])
        args_w3 = runner.parse_args([
            "--paired-roster", "--seed-base", "30001", "--runs", "60", "--party-size", "4", "--workers", "3",
        ])
        tasks_w1, err1 = runner._resolve_run_tasks(args_w1)
        tasks_w3, err3 = runner._resolve_run_tasks(args_w3)
        self.assertIsNone(err1)
        self.assertIsNone(err3)
        self.assertEqual(tasks_w1, tasks_w3, "Task queue must be identical across workers=1 and workers=3")
        self.assertEqual(len(tasks_w1), 60)
        self.assertEqual([t["lineup"] for t in tasks_w1], first)

    def test_02_paired_roster_partial_explicit_slots(self):
        args = runner.parse_args([
            "--paired-roster", "--seed-base", "40001", "--runs", "10", "--party-size", "4",
            "--p1", "IRONCLAD", "--p3", "DEFECT",
        ])
        tasks, err = runner._resolve_run_tasks(args)
        self.assertIsNone(err)
        self.assertEqual(len(tasks), 10)
        for t in tasks:
            lu = t["lineup"]
            self.assertEqual(len(lu), 4)
            self.assertEqual(lu[0], "IRONCLAD")
            self.assertEqual(lu[2], "DEFECT")
            self.assertEqual(len(set(lu)), 4)

    def test_03_manifest_load_clean60_readonly(self):
        self.assertTrue(CLEAN60_MANIFEST.is_file(), f"Missing {CLEAN60_MANIFEST}")
        tasks = runner.load_roster_manifest(str(CLEAN60_MANIFEST))
        self.assertEqual(len(tasks), 60)
        self.assertEqual([t["seed"] for t in tasks], list(range(30001, 30061)))
        self.assertEqual([t["pair_idx"] for t in tasks], list(range(1, 61)))
        self.assertEqual(tasks[0]["seed"], 30001)
        self.assertEqual(tasks[0]["lineup"], ["NECROBINDER", "FOOL", "SILENT", "REGENT"])

        # Without --runs, _resolve_run_tasks keeps all 60 entries
        args_all = runner.parse_args(["--roster-manifest", str(CLEAN60_MANIFEST), "--party-size", "4"])
        resolved_all, err = runner._resolve_run_tasks(args_all)
        self.assertIsNone(err)
        self.assertEqual(len(resolved_all), 60)

        # With explicit --runs 3, truncates to first 3 entries
        args_smoke = runner.parse_args(["--roster-manifest", str(CLEAN60_MANIFEST), "--party-size", "4", "--runs", "3"])
        resolved_smoke, err = runner._resolve_run_tasks(args_smoke)
        self.assertIsNone(err)
        self.assertEqual(len(resolved_smoke), 3)
        self.assertEqual([t["seed"] for t in resolved_smoke], [30001, 30002, 30003])

    def test_04_manifest_json_array_and_p_char_fallback_and_dedup(self):
        sample = [
            {"seed": 50002, "p1_char": "IRONCLAD", "p2_char": "SILENT", "p3_char": "DEFECT", "p4_char": "FOOL"},
            {"seed": 50001, "lineup": ["REGENT", "NECROBINDER", "SILENT", "FOOL"]},
            {"seed": 50001, "lineup": ["IRONCLAD", "DEFECT", "SILENT", "FOOL"]},  # duplicate seed ignored
        ]
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "manifest.json"
            p.write_text(json.dumps(sample), encoding="utf-8")
            tasks = runner.load_roster_manifest(str(p))
            self.assertEqual(len(tasks), 2)
            self.assertEqual(tasks[0]["seed"], 50001)
            self.assertEqual(tasks[0]["lineup"], ["REGENT", "NECROBINDER", "SILENT", "FOOL"])
            self.assertEqual(tasks[1]["seed"], 50002)
            self.assertEqual(tasks[1]["lineup"], ["IRONCLAD", "SILENT", "DEFECT", "FOOL"])

    def test_05_cli_validation_errors(self):
        # --paired-roster without --seed-base -> return 2
        rc1 = runner.main(["--paired-roster", "--runs", "5", "--party-size", "4"])
        self.assertEqual(rc1, 2)
        # --paired-roster + --roster-manifest mutually exclusive -> return 2
        rc2 = runner.main([
            "--paired-roster", "--seed-base", "30001",
            "--roster-manifest", str(CLEAN60_MANIFEST),
        ])
        self.assertEqual(rc2, 2)

    def test_06_build_worker_env_contract_w1_w2_w3(self):
        base_args = runner.parse_args([
            "--paired-roster", "--seed-base", "30001", "--runs", "60", "--party-size", "4", "--workers", "3",
        ])
        tasks, err = runner._resolve_run_tasks(base_args)
        self.assertIsNone(err)
        base_args.run_tasks = tasks

        for wid, task in zip(("w1", "w2", "w3"), tasks[:3]):
            eff_args = runner._build_task_args(base_args, task)
            env = runner.build_worker_env(
                eff_args, max_runs=1, summary_path="dummy.jsonl", worker_id=wid,
            )
            self.assertEqual(env["AITEAMMATE_SEED_BASE"], str(task["seed"]), f"{wid} seed polluted")
            self.assertEqual(env["AITEAMMATE_P1_CHAR"], task["lineup"][0])
            self.assertEqual(env["AITEAMMATE_P2_CHAR"], task["lineup"][1])
            self.assertEqual(env["AITEAMMATE_P3_CHAR"], task["lineup"][2])
            self.assertEqual(env["AITEAMMATE_P4_CHAR"], task["lineup"][3])

        # Legacy non-task mode still strides across workers
        legacy_args = runner.parse_args(["--seed-base", "30001", "--runs", "60", "--workers", "3"])
        env_w2 = runner.build_worker_env(legacy_args, max_runs=20, summary_path="dummy.jsonl", worker_id="w2")
        self.assertEqual(env_w2["AITEAMMATE_SEED_BASE"], str(30001 + 20))

    def test_07_crash_retry_limit_multi_worker_and_single_worker(self):
        tasks = [
            {"pair_idx": 1, "seed": 30001, "lineup": ["NECROBINDER", "FOOL", "SILENT", "REGENT"]},
            {"pair_idx": 2, "seed": 30002, "lineup": ["FOOL", "REGENT", "DEFECT", "IRONCLAD"]},
            {"pair_idx": 3, "seed": 30003, "lineup": ["IRONCLAD", "DEFECT", "NECROBINDER", "SILENT"]},
        ]

        def run_mocked(workers: int):
            seed_launches = []

            class FakeProc:
                def __init__(self, cmd, cwd=None, env=None, stdout=None, stderr=None, stdin=None):
                    seed = int(env["AITEAMMATE_SEED_BASE"])
                    seed_launches.append(seed)
                    self.pid = 9999
                    self.returncode = 1 if seed == 30001 else 0
                    if seed != 30001:
                        rec = {
                            "ts": "2026-12-28T00:00:00Z",
                            "seed": seed,
                            "p1_char": env["AITEAMMATE_P1_CHAR"],
                            "p2_char": env["AITEAMMATE_P2_CHAR"],
                            "p3_char": env["AITEAMMATE_P3_CHAR"],
                            "p4_char": env["AITEAMMATE_P4_CHAR"],
                            "result": "win",
                            "act": 2,
                            "floor": 48,
                            "battles": 18,
                            "avg_hp_loss": 12.5,
                            "duration_sec": 1.0,
                        }
                        runner.append_jsonl_record(env["AITEAMMATE_SUMMARY_PATH"], rec)

                def poll(self):
                    return self.returncode

                def wait(self, timeout=None):
                    return self.returncode

                def terminate(self):
                    pass

                def kill(self):
                    pass

            with tempfile.TemporaryDirectory() as td:
                fake_root = Path(td) / "sts2"
                fake_root.mkdir()
                (fake_root / "SlayTheSpire2.exe").write_bytes(b"")
                summary_path = Path(td) / "runs.jsonl"

                args = runner.parse_args([
                    "--sts2-root", str(fake_root),
                    "--summary-path", str(summary_path),
                    "--party-size", "4",
                    "--workers", str(workers),
                ])
                args.run_tasks = [dict(t) for t in tasks]

                with (
                    mock.patch.object(runner.subprocess, "Popen", side_effect=FakeProc),
                    mock.patch.object(runner, "prepare_worker_appdata", side_effect=lambda ra, wa: (wa, None)),
                    mock.patch.object(runner, "run_macro_health_check", lambda *a, **kw: None),
                    mock.patch.object(runner.time, "sleep", lambda *a, **kw: None),
                ):
                    rc = runner.run_batch(args)

                self.assertEqual(rc, 0, f"workers={workers} should complete all tasks cleanly")
                lines = [json.loads(ln) for ln in summary_path.read_text(encoding="utf-8").splitlines() if ln.strip()]
                self.assertEqual(len(lines), 3, f"workers={workers} must emit exactly 3 records")

                by_seed = {r["seed"]: r for r in lines}
                self.assertEqual(set(by_seed.keys()), {30001, 30002, 30003})
                # Bad seed 30001: 1 initial + 2 retries = 3 launches total, then stall record
                self.assertEqual(seed_launches.count(30001), runner.MAX_TASK_RETRIES + 1)
                self.assertEqual(seed_launches.count(30002), 1)
                self.assertEqual(seed_launches.count(30003), 1)

                r1 = by_seed[30001]
                self.assertEqual(r1["result"], runner.STALL)
                self.assertEqual(r1["reason"], "worker_crash_limit")
                self.assertEqual(r1["pair_idx"], 1)
                self.assertEqual(r1["lineup"], tasks[0]["lineup"])

                self.assertEqual(by_seed[30002]["result"], runner.WIN)
                self.assertEqual(by_seed[30003]["result"], runner.WIN)
                if workers > 1:
                    self.assertEqual(by_seed[30002]["pair_idx"], 2)
                    self.assertEqual(by_seed[30003]["pair_idx"], 3)

        run_mocked(workers=1)
        run_mocked(workers=2)

    def test_08_format_run_line_4p_and_seed(self):
        line_4p = runner.format_run_line({
            "run_idx": 1,
            "p1_char": "NECROBINDER",
            "p2_char": "FOOL",
            "p3_char": "SILENT",
            "p4_char": "REGENT",
            "seed": 30001,
            "result": "win",
            "act": 2,
            "floor": 48,
            "battles": 18,
            "avg_hp_loss": 15.2,
            "duration_sec": 120.5,
        })
        self.assertIn("NECROBINDER/FOOL/SILENT/REGENT", line_4p)
        self.assertIn("seed=30001", line_4p)

        line_2p = runner.format_run_line({
            "run_idx": 2,
            "p1_char": "IRONCLAD",
            "p2_char": "SILENT",
            "result": "lose",
            "act": 1,
            "floor": 20,
            "battles": 8,
            "avg_hp_loss": 22.0,
            "duration_sec": 60.0,
        })
        self.assertIn("IRONCLAD/SILENT result=lose", line_2p)
        self.assertNotIn("seed=", line_2p)


if __name__ == "__main__":
    unittest.main(verbosity=2)
