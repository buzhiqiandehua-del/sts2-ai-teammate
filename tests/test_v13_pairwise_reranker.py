#!/usr/bin/env python3
"""
Unit tests for Phase 3A Pairwise Residual Reranker (v1.3):
  1. GroupKFold zero snapshot leakage & fold balance.
  2. In-fold standardization zero leakage, near-constant masking (std < 1e-4), and [-5, 5] clipping.
  3. Per-sample weighting and per-snapshot total weight capping (clipped_linear & log1p).
  4. JSON export schema & pure-math forward inference parity (< 1e-6) for all 3 model types + exported artifact.
"""

from __future__ import annotations

import json
import math
import sys
import unittest
from pathlib import Path

import numpy as np
import torch

REPO_ROOT = Path(r"F:\dev\AiTeammate")
sys.path.insert(0, str(REPO_ROOT / "scripts"))

import train_pairwise_reranker_v13 as tr  # noqa: E402


DATA_PATH = REPO_ROOT / "scratch" / "exp_v13" / "phase2_full" / "clean_pairs_v13.jsonl"
CANDIDATE_JSON_PATH = REPO_ROOT / "scratch" / "exp_v13" / "phase3" / "reranker_v13_candidate.json"


class TestV13PairwiseReranker(unittest.TestCase):
    def test_group_kfold_zero_leakage_and_balance(self) -> None:
        rows = tr.load_pairs(DATA_PATH)
        dist_idx, indist_idx = tr.split_distinguishable(rows)
        self.assertEqual(len(rows), 175)
        self.assertEqual(len(dist_idx), 168)
        self.assertEqual(len(indist_idx), 7)

        fold_ids_all = tr.assign_all_rows_to_folds(rows, dist_idx, n_splits=5, seed=42)
        self.assertEqual(len(fold_ids_all), len(rows))
        self.assertTrue(np.all((fold_ids_all >= 0) & (fold_ids_all < 5)))

        sids_all = [r["snapshot_id"] for r in rows]
        dist_mask = np.zeros(len(rows), dtype=bool)
        dist_mask[dist_idx] = True

        for f in range(5):
            val_mask = fold_ids_all == f
            tr_mask = (~val_mask) & dist_mask
            val_snaps = {sids_all[i] for i in np.where(val_mask)[0]}
            tr_snaps = {sids_all[i] for i in np.where(tr_mask)[0]}
            # Strict zero snapshot leakage
            self.assertTrue(val_snaps.isdisjoint(tr_snaps), f"Snapshot leakage in fold {f}")

            # Check fold balance on distinguishable rows
            val_dist_mask = val_mask & dist_mask
            n_val = int(val_dist_mask.sum())
            self.assertGreaterEqual(n_val, 30)
            self.assertLessEqual(n_val, 38)
            y_val = [1 if float(rows[i]["delta_cost"]) < 0.0 else 0 for i in np.where(val_dist_mask)[0]]
            pos_ratio = sum(y_val) / len(y_val)
            self.assertGreaterEqual(pos_ratio, 0.40)
            self.assertLessEqual(pos_ratio, 0.60)

    def test_standardization_zero_leakage_masking_and_clipping(self) -> None:
        rng = np.random.default_rng(123)
        cf_a_tr = rng.normal(loc=2.0, scale=0.5, size=(40, tr.CAND_DIM)).astype(np.float32)
        cf_b_tr = rng.normal(loc=2.0, scale=0.5, size=(40, tr.CAND_DIM)).astype(np.float32)
        ctx_tr = rng.normal(loc=1.0, scale=0.3, size=(40, tr.CTX_DIM)).astype(np.float32)

        # Make dim 5 and dim 18 near-constant in train (< 1e-4 std)
        cf_a_tr[:, 5] = 3.14
        cf_b_tr[:, 5] = 3.14
        cf_a_tr[:, 18] = 0.0
        cf_b_tr[:, 18] = 1e-6
        ctx_tr[:, 2] = 1.0

        scaler_clean = tr.FeatureScaler.fit(cf_a_tr, cf_b_tr, ctx_tr)

        # Extreme val data must not affect scaler fitted on train
        cf_val = np.full((10, tr.CAND_DIM), 1e6, dtype=np.float32)
        ctx_val = np.full((10, tr.CTX_DIM), -1e6, dtype=np.float32)

        # Constant dims must be masked to 0.0 even for extreme val values
        self.assertEqual(scaler_clean.cand_std[5], 0.0)
        self.assertEqual(scaler_clean.cand_std[18], 0.0)
        self.assertEqual(scaler_clean.ctx_std[2], 0.0)

        cf_val_norm = scaler_clean.transform_cand(cf_val)
        ctx_val_norm = scaler_clean.transform_ctx(ctx_val)

        self.assertTrue(np.all(cf_val_norm[:, 5] == 0.0))
        self.assertTrue(np.all(cf_val_norm[:, 18] == 0.0))
        self.assertTrue(np.all(ctx_val_norm[:, 2] == 0.0))

        # Active dims must be strictly clipped to [-5, 5]
        self.assertLessEqual(float(np.max(cf_val_norm)), 5.0)
        self.assertGreaterEqual(float(np.min(cf_val_norm)), -5.0)
        self.assertLessEqual(float(np.max(ctx_val_norm)), 5.0)
        self.assertGreaterEqual(float(np.min(ctx_val_norm)), -5.0)
        self.assertAlmostEqual(float(cf_val_norm[0, 0]), 5.0, places=5)
        self.assertAlmostEqual(float(ctx_val_norm[0, 0]), -5.0, places=5)

    def test_snapshot_weight_capping(self) -> None:
        # snap_single has 1 high-cost sample (|dc|=50 -> clipped to 20)
        # snap_multi has 5 high-cost samples (each |dc|=20 -> total 100 -> capped to 20)
        # snap_small has 2 small samples (each |dc|=1 -> total 2 <= 20 and 2*log1p(1)=1.386 < log1p(20)=3.045)
        sids = ["snap_single"] + ["snap_multi"] * 5 + ["snap_small"] * 2
        dcs = np.array([-50.0, 20.0, -20.0, 20.0, -20.0, 20.0, -1.0, 1.0], dtype=np.float64)

        for scheme in ("clipped_linear", "log1p"):
            w = tr.compute_sample_weights(sids, dcs, scheme=scheme, cap_single=20.0)
            self.assertAlmostEqual(float(np.mean(w)), 1.0, places=5)
            w_single = float(w[0])
            w_multi_sum = float(np.sum(w[1:6]))
            w_small_sum = float(np.sum(w[6:8]))
            # Total weight of 5-sample noisy snapshot must equal 1-sample capped snapshot
            self.assertAlmostEqual(w_multi_sum, w_single, places=5)
            # Small snapshot total weight must be strictly less than capped snapshot
            self.assertLess(w_small_sum, w_single)
            # Each sample inside snap_multi should be 1/5 of w_single
            for i in range(1, 6):
                self.assertAlmostEqual(float(w[i]), w_single / 5.0, places=5)

    def test_json_export_and_pure_math_parity_all_models(self) -> None:
        rng = np.random.default_rng(77)
        cf_tr = rng.normal(size=(30, tr.CAND_DIM)).astype(np.float32)
        ctx_tr = rng.normal(size=(30, tr.CTX_DIM)).astype(np.float32)
        cf_tr[:, 6] = 0.0  # masked dim
        scaler = tr.FeatureScaler.fit(cf_tr, cf_tr + 0.1, ctx_tr)

        cf_test = rng.normal(scale=2.0, size=(15, tr.CAND_DIM)).astype(np.float32)
        ctx_test = rng.normal(scale=2.0, size=(15, tr.CTX_DIM)).astype(np.float32)

        for model_type in ("linear_diff", "siamese_mlp_16", "siamese_mlp_32_16"):
            tr.set_seed(123)
            model = tr.build_model(model_type, dropout=0.0)
            # Perturb weights so linear_diff isn't all zeros
            with torch.no_grad():
                for p in model.parameters():
                    p.normal_(0.0, 0.2)
            model.eval()

            exported = tr.export_model_to_json_dict(model, scaler, alpha=10.0)
            # Round-trip through JSON serialization
            reloaded = json.loads(json.dumps(exported))
            self.assertEqual(reloaded["schema_ver"], "postsim_v1")
            self.assertEqual(reloaded["model_type"], model_type)
            self.assertEqual(reloaded["cand_dim"], 39)
            self.assertEqual(reloaded["ctx_dim"], 12)
            self.assertEqual(len(reloaded["feat_mean"]), reloaded["input_dim"])
            self.assertEqual(len(reloaded["feat_std"]), reloaded["input_dim"])

            with torch.no_grad():
                t_cf = torch.from_numpy(scaler.transform_cand(cf_test))
                t_ctx = torch.from_numpy(scaler.transform_ctx(ctx_test))
                torch_out = model(t_cf, t_ctx).numpy()

            max_err = 0.0
            for i in range(len(cf_test)):
                j_out = tr.infer_from_json_dict(reloaded, cf_test[i].tolist(), ctx_test[i].tolist())
                err = abs(float(torch_out[i]) - j_out)
                max_err = max(max_err, err)

            self.assertLess(max_err, 1e-6, f"{model_type} JSON parity error too large: {max_err}")

    def test_exported_candidate_artifact_valid(self) -> None:
        self.assertTrue(CANDIDATE_JSON_PATH.exists(), f"Missing artifact: {CANDIDATE_JSON_PATH}")
        with open(CANDIDATE_JSON_PATH, "r", encoding="utf-8") as f:
            cand = json.load(f)

        self.assertEqual(cand["schema_ver"], "postsim_v1")
        self.assertIn(cand["model_type"], ("linear_diff", "siamese_mlp_16", "siamese_mlp_32_16"))
        self.assertEqual(cand["cand_dim"], 39)
        self.assertEqual(cand["ctx_dim"], 12)
        self.assertGreater(float(cand["alpha"]), 0.0)
        self.assertEqual(len(cand["feat_mean"]), cand["input_dim"])
        self.assertEqual(len(cand["feat_std"]), cand["input_dim"])

        # Run pure-math inference on real rows and check finite non-zero spread
        rows = tr.load_pairs(DATA_PATH)
        diffs = []
        for r in rows[:20]:
            fa = tr.infer_from_json_dict(cand, r["cf_a"], r["ctx_f"])
            fb = tr.infer_from_json_dict(cand, r["cf_b"], r["ctx_f"])
            self.assertTrue(math.isfinite(fa) and math.isfinite(fb))
            diffs.append(fb - fa)
        self.assertGreater(max(abs(d) for d in diffs), 1e-4)


if __name__ == "__main__":
    unittest.main(verbosity=2)
