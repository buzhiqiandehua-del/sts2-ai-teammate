#!/usr/bin/env python3
"""
v1.6.2 Route B: Physically Constrained Pairwise Residual Reranker Trainer (postsim_v2, 47-dim).

Extracted and generalized from scratch/exp_v13/phase3_constrained/run_phase3a_bis.py:
  - No hardcoded legacy 14-flip / +51.0 HP assertions.
  - Solves exact float64 box-constrained Residual Bradley-Terry convex objective via
    Spectral Projected Gradient (Barzilai-Borwein + non-monotone Armijo backtracking),
    asserting KKT infinity-norm residual < 1e-7.
  - Enforces 47-dim physical monotonic sign bounds including all 8 postsim_v2 features:
      * effective_block_ratio (39)          >= 0
      * overblock_waste_norm (40)           <= 0
      * self_vulnerable_incoming_risk (41)  <= 0
      * artifact_wasted_debuff_cnt (43)     <= 0
      * enrage_triggered_str_gain (44)      <= 0
      * teammate_lethal_saved_flag (46)     >= 0
    plus core v1 bounds:
      * post_block / effective_block (0)    >= 0
      * self_net_loss (4)                   <= 0
      * overblock_excess (20)               <= 0
      * enemy_dmg_total_norm (26)           >= 0
      * added_vuln_cnt (28)                 >= 0
      * added_weak_cnt (29)                 >= 0
      * added_poison_cum (30)               >= 0
  - Evaluates 5-fold Balanced GroupKFold OOF with ShouldBlockPureOverblockOverride parity.
  - Exports PairwiseReranker5_315-loadable JSON (schema_ver="postsim_v2", model_type="linear_diff", 47 dims).
"""

from __future__ import annotations

import argparse
import json
import math
import random
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple

import numpy as np

SCHEMA_VER = "postsim_v2"
CAND_DIM = 47
CTX_DIM = 12
CLIP_VAL = 5.0
STD_EPS = 1e-4
CF_L1_EPS = 1e-6

CAND_FEATURE_NAMES: List[str] = [
    "post_block", "post_energy", "post_hand_n", "cards_played", "self_net_loss",
    "self_hp_loss_cards", "thorns_self_dmg", "str_delta", "dex_delta", "foc_delta",
    "osty_hp_post", "stars_post", "orb_count_post", "orb_passive_val",
    "power_invest_val", "next_turn_block", "next_turn_energy", "next_turn_draw",
    "potions_used", "potion_opp_cost", "overblock_excess",
    "board_cleared", "rem_enemies_alive", "rem_enemy_total_hp_norm",
    "rem_enemy_min_hp_norm", "rem_enemy_total_block_norm", "enemy_dmg_total_norm",
    "kills", "added_vuln_cnt", "added_weak_cnt", "added_poison_cum",
    "added_doom_total", "stunned_cnt", "remaining_incoming_raw_norm",
    "ally_max_net_loss_norm", "ally_lethal_threat_any", "ally_mean_block_post_norm",
    "team_block_gained_norm", "shared_debuff_burst_potential",
    "effective_block_ratio", "overblock_waste_norm", "self_vulnerable_incoming_risk",
    "multi_hit_incoming_ratio", "artifact_wasted_debuff_cnt", "enrage_triggered_str_gain",
    "unspent_energy_ratio", "teammate_lethal_saved_flag",
]
assert len(CAND_FEATURE_NAMES) == CAND_DIM


class FeatureScaler:
    """Pure NumPy feature standardizer matching PairwiseReranker5_315.cs."""

    def __init__(self) -> None:
        self.cand_mean: np.ndarray = np.zeros(CAND_DIM, dtype=np.float32)
        self.cand_std: np.ndarray = np.ones(CAND_DIM, dtype=np.float32)
        self.ctx_mean: np.ndarray = np.zeros(CTX_DIM, dtype=np.float32)
        self.ctx_std: np.ndarray = np.ones(CTX_DIM, dtype=np.float32)

    def fit(self, cf_a: np.ndarray, cf_b: np.ndarray, ctx: np.ndarray) -> "FeatureScaler":
        all_cf = np.concatenate([cf_a, cf_b], axis=0).astype(np.float64)
        self.cand_mean = np.mean(all_cf, axis=0).astype(np.float32)
        self.cand_std = np.std(all_cf, axis=0).astype(np.float32)
        self.ctx_mean = np.mean(ctx.astype(np.float64), axis=0).astype(np.float32)
        self.ctx_std = np.std(ctx.astype(np.float64), axis=0).astype(np.float32)
        return self

    def transform_cand(self, cf: np.ndarray) -> np.ndarray:
        out = np.zeros_like(cf, dtype=np.float32)
        valid = self.cand_std >= STD_EPS
        out[:, valid] = (cf[:, valid] - self.cand_mean[valid]) / self.cand_std[valid]
        return np.clip(out, -CLIP_VAL, CLIP_VAL)


def load_pairs(jsonl_path: str | Path) -> List[Dict[str, Any]]:
    rows: List[Dict[str, Any]] = []
    with open(jsonl_path, "r", encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            r = json.loads(line)
            assert len(r["cf_a"]) == CAND_DIM, f"Expected {CAND_DIM} cf_a dims"
            assert len(r["cf_b"]) == CAND_DIM, f"Expected {CAND_DIM} cf_b dims"
            assert len(r["ctx_f"]) == CTX_DIM, f"Expected {CTX_DIM} ctx_f dims"
            rows.append(r)
    return rows


def split_distinguishable(rows: Sequence[Dict[str, Any]], eps: float = CF_L1_EPS) -> Tuple[List[int], List[int]]:
    dist_idx: List[int] = []
    indist_idx: List[int] = []
    for i, r in enumerate(rows):
        l1 = float(r.get("cf_l1_diff", np.sum(np.abs(np.array(r["cf_b"]) - np.array(r["cf_a"])))))
        if l1 > eps:
            dist_idx.append(i)
        else:
            indist_idx.append(i)
    return dist_idx, indist_idx


def assign_all_rows_to_folds(
    rows: Sequence[Dict[str, Any]],
    dist_idx: Sequence[int],
    n_splits: int = 5,
    seed: int = 42,
) -> np.ndarray:
    groups: Dict[str, List[int]] = {}
    for idx in dist_idx:
        groups.setdefault(str(rows[idx]["snapshot_id"]), []).append(idx)
    rng = random.Random(seed)
    gstats = []
    for sid in sorted(groups.keys()):
        idxs = groups[sid]
        n_pos = sum(1 for i in idxs if float(rows[i]["delta_cost"]) < 0.0)
        gstats.append((sid, idxs, len(idxs), n_pos, len(idxs) - n_pos, rng.random()))
    gstats.sort(key=lambda x: (-x[2], -abs(x[3] - x[4]), x[5]))

    fold_n = [0] * n_splits
    fold_pos = [0] * n_splits
    snap_to_fold: Dict[str, int] = {}
    for sid, _, n, n_pos, _, _ in gstats:
        best_f = min(range(n_splits), key=lambda f: (fold_n[f], fold_pos[f]))
        snap_to_fold[sid] = best_f
        fold_n[best_f] += n
        fold_pos[best_f] += n_pos

    fold_ids = np.zeros(len(rows), dtype=np.int64)
    for i, r in enumerate(rows):
        sid = str(r["snapshot_id"])
        fold_ids[i] = snap_to_fold.get(sid, i % n_splits)
    return fold_ids


def compute_sample_weights(
    snapshot_ids: Sequence[str],
    delta_costs: np.ndarray,
    scheme: str = "log1p",
    cap_single: float = 20.0,
) -> np.ndarray:
    abs_dc = np.abs(np.asarray(delta_costs, dtype=np.float64))
    if scheme == "clipped_linear":
        w = np.minimum(abs_dc, cap_single)
        snap_cap = float(cap_single)
    elif scheme == "log1p":
        w = np.log1p(abs_dc)
        snap_cap = float(math.log1p(cap_single))
    else:
        raise ValueError(f"Unknown weight scheme: {scheme}")
    by_snap: Dict[str, List[int]] = {}
    for i, sid in enumerate(snapshot_ids):
        by_snap.setdefault(sid, []).append(i)
    w_capped = w.copy()
    for idxs in by_snap.values():
        s = float(np.sum(w_capped[idxs]))
        if s > snap_cap and s > 0.0:
            w_capped[idxs] *= (snap_cap / s)
    mean_w = float(np.mean(w_capped)) if len(w_capped) > 0 else 1.0
    return w_capped / mean_w if mean_w > 0.0 else w_capped


def compute_node_non_block_utility_value(cf: Sequence[float]) -> float:
    """Mirrors CombatCrossAttnReranker5_226.ComputeNodeNonBlockUtilityValue."""
    team_block_gained = float(cf[37]) * 30.0
    added_weak_cnt = float(cf[29]) * 3.0
    added_vuln_cnt = float(cf[28]) * 3.0
    power_invest_val = float(cf[14]) * 50.0
    next_turn_energy = float(cf[16]) * 5.0
    next_turn_draw = float(cf[17]) * 5.0
    next_turn_block = float(cf[15]) * 30.0
    return (
        team_block_gained * 1.45
        + added_weak_cnt * 15.0
        + added_vuln_cnt * 6.0
        + power_invest_val
        + next_turn_energy * 4.0
        + next_turn_draw * 3.0
        + next_turn_block * 0.9
    )


def should_block_pure_overblock_override(
    cf_a: Sequence[float],
    cf_b: Sequence[float],
) -> bool:
    """Mirrors CombatCrossAttnReranker5_226.ShouldBlockPureOverblockOverride."""
    top0_net = float(cf_a[4]) * 50.0
    cand_net = float(cf_b[4]) * 50.0
    if top0_net > 0.01 or cand_net > 0.01:
        return False

    top0_dmg = float(cf_a[26]) * 100.0
    cand_dmg = float(cf_b[26]) * 100.0
    if cand_dmg > top0_dmg + 0.01:
        return False

    top0_kills = int(round(float(cf_a[27]) * 3.0))
    cand_kills = int(round(float(cf_b[27]) * 3.0))
    if cand_kills > top0_kills:
        return False

    top0_util = compute_node_non_block_utility_value(cf_a)
    cand_util = compute_node_non_block_utility_value(cf_b)
    if cand_util > top0_util + 0.01:
        return False

    top0_strictly_better = (
        (top0_dmg > cand_dmg + 0.01)
        or (top0_kills > cand_kills)
        or (top0_util > cand_util + 0.01)
    )
    top0_blk = int(round(float(cf_a[0]) * 40.0))
    cand_blk = int(round(float(cf_b[0]) * 40.0))
    return bool(top0_strictly_better and (cand_blk > top0_blk))


BOUND_PROFILES = ("v1_legacy", "v2a_potion_hp", "v2b_full_phys")


def build_c1_v2_bounds(profile: str = "v1_legacy") -> Tuple[np.ndarray, np.ndarray]:
    """Build 47-dim physical monotonic sign bounds for postsim_v2."""
    if profile not in BOUND_PROFILES:
        raise ValueError(f"Unknown bound profile: {profile!r}, expected one of {BOUND_PROFILES}")
    lb = np.full(CAND_DIM, -np.inf, dtype=np.float64)
    ub = np.full(CAND_DIM, np.inf, dtype=np.float64)
    # Core v1 physical monotonicity (v1_legacy)
    lb[0] = 0.0    # post_block >= 0
    ub[4] = 0.0    # self_net_loss <= 0
    ub[20] = 0.0   # overblock_excess <= 0
    lb[26] = 0.0   # enemy_dmg_total_norm >= 0
    lb[28] = 0.0   # added_vuln_cnt >= 0
    lb[29] = 0.0   # added_weak_cnt >= 0
    lb[30] = 0.0   # added_poison_cum >= 0
    # postsim_v2 (indices 39..46) physical monotonicity
    lb[39] = 0.0   # effective_block_ratio >= 0
    ub[40] = 0.0   # overblock_waste_norm <= 0
    ub[41] = 0.0   # self_vulnerable_incoming_risk <= 0
    ub[43] = 0.0   # artifact_wasted_debuff_cnt <= 0
    ub[44] = 0.0   # enrage_triggered_str_gain <= 0
    lb[46] = 0.0   # teammate_lethal_saved_flag >= 0

    if profile in ("v2a_potion_hp", "v2b_full_phys"):
        ub[18] = 0.0   # potions_used <= 0
        ub[19] = 0.0   # potion_opp_cost <= 0
        ub[23] = 0.0   # rem_enemy_total_hp_norm <= 0
        ub[24] = 0.0   # rem_enemy_min_hp_norm <= 0

    if profile == "v2b_full_phys":
        ub[22] = 0.0   # rem_enemies_alive <= 0
        lb[27] = 0.0   # kills >= 0
        lb[31] = 0.0   # added_doom_total >= 0
        lb[32] = 0.0   # stunned_cnt >= 0
        ub[33] = 0.0   # remaining_incoming_raw_norm <= 0
        ub[34] = 0.0   # ally_max_net_loss_norm <= 0
        lb[37] = 0.0   # team_block_gained_norm >= 0

    return lb, ub


def solve_box_constrained_bt(
    dx: np.ndarray,
    anchor_diff: np.ndarray,
    y: np.ndarray,
    sample_weights: np.ndarray,
    lb: np.ndarray,
    ub: np.ndarray,
    l2_reg: float = 0.8,
    alpha_train: float = 10.0,
    temperature: float = 5.0,
    max_iter: int = 2000,
    tol: float = 1e-10,
) -> Tuple[np.ndarray, float, int]:
    """
    Solve strictly convex box-constrained Residual Bradley-Terry objective:
      min_{lb <= w <= ub} mean_i( sw_i * softplus((1 - 2*y_i) * z_i) ) + 0.5 * l2_reg * ||w||^2
    where z_i = (anchor_diff_i + alpha_train * (dx_i @ w)) / temperature.
    """
    dx64 = np.asarray(dx, dtype=np.float64)
    anc64 = np.asarray(anchor_diff, dtype=np.float64)
    y64 = np.asarray(y, dtype=np.float64)
    sw64 = np.asarray(sample_weights, dtype=np.float64)
    lb64 = np.asarray(lb, dtype=np.float64)
    ub64 = np.asarray(ub, dtype=np.float64)

    n, d = dx64.shape
    s = 1.0 - 2.0 * y64
    scale = float(alpha_train) / float(temperature)
    inv_t = 1.0 / float(temperature)

    def eval_obj_grad(w_vec: np.ndarray) -> Tuple[float, np.ndarray]:
        z = anc64 * inv_t + scale * (dx64 @ w_vec)
        t = s * z
        sp = np.logaddexp(0.0, t)
        obj = float(np.mean(sw64 * sp)) + 0.5 * l2_reg * float(np.dot(w_vec, w_vec))
        sig = np.where(t >= 0.0, 1.0 / (1.0 + np.exp(-t)), np.exp(t) / (1.0 + np.exp(t)))
        coeff = (sw64 * sig * s) * (scale / n)
        grad = dx64.T @ coeff + l2_reg * w_vec
        return obj, grad

    w = np.clip(np.zeros(d, dtype=np.float64), lb64, ub64)
    obj, grad = eval_obj_grad(w)
    f_hist: List[float] = [obj]
    m_mem = 10
    gamma = 1e-4
    alpha_bb = 1.0

    kkt_res = float(np.max(np.abs(w - np.clip(w - grad, lb64, ub64))))
    it = 0
    for it in range(1, max_iter + 1):
        kkt_res = float(np.max(np.abs(w - np.clip(w - grad, lb64, ub64))))
        if kkt_res < tol:
            break

        d_dir = np.clip(w - alpha_bb * grad, lb64, ub64) - w
        g_dot_d = float(np.dot(grad, d_dir))
        if g_dot_d >= 0.0:
            d_dir = np.clip(w - grad, lb64, ub64) - w
            g_dot_d = float(np.dot(grad, d_dir))

        f_ref = max(f_hist[-m_mem:])
        lam = 1.0
        w_new = w + d_dir
        obj_new, grad_new = eval_obj_grad(w_new)
        while obj_new > f_ref + gamma * lam * g_dot_d and lam > 1e-12:
            lam *= 0.5
            w_new = w + lam * d_dir
            obj_new, grad_new = eval_obj_grad(w_new)

        s_vec = w_new - w
        y_vec = grad_new - grad
        sy = float(np.dot(s_vec, y_vec))
        ss = float(np.dot(s_vec, s_vec))
        if sy > 1e-16 and ss > 0.0:
            alpha_bb = float(np.clip(ss / sy, 1e-6, 1e6))
        else:
            alpha_bb = 1.0

        w = w_new
        obj = obj_new
        grad = grad_new
        f_hist.append(obj)

    kkt_res = float(np.max(np.abs(w - np.clip(w - grad, lb64, ub64))))
    assert kkt_res < 1e-7, f"SPG failed KKT check: kkt_res={kkt_res:.3e}"
    assert np.all(w >= lb64 - 1e-12) and np.all(w <= ub64 + 1e-12), "Box bounds violated!"
    return w, kkt_res, it


def evaluate_oof(
    cfa_raw: np.ndarray,
    cfb_raw: np.ndarray,
    anchor_diff: np.ndarray,
    scaled_f_diff: np.ndarray,
    dc: np.ndarray,
    fold_ids: np.ndarray,
    apply_overblock_gate: bool = True,
    n_splits: int = 5,
) -> Dict[str, Any]:
    n = len(dc)
    y_true = dc < 0.0
    flipped = (anchor_diff + scaled_f_diff) > 0.0
    blocked = 0
    if apply_overblock_gate:
        for i in range(n):
            if flipped[i] and should_block_pure_overblock_override(cfa_raw[i], cfb_raw[i]):
                flipped[i] = False
                blocked += 1

    n_flipped = int(np.sum(flipped))
    net_hp_saved = float(np.sum(-dc[flipped])) if n_flipped > 0 else 0.0
    n_true = int(np.sum(flipped & y_true)) if n_flipped > 0 else 0
    max_single_flip_loss = (
        round(max(0.0, float(np.max(dc[flipped]))), 2) if n_flipped > 0 else 0.0
    )
    per_fold = []
    pos_folds = 0
    for f in range(n_splits):
        mf = (fold_ids == f) & flipped
        saved_f = float(np.sum(-dc[mf])) if np.any(mf) else 0.0
        per_fold.append(round(saved_f, 2))
        if saved_f > 0.0:
            pos_folds += 1
    worst_fold_saved = round(min(per_fold), 2) if per_fold else 0.0
    return {
        "n_pairs": n,
        "n_flipped": n_flipped,
        "blocked_by_overblock_guard": blocked,
        "net_hp_saved": round(net_hp_saved, 2),
        "flip_rate": round(n_flipped / n, 4) if n > 0 else 0.0,
        "flip_precision": round(n_true / n_flipped, 4) if n_flipped > 0 else 0.0,
        "decision_acc": round(float(np.mean(flipped == y_true)), 4) if n > 0 else 0.0,
        "pos_folds": pos_folds,
        "worst_fold_saved": worst_fold_saved,
        "max_single_flip_loss": max_single_flip_loss,
        "per_fold_saved": per_fold,
    }


def collect_guarded_flips(
    sids: Sequence[str],
    cfa_raw: np.ndarray,
    cfb_raw: np.ndarray,
    anchor_diff: np.ndarray,
    scaled_f_diff: np.ndarray,
    dc: np.ndarray,
    fold_ids: np.ndarray,
    oof_contribs: np.ndarray,
) -> List[Dict[str, Any]]:
    """Collect all oof_with_guard flipped samples sorted by hp_saved ascending."""
    flips: List[Dict[str, Any]] = []
    for i in range(len(dc)):
        if (anchor_diff[i] + scaled_f_diff[i]) <= 0.0:
            continue
        if should_block_pure_overblock_override(cfa_raw[i], cfb_raw[i]):
            continue
        contribs = oof_contribs[i]
        top3_idx = np.argsort(-np.abs(contribs))[:3]
        top3 = [
            {
                "feature": CAND_FEATURE_NAMES[int(j)],
                "contrib": round(float(contribs[int(j)]), 4),
            }
            for j in top3_idx
        ]
        flips.append({
            "fold": int(fold_ids[i]),
            "snapshot_id": str(sids[i]),
            "delta_cost": round(float(dc[i]), 4),
            "hp_saved": round(float(-dc[i]), 4),
            "anchor_diff": round(float(anchor_diff[i]), 4),
            "scaled_f_diff": round(float(scaled_f_diff[i]), 4),
            "top3_features": top3,
        })
    flips.sort(key=lambda item: (item["hp_saved"], item["snapshot_id"]))
    return flips


def export_constrained_v2_json(
    scaler: FeatureScaler,
    weights: np.ndarray,
    alpha: float,
    meta: Dict[str, Any],
) -> Dict[str, Any]:
    """Export PairwiseReranker5_315-compatible postsim_v2 JSON (47 dims)."""
    assert len(weights) == CAND_DIM
    assert len(scaler.cand_mean) == CAND_DIM
    assert len(scaler.cand_std) == CAND_DIM
    return {
        "schema_ver": SCHEMA_VER,
        "model_type": "linear_diff",
        "cand_dim": CAND_DIM,
        "ctx_dim": CTX_DIM,
        "clip_val": CLIP_VAL,
        "std_eps": STD_EPS,
        "alpha": float(alpha),
        "cand_feature_names": list(CAND_FEATURE_NAMES),
        "cand_mean": [round(float(x), 6) for x in scaler.cand_mean],
        "cand_std": [round(float(x), 6) for x in scaler.cand_std],
        "weights": [round(float(x), 6) for x in weights],
        "training_meta": meta,
    }


def train_and_export(
    rows: Sequence[Dict[str, Any]],
    out_json: Optional[Path],
    report_json: Optional[Path] = None,
    l2_reg: float = 0.8,
    alpha_train: float = 10.0,
    temperature: float = 5.0,
    weight_scheme: str = "log1p",
    n_splits: int = 5,
    seed: int = 42,
    bound_profile: str = "v2b_full_phys",
    dump_flips_json: Optional[Path] = None,
) -> Dict[str, Any]:
    dist_idx, indist_idx = split_distinguishable(rows, eps=CF_L1_EPS)
    dist_rows = [rows[i] for i in dist_idx]
    if len(dist_rows) < n_splits:
        raise ValueError(f"Need at least {n_splits} distinguishable pairs, got {len(dist_rows)}")

    unique_snaps = len(set(str(r["snapshot_id"]) for r in dist_rows))
    eff_splits = min(n_splits, unique_snaps)
    fold_ids_all = assign_all_rows_to_folds(rows, dist_idx, n_splits=eff_splits, seed=seed)
    fold_ids_dist = fold_ids_all[dist_idx]

    sids = [str(r["snapshot_id"]) for r in dist_rows]
    cfa = np.array([r["cf_a"] for r in dist_rows], dtype=np.float64)
    cfb = np.array([r["cf_b"] for r in dist_rows], dtype=np.float64)
    ctx = np.array([r["ctx_f"] for r in dist_rows], dtype=np.float64)
    dc = np.array([float(r["delta_cost"]) for r in dist_rows], dtype=np.float64)
    y = (dc < 0.0).astype(np.float64)
    anchor_diff = np.array(
        [-float(r.get("margin", float(r["base_score_a"]) - float(r["base_score_b"]))) for r in dist_rows],
        dtype=np.float64,
    )

    lb, ub = build_c1_v2_bounds(profile=bound_profile)
    oof_raw = np.zeros(len(dist_rows), dtype=np.float64)
    oof_contribs = np.zeros((len(dist_rows), CAND_DIM), dtype=np.float64)
    max_kkt = 0.0
    for f in range(eff_splits):
        tr_mask = fold_ids_dist != f
        va_mask = fold_ids_dist == f
        scaler_f = FeatureScaler().fit(cfa[tr_mask].astype(np.float32), cfb[tr_mask].astype(np.float32), ctx[tr_mask].astype(np.float32))
        dx_tr = scaler_f.transform_cand(cfb[tr_mask].astype(np.float32)).astype(np.float64) - scaler_f.transform_cand(cfa[tr_mask].astype(np.float32)).astype(np.float64)
        dx_va = scaler_f.transform_cand(cfb[va_mask].astype(np.float32)).astype(np.float64) - scaler_f.transform_cand(cfa[va_mask].astype(np.float32)).astype(np.float64)
        sw_tr = compute_sample_weights([sids[i] for i in np.where(tr_mask)[0]], dc[tr_mask], scheme=weight_scheme)
        w_f, kkt_f, _ = solve_box_constrained_bt(
            dx=dx_tr,
            anchor_diff=anchor_diff[tr_mask],
            y=y[tr_mask],
            sample_weights=sw_tr,
            lb=lb,
            ub=ub,
            l2_reg=l2_reg,
            alpha_train=alpha_train,
            temperature=temperature,
        )
        max_kkt = max(max_kkt, kkt_f)
        oof_raw[va_mask] = dx_va @ w_f
        oof_contribs[va_mask] = alpha_train * (dx_va * w_f[None, :])

    scaled_f_diff = alpha_train * oof_raw
    oof_no_guard = evaluate_oof(cfa, cfb, anchor_diff, scaled_f_diff, dc, fold_ids_dist, apply_overblock_gate=False, n_splits=eff_splits)
    oof_with_guard = evaluate_oof(cfa, cfb, anchor_diff, scaled_f_diff, dc, fold_ids_dist, apply_overblock_gate=True, n_splits=eff_splits)

    if dump_flips_json is not None:
        flips = collect_guarded_flips(
            sids=sids,
            cfa_raw=cfa,
            cfb_raw=cfb,
            anchor_diff=anchor_diff,
            scaled_f_diff=scaled_f_diff,
            dc=dc,
            fold_ids=fold_ids_dist,
            oof_contribs=oof_contribs,
        )
        dump_flips_json.parent.mkdir(parents=True, exist_ok=True)
        dump_flips_json.write_text(json.dumps(flips, indent=2), encoding="utf-8")

    # Full-data fit
    full_scaler = FeatureScaler().fit(cfa.astype(np.float32), cfb.astype(np.float32), ctx.astype(np.float32))
    dx_full = full_scaler.transform_cand(cfb.astype(np.float32)).astype(np.float64) - full_scaler.transform_cand(cfa.astype(np.float32)).astype(np.float64)
    sw_full = compute_sample_weights(sids, dc, scheme=weight_scheme)
    w_full, kkt_full, iters_full = solve_box_constrained_bt(
        dx=dx_full,
        anchor_diff=anchor_diff,
        y=y,
        sample_weights=sw_full,
        lb=lb,
        ub=ub,
        l2_reg=l2_reg,
        alpha_train=alpha_train,
        temperature=temperature,
    )

    payload = export_constrained_v2_json(
        scaler=full_scaler,
        weights=w_full,
        alpha=alpha_train,
        meta={
            "trainer": "train_pairwise_reranker_constrained_v2",
            "bound_profile": bound_profile,
            "l2_reg": l2_reg,
            "alpha_train": alpha_train,
            "temperature": temperature,
            "weight_scheme": weight_scheme,
            "seed": seed,
            "n_train_distinguishable": len(dist_idx),
            "n_excluded_indistinguishable": len(indist_idx),
            "unique_snapshots": unique_snaps,
            "max_fold_kkt": max_kkt,
            "full_fit_kkt": kkt_full,
            "full_fit_iters": iters_full,
            "oof_no_guard": oof_no_guard,
            "oof_with_guard": oof_with_guard,
        },
    )
    if out_json is not None:
        out_json.parent.mkdir(parents=True, exist_ok=True)
        out_json.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    if report_json is not None:
        report_json.parent.mkdir(parents=True, exist_ok=True)
        report_json.write_text(json.dumps(payload["training_meta"], indent=2), encoding="utf-8")
    return payload


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="Train 47-dim physically constrained postsim_v2 Pairwise Reranker")
    ap.add_argument("--data", required=True, help="Path to postsim_v2 clean_pairs JSONL")
    ap.add_argument("--out-json", required=True, help="Output path for PairwiseReranker5_315 JSON weights")
    ap.add_argument("--report-json", default=None, help="Optional output path for CV report JSON")
    ap.add_argument("--dump-flips-json", default=None, help="Optional output path for oof_with_guard flip attribution JSON")
    ap.add_argument("--bound-profile", choices=list(BOUND_PROFILES), default="v2b_full_phys")
    ap.add_argument("--l2-reg", type=float, default=0.8)
    ap.add_argument("--alpha-train", type=float, default=10.0)
    ap.add_argument("--temperature", type=float, default=5.0)
    ap.add_argument("--weight-scheme", choices=["log1p", "clipped_linear"], default="log1p")
    ap.add_argument("--n-splits", type=int, default=5)
    ap.add_argument("--seed", type=int, default=42)
    args = ap.parse_args(argv)

    rows = load_pairs(args.data)
    payload = train_and_export(
        rows=rows,
        out_json=Path(args.out_json),
        report_json=Path(args.report_json) if args.report_json else None,
        l2_reg=args.l2_reg,
        alpha_train=args.alpha_train,
        temperature=args.temperature,
        weight_scheme=args.weight_scheme,
        n_splits=args.n_splits,
        seed=args.seed,
        bound_profile=args.bound_profile,
        dump_flips_json=Path(args.dump_flips_json) if args.dump_flips_json else None,
    )
    meta = payload["training_meta"]
    print(f"[constrained-v2] exported -> {args.out_json}")
    print(f"[constrained-v2] OOF (with overblock guard): {meta['oof_with_guard']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
