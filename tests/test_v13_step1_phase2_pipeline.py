#!/usr/bin/env python3
"""
Unit tests for AiTeammate v1.3.0 Step 1 (collect_train_snapshots_v13.py)
and Phase 2 (collect_counterfactual_pairs_v13.py).

Verifies:
  1. SHA-256 anti-leakage check & Step 1 snapshot validation / resume seed advancement.
  2. Branch filtering (real decision_seq, 0 < margin <= 15, steps_a != steps_b, exclude boardCleared=1),
     priority scoring (early turns, unblocked incoming dmg, tactical cf diffs vs filler swaps),
     diversity spread across turns/actors, dynamic HP-loss budgets (1/2/4/6), and rank2 real
     base_score gap (<= 15.0) fallback gating.
  3. Two-stage resume idempotency & stomp throttling (<= 15%).
  4. Terminal 4P cost formula & sign (delta_cost < 0 means rank_k beats rank0),
     forced_hit_count == 1 assertion & log parser, and full required schema.
  5. raw_rollouts.jsonl vs clean_pairs_v13.jsonl (abs(delta_cost) > 1) filtering & summary metrics.
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(r"F:\dev\AiTeammate")
SCRIPTS_DIR = REPO_ROOT / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

import collect_train_snapshots_v13 as step1  # noqa: E402
import collect_counterfactual_pairs_v13 as phase2  # noqa: E402


def _make_fake_snapshot(root: Path, name: str, seed: int, act: int = 1, chars=None, extra_salt: str = "") -> Path:
    chars = chars or ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"]
    sdir = root / name
    sdir.mkdir(parents=True, exist_ok=True)
    payload = {
        "seed": str(seed),
        "current_act_index": act,
        "total_floor": 17 if act >= 1 else 5,
        "players": [{"net_id": i + 1, "character_id": f"CHARACTER.{c}"} for i, c in enumerate(chars)],
        "salt": extra_salt,
    }
    (sdir / "current_run_mp.save").write_text(json.dumps(payload), encoding="utf-8")
    return sdir


def _make_cf(overrides=None) -> list[float]:
    v = [0.0] * 39
    if overrides:
        for k, val in overrides.items():
            v[int(k)] = float(val)
    return v


def _make_beam_event(
    turn: int,
    actor_net_id: int,
    decision_seq: int,
    margin: float,
    steps_0,
    steps_1,
    cf_0,
    cf_1,
    steps_2=None,
    cf_2=None,
    final_2=None,
    base_2=None,
    chosen_rank: int = 0,
):
    cands = [
        {
            "rank": 0,
            "steps": list(steps_0),
            "base_score": 100.0,
            "pre_total_score": 105.0,
            "final_score": 110.0,
            "cf": list(cf_0),
        },
        {
            "rank": 1,
            "steps": list(steps_1),
            "base_score": 100.0 - margin,
            "pre_total_score": 105.0 - margin,
            "final_score": 110.0 - margin,
            "cf": list(cf_1),
        },
    ]
    if steps_2 is not None and cf_2 is not None:
        f2 = float(final_2) if final_2 is not None else (110.0 - margin - 2.0)
        b2 = float(base_2) if base_2 is not None else (f2 - 10.0)
        cands.append({
            "rank": 2,
            "steps": list(steps_2),
            "base_score": b2,
            "pre_total_score": f2 - 5.0,
            "final_score": f2,
            "cf": list(cf_2),
        })
    return {
        "ev": "beam_candidates",
        "turn": turn,
        "actor_net_id": actor_net_id,
        "actor_char": "IRONCLAD",
        "decision_seq": decision_seq,
        "decision_id": f"t{turn}_a{actor_net_id}_s{decision_seq}",
        "chosen_rank": chosen_rank,
        "is_rerank_flipped": False,
        "margin_top1_top2": margin,
        "ctx_f": [0.75] * 12,
        "candidates": cands,
    }


class TestStep1AndPhase2Pipeline(unittest.TestCase):
    def test_step1_anti_leakage_sha256_zero_and_overlap_detection(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            train_dir = root / "train"
            hold_dir = root / "holdout"
            _make_fake_snapshot(train_dir, "snap-train-1", seed=5000)
            _make_fake_snapshot(train_dir, "snap-train-2", seed=5001)
            _make_fake_snapshot(hold_dir, "snap-hold-1", seed=1000)

            rep = step1.verify_no_leakage(train_dir, hold_dir)
            self.assertTrue(rep["passed"])
            self.assertEqual(rep["save_hash_overlap_count"], 0)
            self.assertEqual(rep["all_file_hash_overlap_count"], 0)

            # Inject byte-identical save under a different snapshot folder name -> must fail!
            _make_fake_snapshot(train_dir, "snap-train-leak", seed=1000)
            with self.assertRaises(AssertionError) as ctx:
                step1.verify_no_leakage(train_dir, hold_dir)
            self.assertIn("ANTI-LEAKAGE CHECK FAILED", str(ctx.exception))

    def test_step1_snapshot_validation_and_resume_seed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            tdir = root / "train"
            _make_fake_snapshot(tdir, "snap-valid-4p", seed=5003, act=1)
            _make_fake_snapshot(tdir, "snap-bad-act1", seed=5004, act=0)
            _make_fake_snapshot(tdir, "snap-bad-2p", seed=5005, act=1, chars=["IRONCLAD", "SILENT"])

            valid, invalid = step1.scan_valid_snapshots(tdir, party_size=4)
            self.assertEqual([v["snapshot_id"] for v in valid], ["snap-valid-4p"])
            self.assertEqual(sorted(p.name for p in invalid), ["snap-bad-2p", "snap-bad-act1"])

            state_path = root / "state.json"
            self.assertEqual(step1.compute_next_seed(valid, state_path, 5000), 5004)
            state_path.write_text(json.dumps({"next_seed": 5020}), encoding="utf-8")
            self.assertEqual(step1.compute_next_seed(valid, state_path, 5000), 5020)

    def test_branch_filtering_hard_rules_and_priority_ordering(self):
        # Build synthetic trace events:
        # 1) Lethal boardCleared=1 rank0 -> MUST be excluded
        ev_lethal = _make_beam_event(
            1, 1, 0, margin=5.0,
            steps_0=["CLEAVE", "END_TURN"],
            steps_1=["DEFEND_IRONCLAD"],
            cf_0=_make_cf({phase2.CF_IDX_BOARD_CLEARED: 1.0}),
            cf_1=_make_cf({phase2.CF_IDX_BOARD_CLEARED: 0.0}),
        )
        # 2) margin > 15 -> MUST be excluded under tightened default margin_max=15.0
        ev_wide_margin = _make_beam_event(
            1, 2, 0, margin=18.0,
            steps_0=["BASH@0"], steps_1=["DEFEND_IRONCLAD"],
            cf_0=_make_cf(), cf_1=_make_cf({phase2.CF_IDX_POST_BLOCK: 0.3}),
        )
        # 3) Same first step (only trailing difference) -> MUST be excluded
        ev_same_first = _make_beam_event(
            1, 3, 0, margin=4.0,
            steps_0=["NEUROSURGE", "STRIKE_A@0"], steps_1=["NEUROSURGE", "STRIKE_B@0"],
            cf_0=_make_cf(), cf_1=_make_cf({phase2.CF_IDX_POST_BLOCK: 0.2}),
        )
        # 4) Turn 5 homogeneous filler swap with low tactical diff (margin > 15 also excluded)
        ev_low_t5 = _make_beam_event(
            5, 4, 2, margin=14.0,
            steps_0=["STRIKE_IRONCLAD@0"], steps_1=["DEFEND_IRONCLAD"],
            cf_0=_make_cf({phase2.CF_IDX_ENEMY_DMG_TOTAL: 0.06}),
            cf_1=_make_cf({phase2.CF_IDX_POST_BLOCK: 0.05}),
        )
        # 5) Turn 1 high unblocked incoming dmg + non-zero decision_seq + big block/kill/debuff diff -> highest priority
        ev_high_t1 = _make_beam_event(
            1, 2, 1, margin=2.5,
            steps_0=["STRIKE_IRONCLAD@0", "BASH@0"],
            steps_1=["SHUG_OFF", "BASH@1"],
            cf_0=_make_cf({phase2.CF_IDX_SELF_NET_LOSS: 0.5, phase2.CF_IDX_ENEMY_DMG_TOTAL: 0.2}),
            cf_1=_make_cf({
                phase2.CF_IDX_POST_BLOCK: 0.8,
                phase2.CF_IDX_SELF_NET_LOSS: 0.0,
                phase2.CF_IDX_ADDED_VULN: 0.333,
                phase2.CF_IDX_ALLY_LETHAL_ANY: 0.0,
            }),
            steps_2=["END_TURN"],
            cf_2=_make_cf({phase2.CF_IDX_SELF_NET_LOSS: 0.7}),
            final_2=100.0,  # margin(0, 2) = 10 <= 15, base_2 = 90 -> gap 10 <= 15 -> eligible fallback rank2
        )
        # 6) Target switch on Turn 2 where final margin_02 <= 15 BUT real base_score gap > 15 -> rank2 MUST be blocked!
        ev_tgt_t2 = _make_beam_event(
            2, 3, 1, margin=6.0,
            steps_0=["BASH@0", "STRIKE_IRONCLAD@0"],
            steps_1=["BASH@1", "STRIKE_IRONCLAD@1"],
            cf_0=_make_cf({phase2.CF_IDX_REM_MIN_HP: 0.4}),
            cf_1=_make_cf({phase2.CF_IDX_REM_MIN_HP: 0.1, phase2.CF_IDX_KILLS: 0.333}),
            steps_2=["DEFEND_IRONCLAD"],
            cf_2=_make_cf({phase2.CF_IDX_POST_BLOCK: 0.2}),
            final_2=100.0,  # margin(0, 2) = 10 <= 15
            base_2=76.0,    # base_score_a - base_score_b = 100 - 76 = 24 > 15 -> must NOT supplement candRank=2!
        )

        trace_info = {
            "beam_events": [
                (ev_lethal, 10.0, 10.0),
                (ev_wide_margin, 10.0, 10.0),
                (ev_same_first, 10.0, 10.0),
                (ev_low_t5, 0.0, 0.0),
                (ev_high_t1, 24.0, 18.0),
                (ev_tgt_t2, 12.0, 10.0),
            ]
        }

        selected = phase2.select_branch_candidates_from_trace(trace_info)
        ids = [s["decision_id"] for s in selected]
        self.assertNotIn("t1_a1_s0", ids)
        self.assertNotIn("t1_a2_s0", ids)  # margin=18.0 > 15.0 excluded
        self.assertNotIn("t1_a3_s0", ids)
        self.assertEqual(ids[0], "t1_a2_s1")
        self.assertEqual(selected[0]["decision_seq"], 1)  # real non-zero decision_seq preserved
        self.assertIn("t2_a3_s1", ids)
        # Only 3 distinct points < budget 4 -> ev_high_t1 supplements rank2 (gap=10.0 <= 15.0)
        self.assertEqual([e["cand_rank_b"] for e in selected[0]["expansions"]], [1, 2])
        self.assertEqual(selected[0]["expansions"][1]["pair_score_gap"], 10.0)
        t2_item = next(s for s in selected if s["decision_id"] == "t2_a3_s1")
        self.assertEqual([e["cand_rank_b"] for e in t2_item["expansions"]], [1])

    def test_dynamic_snapshot_budget_and_rank2_score_gap_gating(self):
        def _make_ev(turn, actor, seq, with_valid_r2=True, r2_base=90.0):
            return (
                _make_beam_event(
                    turn, actor, seq, margin=4.0,
                    steps_0=[f"CARD_A_{turn}_{actor}"],
                    steps_1=[f"CARD_B_{turn}_{actor}"],
                    cf_0=_make_cf({phase2.CF_IDX_SELF_NET_LOSS: 0.4}),
                    cf_1=_make_cf({phase2.CF_IDX_POST_BLOCK: 0.6}),
                    steps_2=[f"CARD_C_{turn}_{actor}"] if with_valid_r2 else None,
                    cf_2=_make_cf({phase2.CF_IDX_KILLS: 0.5}) if with_valid_r2 else None,
                    final_2=102.0 if with_valid_r2 else None,
                    base_2=r2_base if with_valid_r2 else None,
                ),
                12.0,
                10.0,
            )

        many_events = [
            _make_ev(1, 1, 0),
            _make_ev(1, 2, 0),
            _make_ev(2, 3, 0),
            _make_ev(2, 4, 0),
            _make_ev(3, 1, 1),
            _make_ev(3, 2, 1),
            _make_ev(4, 3, 1),
        ]

        # 1) Pure stomp (hp_loss == 0, turns <= 2): max 1 expansion, no rank2
        sel_stomp = phase2.select_branch_candidates_from_trace(
            {"win": True, "turns": 2, "team_hp_loss": 0, "dead_allies": 0, "beam_events": many_events}
        )
        self.assertEqual(sum(len(s["expansions"]) for s in sel_stomp), 1)
        self.assertEqual([e["cand_rank_b"] for e in sel_stomp[0]["expansions"]], [1])

        # 2) Low damage (hp_loss <= 10): max 2 decision points, NO rank2 even if only 1 point exists
        sel_low_many = phase2.select_branch_candidates_from_trace(
            {"win": True, "turns": 4, "team_hp_loss": 10, "dead_allies": 0, "beam_events": many_events}
        )
        self.assertEqual(len(sel_low_many), 2)
        self.assertEqual(sum(len(s["expansions"]) for s in sel_low_many), 2)
        sel_low_one = phase2.select_branch_candidates_from_trace(
            {"win": True, "turns": 3, "team_hp_loss": 7, "dead_allies": 0, "beam_events": [many_events[0]]}
        )
        self.assertEqual(sum(len(s["expansions"]) for s in sel_low_one), 1)
        self.assertEqual([e["cand_rank_b"] for e in sel_low_one[0]["expansions"]], [1])

        # 3) Mid damage (10 < hp_loss < 25): max 4 expansions
        sel_mid = phase2.select_branch_candidates_from_trace(
            {"win": True, "turns": 4, "team_hp_loss": 18, "dead_allies": 0, "beam_events": many_events}
        )
        self.assertEqual(len(sel_mid), 4)
        self.assertEqual(sum(len(s["expansions"]) for s in sel_mid), 4)
        self.assertTrue(all(len(s["expansions"]) == 1 for s in sel_mid))

        # 4) High pressure (hp_loss >= 25, or dead_allies > 0, or defeat): max 6, rank1-first across diverse turns/actors
        for high_meta in (
            {"win": True, "turns": 5, "team_hp_loss": 25, "dead_allies": 0},
            {"win": True, "turns": 3, "team_hp_loss": 5, "dead_allies": 1},
            {"win": False, "turns": 4, "team_hp_loss": 5, "dead_allies": 0},
        ):
            sel_high = phase2.select_branch_candidates_from_trace({**high_meta, "beam_events": many_events})
            self.assertEqual(len(sel_high), 6)
            self.assertEqual(sum(len(s["expansions"]) for s in sel_high), 6)
            # All 6 expansions should be rank1 because >= 6 distinct decision points exist
            self.assertTrue(all([e["cand_rank_b"] for e in s["expansions"]] == [1] for s in sel_high))
            self.assertEqual(len({s["actor_net_id"] for s in sel_high}), 4)
            self.assertGreaterEqual(len({s["turn"] for s in sel_high}), 3)

        # 5) High pressure with insufficient distinct decision points (3 < 6):
        #    only points with (base_score_a - base_score_b) <= 15.0 may supplement rank2
        few_high_events = [
            _make_ev(1, 1, 0, with_valid_r2=True, r2_base=85.0),  # gap = 100 - 85 = 15.0 -> ALLOWED
            _make_ev(1, 2, 0, with_valid_r2=True, r2_base=84.9),  # gap = 100 - 84.9 = 15.1 -> BLOCKED
            _make_ev(2, 3, 0, with_valid_r2=True, r2_base=92.0),  # gap = 100 - 92 = 8.0 -> ALLOWED
        ]
        sel_high_few = phase2.select_branch_candidates_from_trace(
            {"win": True, "turns": 5, "team_hp_loss": 40, "dead_allies": 0, "beam_events": few_high_events}
        )
        self.assertEqual(len(sel_high_few), 3)
        self.assertEqual(sum(len(s["expansions"]) for s in sel_high_few), 5)  # 3 rank1 + 2 allowed rank2
        by_did = {s["decision_id"]: [e["cand_rank_b"] for e in s["expansions"]] for s in sel_high_few}
        self.assertEqual(by_did["t1_a1_s0"], [1, 2])
        self.assertEqual(by_did["t1_a2_s0"], [1])  # blocked because pair_score_gap=15.1 > 15.0
        self.assertEqual(by_did["t2_a3_s0"], [1, 2])

    def test_real_step0_smoke_trace_selection_and_log_hit(self):
        smoke_trace = REPO_ROOT / "scratch" / "exp_v13" / "step0_smoke" / "baseline" / "traces" / "battle-20261216-174006-3e2ec275.jsonl"
        smoke_log = REPO_ROOT / "scratch" / "exp_v13" / "step0_smoke" / "counterfactual" / "headless_batch_attempt1.log"
        if not smoke_trace.is_file() or not smoke_log.is_file():
            self.skipTest("step0_smoke artifacts not present")

        parsed = phase2.parse_trace_summary(smoke_trace)
        self.assertTrue(parsed["valid"])
        self.assertTrue(parsed["win"])
        self.assertEqual(parsed["team_hp_loss"], 124)
        self.assertEqual(parsed["turns"], 5)

        selected = phase2.select_branch_candidates_from_trace(parsed)
        self.assertGreater(len(selected), 0)
        self.assertLessEqual(len(selected), 6)
        self.assertLessEqual(sum(len(s["expansions"]) for s in selected), 6)
        for s in selected:
            self.assertLessEqual(s["margin"], 15.0)
            self.assertEqual(len(s["ctx_f"]), 12)
            self.assertEqual(len(s["cf_a"]), 39)
            self.assertEqual(s["cf_a"][phase2.CF_IDX_BOARD_CLEARED], 0.0)
            self.assertNotEqual(s["steps_a"][0], s["expansions"][0]["steps_b"][0])

        # Verify real forced hit parser on step0 counterfactual log (1:3:1:1)
        self.assertEqual(phase2.count_forced_branch_hits(smoke_log, turn=1, actor_net_id=3, decision_seq=1, cand_rank=1), 1)
        self.assertEqual(phase2.count_forced_branch_hits(smoke_log, turn=1, actor_net_id=3, decision_seq=0, cand_rank=1), 0)

    def test_stomp_throttling_caps_at_15_percent(self):
        baselines = (
            [{"snapshot_id": f"normal-{i}", "is_stomp": False} for i in range(20)]
            + [{"snapshot_id": f"stomp-{i}", "is_stomp": True} for i in range(10)]
        )
        kept, stats = phase2.apply_stomp_throttle(baselines, max_stomp_ratio=0.15)
        self.assertEqual(stats["non_stomp_count"], 20)
        self.assertEqual(stats["kept_stomp_count"], 3)  # floor(0.15/0.85 * 20) = 3 -> 3/23 = 13.04%
        self.assertLessEqual(stats["kept_stomp_ratio"], 0.15)
        self.assertEqual(len(kept), 23)

    def test_cost_formula_sign_schema_and_raw_clean_filtering(self):
        base = {
            "snapshot_id": "snap-test-001",
            "seed": 5001,
            "win": True,
            "turns": 4,
            "team_hp_loss": 30,
            "dead_allies": 0,
            "per_actor_hp_loss": {"2": 12},
        }
        branch = {
            "decision_id": "t1_a2_s1",
            "turn": 1,
            "actor_net_id": 2,
            "decision_seq": 1,
            "actor_char": "SILENT",
            "margin": 4.2,
            "ctx_f": [0.5] * 12,
            "steps_a": ["STRIKE_SILENT@0"],
            "base_score_a": 50.0,
            "cf_a": _make_cf({0: 0.1}),
        }
        exp = {
            "cand_rank_b": 1,
            "steps_b": ["BACKFLIP"],
            "base_score_b": 45.8,
            "cf_b": _make_cf({0: 0.6}),
            "cf_l1_diff": 0.5,
        }

        # Case 1: rank_k saves 10 HP -> delta_cost = -10.0 (< 0, rank_k wins) -> clean
        cf_better = {"win": True, "turns": 4, "team_hp_loss": 20, "dead_allies": 0, "per_actor_hp_loss": {"2": 4}}
        rec_better = phase2.build_pair_record(base, branch, exp, cf_better, forced_hit_count=1, wall_sec=12.3)
        self.assertEqual(rec_better["cost_a"], 30.0)
        self.assertEqual(rec_better["cost_b"], 20.0)
        self.assertEqual(rec_better["delta_cost"], -10.0)
        self.assertEqual(rec_better["delta_team_hp"], -10)
        self.assertEqual(rec_better["pair_score_gap"], round(50.0 - 45.8, 4))
        self.assertEqual(rec_better["margin"], 4.2)
        self.assertFalse(rec_better["win_flip"])
        self.assertTrue(phase2.filter_clean_pair(rec_better))

        # Case 2: rank_k causes 1 ally death & defeat (+40 + 150) -> delta_cost > 0 -> clean
        cf_worse = {"win": False, "turns": 5, "team_hp_loss": 50, "dead_allies": 1, "per_actor_hp_loss": {"2": 50}}
        rec_worse = phase2.build_pair_record(base, branch, exp, cf_worse, forced_hit_count=1, wall_sec=15.0)
        self.assertEqual(rec_worse["cost_b"], 50.0 + 40.0 + 150.0)
        self.assertEqual(rec_worse["delta_cost"], 210.0)
        self.assertTrue(rec_worse["win_flip"])
        self.assertTrue(phase2.filter_clean_pair(rec_worse))

        # Case 3: tiny delta_cost = +1.0 -> raw only, excluded from clean
        cf_tiny = {"win": True, "turns": 4, "team_hp_loss": 31, "dead_allies": 0, "per_actor_hp_loss": {"2": 13}}
        rec_tiny = phase2.build_pair_record(base, branch, exp, cf_tiny, forced_hit_count=1, wall_sec=10.0)
        self.assertEqual(rec_tiny["delta_cost"], 1.0)
        self.assertFalse(phase2.filter_clean_pair(rec_tiny))

        # Case 4: forced_hit_count != 1 must raise AssertionError
        with self.assertRaises(AssertionError):
            phase2.build_pair_record(base, branch, exp, cf_better, forced_hit_count=0, wall_sec=10.0)

        # Case 5: idempotent dedup & summary stats
        with tempfile.TemporaryDirectory() as tmp:
            p_raw = Path(tmp) / "raw_rollouts.jsonl"
            p_clean = Path(tmp) / "clean_pairs_v13.jsonl"
            p_pairs = Path(tmp) / "pairs_v13.jsonl"
            p_fail = Path(tmp) / "failed_rollouts.jsonl"

            for rec in (rec_better, rec_worse, rec_tiny):
                phase2.append_jsonl_flush(p_raw, rec)
                if phase2.filter_clean_pair(rec):
                    phase2.append_jsonl_flush(p_clean, rec)
                    phase2.append_jsonl_flush(p_pairs, rec)

            keys = phase2.load_completed_pair_keys([p_raw, p_pairs, p_clean])
            self.assertEqual(keys, {("snap-test-001", "t1_a2_s1", 1)})

            summary = phase2.summarize_phase2_outputs(p_raw, p_clean, p_fail)
            self.assertEqual(summary["baseline_cache_path"], str((Path(tmp) / "baseline_cache.jsonl").resolve()))
            self.assertEqual(summary["raw_rollouts_path"], str(p_raw.resolve()))
            self.assertEqual(summary["clean_pairs_path"], str(p_clean.resolve()))
            self.assertEqual(summary["raw_total"], 3)
            self.assertEqual(summary["clean_total"], 2)
            self.assertEqual(summary["unique_clean_snapshots"], 1)
            self.assertEqual(summary["forced_hit_rate_pct"], 100.0)
            self.assertEqual(summary["delta_cost_neg_rank_k_wins"], 1)
            self.assertEqual(summary["delta_cost_pos_rank0_wins"], 1)
            self.assertIn("neg=1 (50.0%)", summary["clean_neg_pos_dist"])
            self.assertIn("pos=1 (50.0%)", summary["clean_neg_pos_dist"])
            self.assertEqual(summary["win_flips"], 1)

            # Verify JSONL persistence includes pair_score_gap and preserves margin
            clean_loaded = phase2.read_jsonl_records(p_clean)
            self.assertEqual(len(clean_loaded), 2)
            for cr in clean_loaded:
                self.assertIn("pair_score_gap", cr)
                self.assertIn("margin", cr)
                self.assertEqual(cr["pair_score_gap"], round(cr["base_score_a"] - cr["base_score_b"], 4))

            # Verify mocked run_stage_b skips already-completed key without launching processes
            args = phase2.parse_args(["--pilot", "--out-dir", tmp])
            kept_base = [{**base, "snapshot_dir": tmp, "lineup": ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"], "selected_branches": [{**branch, "expansions": [exp]}]}]
            with mock.patch.object(phase2, "_execute_parallel_rollouts") as mocked_exec:
                phase2.run_stage_b(kept_base, Path(tmp), args)
                mocked_exec.assert_not_called()

    def test_full_mode_out_dir_isolation_and_summary_stdout(self):
        args_pilot = phase2.parse_args(["--pilot"])
        args_full = phase2.parse_args(["--full"])
        self.assertEqual(Path(args_pilot.out_dir).resolve(), Path(phase2.DEFAULT_OUT_DIR).resolve())
        self.assertEqual(Path(args_full.out_dir).resolve(), Path(phase2.DEFAULT_FULL_OUT_DIR).resolve())
        self.assertNotEqual(Path(args_pilot.out_dir).resolve(), Path(args_full.out_dir).resolve())
        self.assertEqual(args_full.margin_max, 15.0)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            snap_dir = root / "snaps"
            out_dir = root / "phase2_full"
            s1 = _make_fake_snapshot(snap_dir, "snap-full-1", seed=5100, act=1)
            out_dir.mkdir(parents=True, exist_ok=True)
            base_rec = {
                "snapshot_id": "snap-full-1",
                "snapshot_dir": str(s1),
                "seed": 5100,
                "lineup": ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER"],
                "valid": True,
                "win": True,
                "turns": 4,
                "team_hp_loss": 30,
                "dead_allies": 0,
                "per_actor_hp_loss": {"1": 10},
                "is_stomp": False,
                "selected_branches": [{
                    "decision_id": "t1_a1_s0",
                    "turn": 1,
                    "actor_net_id": 1,
                    "decision_seq": 0,
                    "actor_char": "IRONCLAD",
                    "margin": 3.0,
                    "ctx_f": [0.5] * 12,
                    "steps_a": ["STRIKE_IRONCLAD@0"],
                    "base_score_a": 50.0,
                    "cf_a": _make_cf(),
                    "expansions": [{
                        "cand_rank_b": 1,
                        "steps_b": ["DEFEND_IRONCLAD"],
                        "base_score_b": 47.0,
                        "pair_score_gap": 3.0,
                        "cf_b": _make_cf({0: 0.4}),
                        "cf_l1_diff": 0.4,
                    }],
                }],
            }
            phase2.append_jsonl_flush(out_dir / "baseline_cache.jsonl", base_rec)
            pair_rec = phase2.build_pair_record(
                base_rec,
                base_rec["selected_branches"][0],
                base_rec["selected_branches"][0]["expansions"][0],
                {"win": True, "turns": 4, "team_hp_loss": 22, "dead_allies": 0, "per_actor_hp_loss": {"1": 5}},
                forced_hit_count=1,
                wall_sec=11.0,
            )
            phase2.append_jsonl_flush(out_dir / "raw_rollouts.jsonl", pair_rec)
            phase2.append_jsonl_flush(out_dir / "clean_pairs_v13.jsonl", pair_rec)

            import io
            from contextlib import redirect_stdout

            buf = io.StringIO()
            args = phase2.parse_args(["--full", "--snapshot-dir", str(snap_dir), "--out-dir", str(out_dir)])
            with mock.patch.object(phase2, "_execute_parallel_rollouts") as mocked_exec:
                with redirect_stdout(buf):
                    rc = phase2.run_pipeline(args)
                mocked_exec.assert_not_called()
            self.assertEqual(rc, 0)
            stdout_txt = buf.getvalue()
            self.assertIn(str((out_dir / "baseline_cache.jsonl").resolve()), stdout_txt)
            self.assertIn(str((out_dir / "raw_rollouts.jsonl").resolve()), stdout_txt)
            self.assertIn(str((out_dir / "clean_pairs_v13.jsonl").resolve()), stdout_txt)
            self.assertIn("unique_clean_snapshots", stdout_txt)
            self.assertIn("clean_neg_pos_dist", stdout_txt)


if __name__ == "__main__":
    unittest.main(verbosity=2)
