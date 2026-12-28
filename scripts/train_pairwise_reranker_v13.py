#!/usr/bin/env python3
"""
Phase 3A: Offline Pairwise Residual Reranker Training & 5-Fold GroupKFold CV (v1.3).

Strictly offline:
  - Reads clean_pairs_v13.jsonl (175 clean pairs across 81 snapshots).
  - Filters cf_l1_diff <= 1e-6 for training; evaluates both All-175 and Distinguishable-168 OOF.
  - Uses leak-free 5-fold Balanced/Stratified GroupKFold by snapshot_id.
  - Fits feature standardization (mean/std, std < 1e-4 masked to 0, clipped to [-5, 5]) strictly
    inside each train fold.
  - Applies per-sample cost weighting with per-snapshot weight capping.
  - Compares Model A (Linear-Diff), Model B (Compact Siamese MLP-16), and Model C (Siamese MLP-32-16)
    under Residual Pairwise Bradley-Terry Loss and Pure Pairwise Loss + Inner-CV Alpha Search.
  - Exports the best candidate model to pure C# 5 friendly JSON (schema_ver="postsim_v1").
"""

from __future__ import annotations

import argparse
import json
import math
import os
import random
from dataclasses import dataclass, asdict
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

SCHEMA_VER = "postsim_v2"
CAND_DIM = 47
CTX_DIM = 12
CLIP_VAL = 5.0
STD_EPS = 1e-4
CF_L1_EPS = 1e-6

# Exact feature names from src/PostSimCandidateFeatures5_313.cs
CAND_FEATURE_NAMES: List[str] = [
    # (a1) Self post-sim (14)
    "post_block",
    "post_energy",
    "post_hand_n",
    "cards_played",
    "self_net_loss",
    "self_hp_loss_cards",
    "thorns_self_dmg",
    "str_delta",
    "dex_delta",
    "foc_delta",
    "osty_hp_post",
    "stars_post",
    "orb_count_post",
    "orb_passive_val",
    # (a2) Cross-turn & resources (7)
    "power_invest_val",
    "next_turn_block",
    "next_turn_energy",
    "next_turn_draw",
    "potions_used",
    "potion_opp_cost",
    "overblock_excess",
    # (a3) Enemy post-sim (13)
    "board_cleared",
    "rem_enemies_alive",
    "rem_enemy_total_hp_norm",
    "rem_enemy_min_hp_norm",
    "rem_enemy_total_block_norm",
    "enemy_dmg_total_norm",
    "kills",
    "added_vuln_cnt",
    "added_weak_cnt",
    "added_poison_cum",
    "added_doom_total",
    "stunned_cnt",
    "remaining_incoming_raw_norm",
    # (a4) Multiplayer coop post-sim (5)
    "ally_max_net_loss_norm",
    "ally_lethal_threat_any",
    "ally_mean_block_post_norm",
    "team_block_gained_norm",
    "shared_debuff_burst_potential",
    # (a5) v1.6.2 postsim_v2 tactical & anti-trap post-sim (8)
    "effective_block_ratio",
    "overblock_waste_norm",
    "self_vulnerable_incoming_risk",
    "multi_hit_incoming_ratio",
    "artifact_wasted_debuff_cnt",
    "enrage_triggered_str_gain",
    "unspent_energy_ratio",
    "teammate_lethal_saved_flag",
]

CTX_FEATURE_NAMES: List[str] = [
    "self_hp_ratio",
    "round_norm",
    "party_size_norm",
    "alive_allies_norm",
    "is_elite_or_boss",
    "act_norm",
    "char_ironclad",
    "char_silent",
    "char_defect",
    "char_necrobinder",
    "char_regent",
    "char_fool",
]

assert len(CAND_FEATURE_NAMES) == CAND_DIM
assert len(CTX_FEATURE_NAMES) == CTX_DIM


def set_seed(seed: int) -> None:
    random.seed(seed)
    np.random.seed(seed)
    torch.manual_seed(seed)


# ---------------------------------------------------------------------------
# Data Loading & Preprocessing
# ---------------------------------------------------------------------------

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


def split_distinguishable(
    rows: Sequence[Dict[str, Any]], eps: float = CF_L1_EPS
) -> Tuple[List[int], List[int]]:
    """Return (distinguishable_indices, indistinguishable_indices)."""
    dist_idx: List[int] = []
    indist_idx: List[int] = []
    for i, r in enumerate(rows):
        l1 = float(r.get("cf_l1_diff", np.sum(np.abs(np.array(r["cf_b"]) - np.array(r["cf_a"])))))
        if l1 > eps:
            dist_idx.append(i)
        else:
            indist_idx.append(i)
    return dist_idx, indist_idx


def make_balanced_group_kfold(
    snapshot_ids: Sequence[str],
    labels: Sequence[int],
    n_splits: int = 5,
    seed: int = 42,
) -> np.ndarray:
    """
    Deterministic Balanced/Stratified GroupKFold by snapshot_id.

    Guarantees:
      1. Every sample with the same snapshot_id is placed in the same fold (zero leakage).
      2. Fold total counts and positive/negative class counts are balanced across all folds.
    Returns an int array of fold assignments in [0, n_splits - 1].
    """
    assert len(snapshot_ids) == len(labels)
    groups: Dict[str, List[int]] = {}
    for idx, sid in enumerate(snapshot_ids):
        groups.setdefault(sid, []).append(idx)

    # Compute per-group stats
    group_stats = []
    rng = random.Random(seed)
    for sid in sorted(groups.keys()):
        idxs = groups[sid]
        n = len(idxs)
        n_pos = sum(1 for i in idxs if labels[i] == 1)
        n_neg = n - n_pos
        # Deterministic tie-breaker jitter
        tie = rng.random()
        group_stats.append((sid, idxs, n, n_pos, n_neg, tie))

    # Sort largest groups first, then most imbalanced groups first
    group_stats.sort(key=lambda x: (-x[2], -abs(x[3] - x[4]), x[5]))

    total_n = len(snapshot_ids)
    total_pos = sum(1 for y in labels if y == 1)
    total_neg = total_n - total_pos
    target_n = total_n / n_splits
    target_pos = total_pos / n_splits
    target_neg = total_neg / n_splits

    fold_n = [0] * n_splits
    fold_pos = [0] * n_splits
    fold_neg = [0] * n_splits
    fold_ids = np.full(len(snapshot_ids), -1, dtype=np.int64)

    for sid, idxs, n, n_pos, n_neg, _ in group_stats:
        best_f = 0
        best_cost = float("inf")
        for f in range(n_splits):
            # Exact change in total squared deviation across all folds when adding this group to fold f
            d_cn = (fold_n[f] + n - target_n) ** 2 - (fold_n[f] - target_n) ** 2
            d_cp = (fold_pos[f] + n_pos - target_pos) ** 2 - (fold_pos[f] - target_pos) ** 2
            d_cg = (fold_neg[f] + n_neg - target_neg) ** 2 - (fold_neg[f] - target_neg) ** 2
            cost = 2.0 * d_cn + 1.5 * d_cp + 1.5 * d_cg + 0.01 * fold_n[f]
            if cost < best_cost:
                best_cost = cost
                best_f = f
        fold_n[best_f] += n
        fold_pos[best_f] += n_pos
        fold_neg[best_f] += n_neg
        for i in idxs:
            fold_ids[i] = best_f

    assert np.all(fold_ids >= 0)
    assert all(c > 0 for c in fold_n), f"Empty fold detected: {fold_n}"
    return fold_ids


def compute_sample_weights(
    snapshot_ids: Sequence[str],
    delta_costs: np.ndarray,
    scheme: str = "clipped_linear",
    cap_single: float = 20.0,
) -> np.ndarray:
    """
    Compute per-sample training weights with per-snapshot total weight cap.

    Schemes:
      - 'clipped_linear': w_raw = min(|delta_cost|, cap_single), snapshot total capped at cap_single.
      - 'log1p': w_raw = log1p(|delta_cost|), snapshot total capped at log1p(cap_single).
    Finally normalizes weights to have mean = 1.0 over the supplied set.
    """
    abs_dc = np.abs(np.asarray(delta_costs, dtype=np.float64))
    if scheme == "clipped_linear":
        w = np.minimum(abs_dc, cap_single)
        snap_cap = float(cap_single)
    elif scheme == "log1p":
        w = np.log1p(abs_dc)
        snap_cap = float(math.log1p(cap_single))
    else:
        raise ValueError(f"Unknown weight scheme: {scheme}")

    # Cap total weight per snapshot_id
    by_snap: Dict[str, List[int]] = {}
    for i, sid in enumerate(snapshot_ids):
        by_snap.setdefault(sid, []).append(i)

    w_capped = w.copy()
    for sid, idxs in by_snap.items():
        s = float(np.sum(w_capped[idxs]))
        if s > snap_cap and s > 0.0:
            scale = snap_cap / s
            w_capped[idxs] *= scale

    mean_w = float(np.mean(w_capped)) if len(w_capped) > 0 else 1.0
    if mean_w > 0.0:
        w_capped = w_capped / mean_w
    return w_capped.astype(np.float32)


@dataclass
class FeatureScaler:
    cand_mean: np.ndarray  # (39,) float64
    cand_std: np.ndarray   # (39,) float64, 0.0 where masked (std < std_eps)
    ctx_mean: np.ndarray   # (12,) float64
    ctx_std: np.ndarray    # (12,) float64, 0.0 where masked (std < std_eps)
    clip_val: float = CLIP_VAL
    std_eps: float = STD_EPS

    @classmethod
    def fit(
        cls,
        cf_a: np.ndarray,
        cf_b: np.ndarray,
        ctx: np.ndarray,
        clip_val: float = CLIP_VAL,
        std_eps: float = STD_EPS,
    ) -> "FeatureScaler":
        """Fit strictly on train-fold arrays."""
        cf_pool = np.vstack([cf_a, cf_b]).astype(np.float64)
        cand_mean = np.mean(cf_pool, axis=0)
        cand_std = np.std(cf_pool, axis=0)
        cand_std = np.where(cand_std < std_eps, 0.0, cand_std)

        ctx64 = ctx.astype(np.float64)
        ctx_mean = np.mean(ctx64, axis=0)
        ctx_std = np.std(ctx64, axis=0)
        ctx_std = np.where(ctx_std < std_eps, 0.0, ctx_std)
        return cls(
            cand_mean=cand_mean,
            cand_std=cand_std,
            ctx_mean=ctx_mean,
            ctx_std=ctx_std,
            clip_val=clip_val,
            std_eps=std_eps,
        )

    def transform_cand(self, cf: np.ndarray) -> np.ndarray:
        x = np.asarray(cf, dtype=np.float64)
        out = np.zeros_like(x, dtype=np.float64)
        mask = self.cand_std > 0.0
        out[..., mask] = (x[..., mask] - self.cand_mean[mask]) / self.cand_std[mask]
        np.clip(out, -self.clip_val, self.clip_val, out=out)
        return out.astype(np.float32)

    def transform_ctx(self, ctx: np.ndarray) -> np.ndarray:
        x = np.asarray(ctx, dtype=np.float64)
        out = np.zeros_like(x, dtype=np.float64)
        mask = self.ctx_std > 0.0
        out[..., mask] = (x[..., mask] - self.ctx_mean[mask]) / self.ctx_std[mask]
        np.clip(out, -self.clip_val, self.clip_val, out=out)
        return out.astype(np.float32)


# ---------------------------------------------------------------------------
# Models
# ---------------------------------------------------------------------------

class LinearDiffReranker(nn.Module):
    """Model A: f(cf) = w . cf_norm (39 params, no bias)."""

    def __init__(self, cand_dim: int = CAND_DIM):
        super().__init__()
        self.model_type = "linear_diff"
        self.uses_ctx = False
        self.fc = nn.Linear(cand_dim, 1, bias=False)
        nn.init.zeros_(self.fc.weight)

    def forward(self, cf: torch.Tensor, ctx: Optional[torch.Tensor] = None) -> torch.Tensor:
        return self.fc(cf).squeeze(-1)

    def forward_with_stats(
        self, cf: torch.Tensor, ctx: Optional[torch.Tensor] = None
    ) -> Tuple[torch.Tensor, Dict[str, float]]:
        return self.forward(cf, ctx), {}


class SiameseMLP16Reranker(nn.Module):
    """Model B: [cf_norm(39), ctx_norm(12)] -> Linear(51, 16) -> tanh -> Linear(16, 1, bias=False)."""

    def __init__(self, cand_dim: int = CAND_DIM, ctx_dim: int = CTX_DIM, dropout: float = 0.25):
        super().__init__()
        self.model_type = "siamese_mlp_16"
        self.uses_ctx = True
        in_dim = cand_dim + ctx_dim
        self.fc1 = nn.Linear(in_dim, 16, bias=True)
        self.drop1 = nn.Dropout(dropout)
        self.fc2 = nn.Linear(16, 1, bias=False)
        nn.init.xavier_uniform_(self.fc1.weight, gain=0.5)
        nn.init.zeros_(self.fc1.bias)
        nn.init.xavier_uniform_(self.fc2.weight, gain=0.5)

    def forward(self, cf: torch.Tensor, ctx: torch.Tensor) -> torch.Tensor:
        x = torch.cat([cf, ctx], dim=-1)
        h1 = torch.tanh(self.fc1(x))
        h1 = self.drop1(h1)
        return self.fc2(h1).squeeze(-1)

    def forward_with_stats(
        self, cf: torch.Tensor, ctx: torch.Tensor
    ) -> Tuple[torch.Tensor, Dict[str, float]]:
        x = torch.cat([cf, ctx], dim=-1)
        h1 = torch.tanh(self.fc1(x))
        sat1 = float((h1.abs() > 0.95).float().mean().item())
        out = self.fc2(h1).squeeze(-1)
        return out, {"layer1_sat_gt_095": sat1}


class SiameseMLP32_16Reranker(nn.Module):
    """Model C: 51 -> 32 (tanh) -> 16 (tanh) -> 1 (no output bias)."""

    def __init__(self, cand_dim: int = CAND_DIM, ctx_dim: int = CTX_DIM, dropout: float = 0.30):
        super().__init__()
        self.model_type = "siamese_mlp_32_16"
        self.uses_ctx = True
        in_dim = cand_dim + ctx_dim
        self.fc1 = nn.Linear(in_dim, 32, bias=True)
        self.drop1 = nn.Dropout(dropout)
        self.fc2 = nn.Linear(32, 16, bias=True)
        self.drop2 = nn.Dropout(dropout)
        self.fc3 = nn.Linear(16, 1, bias=False)
        nn.init.xavier_uniform_(self.fc1.weight, gain=0.5)
        nn.init.zeros_(self.fc1.bias)
        nn.init.xavier_uniform_(self.fc2.weight, gain=0.5)
        nn.init.zeros_(self.fc2.bias)
        nn.init.xavier_uniform_(self.fc3.weight, gain=0.5)

    def forward(self, cf: torch.Tensor, ctx: torch.Tensor) -> torch.Tensor:
        x = torch.cat([cf, ctx], dim=-1)
        h1 = self.drop1(torch.tanh(self.fc1(x)))
        h2 = self.drop2(torch.tanh(self.fc2(h1)))
        return self.fc3(h2).squeeze(-1)

    def forward_with_stats(
        self, cf: torch.Tensor, ctx: torch.Tensor
    ) -> Tuple[torch.Tensor, Dict[str, float]]:
        x = torch.cat([cf, ctx], dim=-1)
        h1 = torch.tanh(self.fc1(x))
        h2 = torch.tanh(self.fc2(h1))
        sat1 = float((h1.abs() > 0.95).float().mean().item())
        sat2 = float((h2.abs() > 0.95).float().mean().item())
        out = self.fc3(h2).squeeze(-1)
        return out, {"layer1_sat_gt_095": sat1, "layer2_sat_gt_095": sat2}


def build_model(model_type: str, dropout: float = 0.25) -> nn.Module:
    if model_type == "linear_diff":
        return LinearDiffReranker()
    if model_type == "siamese_mlp_16":
        return SiameseMLP16Reranker(dropout=dropout)
    if model_type == "siamese_mlp_32_16":
        return SiameseMLP32_16Reranker(dropout=dropout)
    raise ValueError(f"Unknown model_type: {model_type}")


# ---------------------------------------------------------------------------
# Training & Inner-CV Hyperparameter / Early Stopping / Alpha Calibration
# ---------------------------------------------------------------------------

@dataclass
class TrainConfig:
    model_type: str
    loss_mode: str = "residual_bt"   # "residual_bt" or "pure_pairwise"
    weight_scheme: str = "clipped_linear"  # "clipped_linear" or "log1p"
    lr: float = 5e-3
    l2_reg: float = 0.5
    dropout: float = 0.25
    max_epochs: int = 350
    patience: int = 40
    alpha_train: float = 10.0
    temperature: float = 5.0
    seed: int = 42
    device: str = "auto"


def resolve_device(device_arg: str = "auto") -> torch.device:
    arg = (device_arg or "auto").strip().lower()
    if arg == "cuda":
        if not torch.cuda.is_available():
            raise RuntimeError("--device cuda requested but CUDA is not available")
        return torch.device("cuda")
    if arg == "cpu":
        return torch.device("cpu")
    return torch.device("cuda" if torch.cuda.is_available() else "cpu")


def _train_single_model(
    cfg: TrainConfig,
    cf_a_tr: np.ndarray,
    cf_b_tr: np.ndarray,
    ctx_tr: np.ndarray,
    base_diff_tr: np.ndarray,
    y_tr: np.ndarray,
    w_tr: np.ndarray,
    val_bundle: Optional[Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = None,
    fixed_epochs: Optional[int] = None,
    seed_offset: int = 0,
) -> Tuple[nn.Module, int]:
    """Train a model on already-standardized arrays. Returns (model on CPU, best_epoch)."""
    set_seed(cfg.seed + seed_offset)
    dev = resolve_device(cfg.device)
    model = build_model(cfg.model_type, dropout=cfg.dropout).to(dev)

    t_cfa = torch.from_numpy(cf_a_tr).to(dev)
    t_cfb = torch.from_numpy(cf_b_tr).to(dev)
    t_ctx = torch.from_numpy(ctx_tr).to(dev)
    t_bdiff = torch.from_numpy(base_diff_tr.astype(np.float32)).to(dev)
    t_y = torch.from_numpy(y_tr.astype(np.float32)).to(dev)
    t_w = torch.from_numpy(w_tr.astype(np.float32)).to(dev)

    if val_bundle is not None:
        v_cfa = torch.from_numpy(val_bundle[0]).to(dev)
        v_cfb = torch.from_numpy(val_bundle[1]).to(dev)
        v_ctx = torch.from_numpy(val_bundle[2]).to(dev)
        v_bdiff = torch.from_numpy(val_bundle[3].astype(np.float32)).to(dev)
        v_y = torch.from_numpy(val_bundle[4].astype(np.float32)).to(dev)
        v_w = torch.from_numpy(val_bundle[5].astype(np.float32)).to(dev)

    if cfg.model_type == "linear_diff":
        # Strictly convex L2-regularized objective: solve to exact global optimum via L-BFGS
        optimizer = torch.optim.LBFGS(model.parameters(), lr=0.5, max_iter=60, line_search_fn="strong_wolfe")

        def closure() -> torch.Tensor:
            optimizer.zero_grad()
            fa = model(t_cfa, t_ctx)
            fb = model(t_cfb, t_ctx)
            f_diff = fb - fa
            if cfg.loss_mode == "residual_bt":
                logit = (t_bdiff + cfg.alpha_train * f_diff) / cfg.temperature
            elif cfg.loss_mode == "pure_pairwise":
                logit = f_diff
            else:
                raise ValueError(f"Unknown loss_mode: {cfg.loss_mode}")
            loss_vec = F.binary_cross_entropy_with_logits(logit, t_y, reduction="none")
            data_loss = torch.mean(loss_vec * t_w)
            l2_pen = torch.tensor(0.0, dtype=torch.float32, device=dev)
            for name, param in model.named_parameters():
                if "bias" not in name:
                    l2_pen = l2_pen + torch.sum(param * param)
            loss = data_loss + 0.5 * cfg.l2_reg * l2_pen
            loss.backward()
            return loss

        optimizer.step(closure)
        model.eval()
        return model.cpu(), 1

    optimizer = torch.optim.Adam(model.parameters(), lr=cfg.lr)

    epochs = fixed_epochs if fixed_epochs is not None else cfg.max_epochs
    best_val_loss = float("inf")
    best_epoch = epochs
    best_state: Optional[Dict[str, torch.Tensor]] = None
    no_improve = 0

    for ep in range(1, epochs + 1):
        model.train()
        optimizer.zero_grad()
        fa = model(t_cfa, t_ctx)
        fb = model(t_cfb, t_ctx)
        f_diff = fb - fa
        if cfg.loss_mode == "residual_bt":
            logit = (t_bdiff + cfg.alpha_train * f_diff) / cfg.temperature
        elif cfg.loss_mode == "pure_pairwise":
            logit = f_diff
        else:
            raise ValueError(f"Unknown loss_mode: {cfg.loss_mode}")

        loss_vec = F.binary_cross_entropy_with_logits(logit, t_y, reduction="none")
        data_loss = torch.mean(loss_vec * t_w)
        l2_pen = torch.tensor(0.0, dtype=torch.float32, device=dev)
        for name, param in model.named_parameters():
            if "bias" not in name:
                l2_pen = l2_pen + torch.sum(param * param)
        loss = data_loss + 0.5 * cfg.l2_reg * l2_pen
        loss.backward()
        torch.nn.utils.clip_grad_norm_(model.parameters(), 5.0)
        optimizer.step()

        if val_bundle is not None and fixed_epochs is None:
            model.eval()
            with torch.no_grad():
                vfa = model(v_cfa, v_ctx)
                vfb = model(v_cfb, v_ctx)
                vf_diff = vfb - vfa
                if cfg.loss_mode == "residual_bt":
                    vlogit = (v_bdiff + cfg.alpha_train * vf_diff) / cfg.temperature
                else:
                    vlogit = vf_diff
                vloss_vec = F.binary_cross_entropy_with_logits(vlogit, v_y, reduction="none")
                vloss = float(torch.mean(vloss_vec * v_w).item())
            if vloss < best_val_loss - 1e-5:
                best_val_loss = vloss
                best_epoch = ep
                best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}
                no_improve = 0
            else:
                no_improve += 1
                if no_improve >= cfg.patience:
                    break

    model = model.cpu()
    if best_state is not None:
        model.load_state_dict(best_state)
    model.eval()
    return model, best_epoch


def search_best_alpha(
    base_diff: np.ndarray,
    f_diff: np.ndarray,
    delta_cost: np.ndarray,
    alpha_grid: Optional[Sequence[float]] = None,
) -> float:
    """
    Search alpha >= 0 maximizing Net HP Saved = sum(-delta_cost where base_diff + alpha * f_diff > 0).
    Uses a tiny tie-breaker preferring smaller alpha (more conservative).
    """
    if alpha_grid is None:
        alpha_grid = [0.0, 0.5, 1.0, 1.5, 2.0, 3.0, 4.0, 5.0, 6.0, 8.0, 10.0, 12.0, 15.0, 20.0, 25.0, 35.0, 50.0]

    best_alpha = 0.0
    best_obj = -1e18
    for a in alpha_grid:
        flips = (base_diff + a * f_diff) > 0.0
        net_saved = float(np.sum(-delta_cost[flips]))
        # Small conservative regularization so alpha=0 wins if nothing improves
        obj = net_saved - 1e-3 * a
        if obj > best_obj:
            best_obj = obj
            best_alpha = float(a)
    return best_alpha


def fit_fold_model(
    cfg: TrainConfig,
    tr_sids: Sequence[str],
    tr_cfa_raw: np.ndarray,
    tr_cfb_raw: np.ndarray,
    tr_ctx_raw: np.ndarray,
    tr_bdiff: np.ndarray,
    tr_dc: np.ndarray,
    tr_y: np.ndarray,
    fold_idx: int,
) -> Tuple[nn.Module, FeatureScaler, float, int]:
    """
    Fit model strictly on train fold (tr_*) using inner 4-fold GroupKFold for:
      - early-stopping epoch selection (for MLPs and Linear),
      - alpha calibration (for pure_pairwise, or optional check).
    Then refit on 100% of the train fold with the selected epoch!
    Zero leakage from outer validation fold.
    """
    inner_folds = make_balanced_group_kfold(tr_sids, tr_y.tolist(), n_splits=4, seed=cfg.seed + 100 + fold_idx)
    inner_oof_fdiff = np.zeros(len(tr_y), dtype=np.float64)
    inner_best_epochs: List[int] = []

    for infold in range(4):
        in_val_mask = inner_folds == infold
        in_tr_mask = ~in_val_mask

        in_scaler = FeatureScaler.fit(tr_cfa_raw[in_tr_mask], tr_cfb_raw[in_tr_mask], tr_ctx_raw[in_tr_mask])
        in_tr_w = compute_sample_weights(
            [tr_sids[i] for i in np.where(in_tr_mask)[0]],
            tr_dc[in_tr_mask],
            scheme=cfg.weight_scheme,
        )
        in_va_w = compute_sample_weights(
            [tr_sids[i] for i in np.where(in_val_mask)[0]],
            tr_dc[in_val_mask],
            scheme=cfg.weight_scheme,
        )

        in_model, ep = _train_single_model(
            cfg,
            in_scaler.transform_cand(tr_cfa_raw[in_tr_mask]),
            in_scaler.transform_cand(tr_cfb_raw[in_tr_mask]),
            in_scaler.transform_ctx(tr_ctx_raw[in_tr_mask]),
            tr_bdiff[in_tr_mask],
            tr_y[in_tr_mask],
            in_tr_w,
            val_bundle=(
                in_scaler.transform_cand(tr_cfa_raw[in_val_mask]),
                in_scaler.transform_cand(tr_cfb_raw[in_val_mask]),
                in_scaler.transform_ctx(tr_ctx_raw[in_val_mask]),
                tr_bdiff[in_val_mask],
                tr_y[in_val_mask],
                in_va_w,
            ),
            fixed_epochs=None,
            seed_offset=fold_idx * 10 + infold,
        )
        inner_best_epochs.append(ep)

        with torch.no_grad():
            v_cfa = torch.from_numpy(in_scaler.transform_cand(tr_cfa_raw[in_val_mask]))
            v_cfb = torch.from_numpy(in_scaler.transform_cand(tr_cfb_raw[in_val_mask]))
            v_ctx = torch.from_numpy(in_scaler.transform_ctx(tr_ctx_raw[in_val_mask]))
            inner_oof_fdiff[in_val_mask] = (in_model(v_cfb, v_ctx) - in_model(v_cfa, v_ctx)).numpy()

    chosen_epoch = max(10, int(round(float(np.median(inner_best_epochs)))))
    if cfg.loss_mode == "pure_pairwise":
        chosen_alpha = search_best_alpha(tr_bdiff, inner_oof_fdiff, tr_dc)
    else:
        chosen_alpha = float(cfg.alpha_train)

    # Refit on full outer-train fold using chosen_epoch
    scaler = FeatureScaler.fit(tr_cfa_raw, tr_cfb_raw, tr_ctx_raw)
    tr_w = compute_sample_weights(tr_sids, tr_dc, scheme=cfg.weight_scheme)
    model, _ = _train_single_model(
        cfg,
        scaler.transform_cand(tr_cfa_raw),
        scaler.transform_cand(tr_cfb_raw),
        scaler.transform_ctx(tr_ctx_raw),
        tr_bdiff,
        tr_y,
        tr_w,
        val_bundle=None,
        fixed_epochs=chosen_epoch,
        seed_offset=fold_idx * 100 + 99,
    )
    return model, scaler, chosen_alpha, chosen_epoch


# ---------------------------------------------------------------------------
# Evaluation & Metrics
# ---------------------------------------------------------------------------

def evaluate_predictions(
    base_diff: np.ndarray,
    scaled_f_diff: np.ndarray,
    raw_f_diff: np.ndarray,
    delta_cost: np.ndarray,
    fold_ids: np.ndarray,
    n_splits: int = 5,
) -> Dict[str, Any]:
    """Compute all required OOF metrics on a given index subset."""
    n = len(delta_cost)
    y_true = delta_cost < 0.0  # True if b is strictly better
    final_diff = base_diff + scaled_f_diff
    flipped = final_diff > 0.0

    n_flipped = int(np.sum(flipped))
    net_hp_saved = float(np.sum(-delta_cost[flipped])) if n_flipped > 0 else 0.0
    mean_net_hp_saved = net_hp_saved / n if n > 0 else 0.0

    flip_rate = n_flipped / n if n > 0 else 0.0
    if n_flipped > 0:
        n_true_flips = int(np.sum(flipped & y_true))
        flip_precision = n_true_flips / n_flipped
        avg_hp_per_flip = net_hp_saved / n_flipped
    else:
        n_true_flips = 0
        flip_precision = 0.0
        avg_hp_per_flip = 0.0

    decision_acc = float(np.mean(flipped == y_true)) if n > 0 else 0.0
    raw_f_acc = float(np.mean((raw_f_diff > 0.0) == y_true)) if n > 0 else 0.0

    per_fold_saved: List[float] = []
    pos_folds = 0
    for f in range(n_splits):
        m = fold_ids == f
        fl_f = flipped & m
        saved_f = float(np.sum(-delta_cost[fl_f])) if np.any(fl_f) else 0.0
        per_fold_saved.append(round(saved_f, 3))
        if saved_f > 0.0:
            pos_folds += 1

    abs_scaled = np.abs(scaled_f_diff)
    abs_raw = np.abs(raw_f_diff)
    gap = -base_diff  # base_score_a - base_score_b

    return {
        "n": n,
        "net_hp_saved": round(net_hp_saved, 3),
        "mean_net_hp_saved": round(mean_net_hp_saved, 4),
        "pos_folds": pos_folds,
        "per_fold_saved": per_fold_saved,
        "n_flipped": n_flipped,
        "n_true_flips": n_true_flips,
        "flip_rate": round(flip_rate, 4),
        "flip_precision": round(flip_precision, 4),
        "avg_hp_per_flip": round(avg_hp_per_flip, 3),
        "decision_acc": round(decision_acc, 4),
        "raw_f_acc": round(raw_f_acc, 4),
        "abs_scaled_fdiff_p50": round(float(np.median(abs_scaled)), 4),
        "abs_scaled_fdiff_p90": round(float(np.percentile(abs_scaled, 90)), 4),
        "abs_raw_fdiff_p50": round(float(np.median(abs_raw)), 4),
        "abs_raw_fdiff_p90": round(float(np.percentile(abs_raw, 90)), 4),
        "pair_score_gap_p50": round(float(np.median(gap)), 4),
        "pair_score_gap_p90": round(float(np.percentile(gap, 90)), 4),
    }


def run_cv_experiment(
    rows: Sequence[Dict[str, Any]],
    dist_idx: Sequence[int],
    fold_ids_all: np.ndarray,
    cfg: TrainConfig,
    n_splits: int = 5,
) -> Dict[str, Any]:
    """Run strict 5-fold GroupKFold CV for a single TrainConfig."""
    n_all = len(rows)
    sids_all = [r["snapshot_id"] for r in rows]
    cfa_all = np.array([r["cf_a"] for r in rows], dtype=np.float32)
    cfb_all = np.array([r["cf_b"] for r in rows], dtype=np.float32)
    ctx_all = np.array([r["ctx_f"] for r in rows], dtype=np.float32)
    bdiff_all = np.array([float(r["base_score_b"]) - float(r["base_score_a"]) for r in rows], dtype=np.float64)
    dc_all = np.array([float(r["delta_cost"]) for r in rows], dtype=np.float64)
    y_all = (dc_all < 0.0).astype(np.int64)

    dist_mask_all = np.zeros(n_all, dtype=bool)
    dist_mask_all[list(dist_idx)] = True

    oof_raw_fdiff = np.zeros(n_all, dtype=np.float64)
    oof_scaled_fdiff = np.zeros(n_all, dtype=np.float64)
    fold_alphas: List[float] = []
    fold_epochs: List[int] = []
    sat_stats: Dict[str, List[float]] = {}
    linear_fold_weights: List[np.ndarray] = []

    for f in range(n_splits):
        val_mask_all = fold_ids_all == f
        tr_mask_all = (~val_mask_all) & dist_mask_all  # Train ONLY on distinguishable samples

        # Assert zero snapshot leakage
        tr_snap_set = set(sids_all[i] for i in np.where(tr_mask_all)[0])
        va_snap_set = set(sids_all[i] for i in np.where(val_mask_all)[0])
        assert tr_snap_set.isdisjoint(va_snap_set), f"Snapshot leakage detected in fold {f}!"

        tr_indices = np.where(tr_mask_all)[0]
        va_indices = np.where(val_mask_all)[0]

        model, scaler, alpha_f, epoch_f = fit_fold_model(
            cfg=cfg,
            tr_sids=[sids_all[i] for i in tr_indices],
            tr_cfa_raw=cfa_all[tr_indices],
            tr_cfb_raw=cfb_all[tr_indices],
            tr_ctx_raw=ctx_all[tr_indices],
            tr_bdiff=bdiff_all[tr_indices],
            tr_dc=dc_all[tr_indices],
            tr_y=y_all[tr_indices],
            fold_idx=f,
        )
        fold_alphas.append(alpha_f)
        fold_epochs.append(epoch_f)

        if isinstance(model, LinearDiffReranker):
            linear_fold_weights.append(model.fc.weight.detach().cpu().numpy().reshape(-1).copy())

        model.eval()
        with torch.no_grad():
            va_cfa = torch.from_numpy(scaler.transform_cand(cfa_all[va_indices]))
            va_cfb = torch.from_numpy(scaler.transform_cand(cfb_all[va_indices]))
            va_ctx = torch.from_numpy(scaler.transform_ctx(ctx_all[va_indices]))
            fa, st_a = model.forward_with_stats(va_cfa, va_ctx)
            fb, st_b = model.forward_with_stats(va_cfb, va_ctx)
            raw_diff = (fb - fa).numpy().astype(np.float64)

            for k in st_a:
                sat_stats.setdefault(k, []).append(0.5 * (st_a[k] + st_b[k]))

        oof_raw_fdiff[va_indices] = raw_diff
        oof_scaled_fdiff[va_indices] = alpha_f * raw_diff

    metrics_all = evaluate_predictions(bdiff_all, oof_scaled_fdiff, oof_raw_fdiff, dc_all, fold_ids_all, n_splits)
    metrics_dist = evaluate_predictions(
        bdiff_all[dist_mask_all],
        oof_scaled_fdiff[dist_mask_all],
        oof_raw_fdiff[dist_mask_all],
        dc_all[dist_mask_all],
        fold_ids_all[dist_mask_all],
        n_splits,
    )

    sat_summary = {k: round(float(np.mean(v)), 4) for k, v in sat_stats.items()}

    out: Dict[str, Any] = {
        "config": asdict(cfg),
        "fold_alphas": [round(a, 3) for a in fold_alphas],
        "fold_epochs": fold_epochs,
        "saturation": sat_summary,
        "oof_all_175": metrics_all,
        "oof_dist_168": metrics_dist,
    }
    if linear_fold_weights:
        W = np.stack(linear_fold_weights, axis=0)  # (5, 39)
        out["linear_fold_weights_mean"] = np.mean(W, axis=0).tolist()
        out["linear_fold_weights_std"] = np.std(W, axis=0).tolist()
    return out


# ---------------------------------------------------------------------------
# JSON Export & Pure-Math Inference (C# 5 Parity)
# ---------------------------------------------------------------------------

def export_model_to_json_dict(
    model: nn.Module,
    scaler: FeatureScaler,
    alpha: float,
    training_meta: Optional[Dict[str, Any]] = None,
) -> Dict[str, Any]:
    """Export trained model + scaler + alpha into a pure C# 5 friendly JSON dictionary."""
    model.eval()
    uses_ctx = bool(getattr(model, "uses_ctx", False))
    if uses_ctx:
        feat_mean = np.concatenate([scaler.cand_mean, scaler.ctx_mean]).tolist()
        feat_std = np.concatenate([scaler.cand_std, scaler.ctx_std]).tolist()
        input_dim = CAND_DIM + CTX_DIM
    else:
        feat_mean = scaler.cand_mean.tolist()
        feat_std = scaler.cand_std.tolist()
        input_dim = CAND_DIM

    payload: Dict[str, Any] = {
        "schema_ver": SCHEMA_VER,
        "model_type": model.model_type,
        "cand_dim": CAND_DIM,
        "ctx_dim": CTX_DIM,
        "uses_ctx": uses_ctx,
        "input_dim": input_dim,
        "clip_val": float(scaler.clip_val),
        "std_eps": float(scaler.std_eps),
        "alpha": float(alpha),
        "cand_feature_names": list(CAND_FEATURE_NAMES),
        "ctx_feature_names": list(CTX_FEATURE_NAMES),
        "feat_mean": [round(float(x), 8) for x in feat_mean],
        "feat_std": [round(float(x), 8) for x in feat_std],
        "cand_mean": [round(float(x), 8) for x in scaler.cand_mean.tolist()],
        "cand_std": [round(float(x), 8) for x in scaler.cand_std.tolist()],
        "ctx_mean": [round(float(x), 8) for x in scaler.ctx_mean.tolist()],
        "ctx_std": [round(float(x), 8) for x in scaler.ctx_std.tolist()],
    }

    if isinstance(model, LinearDiffReranker):
        w = model.fc.weight.detach().cpu().numpy().reshape(-1).tolist()
        payload["weights"] = [float(x) for x in w]
        payload["layers"] = [
            {
                "in_dim": CAND_DIM,
                "out_dim": 1,
                "activation": "linear",
                "weight": [[float(x) for x in w]],
                "bias": [0.0],
            }
        ]
    elif isinstance(model, SiameseMLP16Reranker):
        w1 = model.fc1.weight.detach().cpu().numpy().tolist()
        b1 = model.fc1.bias.detach().cpu().numpy().tolist()
        w2 = model.fc2.weight.detach().cpu().numpy().tolist()
        payload["layers"] = [
            {"in_dim": CAND_DIM + CTX_DIM, "out_dim": 16, "activation": "tanh", "weight": w1, "bias": b1},
            {"in_dim": 16, "out_dim": 1, "activation": "linear", "weight": w2, "bias": [0.0]},
        ]
    elif isinstance(model, SiameseMLP32_16Reranker):
        w1 = model.fc1.weight.detach().cpu().numpy().tolist()
        b1 = model.fc1.bias.detach().cpu().numpy().tolist()
        w2 = model.fc2.weight.detach().cpu().numpy().tolist()
        b2 = model.fc2.bias.detach().cpu().numpy().tolist()
        w3 = model.fc3.weight.detach().cpu().numpy().tolist()
        payload["layers"] = [
            {"in_dim": CAND_DIM + CTX_DIM, "out_dim": 32, "activation": "tanh", "weight": w1, "bias": b1},
            {"in_dim": 32, "out_dim": 16, "activation": "tanh", "weight": w2, "bias": b2},
            {"in_dim": 16, "out_dim": 1, "activation": "linear", "weight": w3, "bias": [0.0]},
        ]
    else:
        raise ValueError(f"Unsupported model for export: {type(model)}")

    if training_meta is not None:
        payload["training_meta"] = training_meta
    return payload


def infer_from_json_dict(model_json: Dict[str, Any], cf: Sequence[float], ctx: Sequence[float]) -> float:
    """
    Pure-math scalar forward pass mirroring C# 5 inference (no PyTorch dependency).
    Returns f_theta(cf, ctx) (unscaled by alpha).
    """
    uses_ctx = bool(model_json["uses_ctx"])
    raw = list(cf) + (list(ctx) if uses_ctx else [])
    mean = model_json["feat_mean"]
    std = model_json["feat_std"]
    clip_val = float(model_json["clip_val"])
    std_eps = float(model_json.get("std_eps", STD_EPS))

    x = [0.0] * len(raw)
    for i, val in enumerate(raw):
        s = float(std[i])
        if s >= std_eps:
            z = (float(val) - float(mean[i])) / s
            if z > clip_val:
                z = clip_val
            elif z < -clip_val:
                z = -clip_val
            x[i] = z
        else:
            x[i] = 0.0

    h = x
    for layer in model_json["layers"]:
        w = layer["weight"]
        b = layer["bias"]
        act = layer["activation"]
        out_dim = int(layer["out_dim"])
        nxt = [0.0] * out_dim
        for o in range(out_dim):
            acc = float(b[o])
            row = w[o]
            for j in range(len(h)):
                acc += float(row[j]) * h[j]
            if act == "tanh":
                acc = math.tanh(acc)
            elif act == "linear":
                pass
            else:
                raise ValueError(f"Unknown activation: {act}")
            nxt[o] = acc
        h = nxt
    return float(h[0])


# ---------------------------------------------------------------------------
# Main Experiment Suite
# ---------------------------------------------------------------------------

def assign_all_rows_to_folds(
    rows: Sequence[Dict[str, Any]],
    dist_idx: Sequence[int],
    n_splits: int = 5,
    seed: int = 42,
) -> np.ndarray:
    """
    Assign all rows (both distinguishable and indistinguishable) to 5 folds by snapshot_id,
    balancing fold counts and class balance on the distinguishable rows.
    """
    dist_sids = [rows[i]["snapshot_id"] for i in dist_idx]
    dist_y = [1 if float(rows[i]["delta_cost"]) < 0.0 else 0 for i in dist_idx]
    dist_folds = make_balanced_group_kfold(dist_sids, dist_y, n_splits=n_splits, seed=seed)

    snap_to_fold: Dict[str, int] = {}
    for pos, orig_i in enumerate(dist_idx):
        sid = rows[orig_i]["snapshot_id"]
        f = int(dist_folds[pos])
        if sid in snap_to_fold:
            assert snap_to_fold[sid] == f
        else:
            snap_to_fold[sid] = f

    # Map all rows; if any snapshot only existed in indistinguishable rows, assign deterministically
    fold_ids_all = np.full(len(rows), -1, dtype=np.int64)
    next_f = 0
    for i, r in enumerate(rows):
        sid = r["snapshot_id"]
        if sid not in snap_to_fold:
            snap_to_fold[sid] = next_f % n_splits
            next_f += 1
        fold_ids_all[i] = snap_to_fold[sid]
    return fold_ids_all


def get_top_k_linear_features(
    weights: Sequence[float],
    fold_std: Optional[Sequence[float]] = None,
    k: int = 12,
) -> List[Dict[str, Any]]:
    w = np.asarray(weights, dtype=np.float64)
    order = np.argsort(-np.abs(w))
    res = []
    for idx in order[:k]:
        item: Dict[str, Any] = {
            "index": int(idx),
            "name": CAND_FEATURE_NAMES[int(idx)],
            "weight": round(float(w[idx]), 5),
            "sign": "+" if w[idx] >= 0 else "-",
        }
        if fold_std is not None:
            item["fold_std"] = round(float(fold_std[idx]), 5)
        res.append(item)
    return res


def main() -> None:
    parser = argparse.ArgumentParser(description="Phase 3A Pairwise Residual Reranker 5-Fold GroupKFold CV")
    parser.add_argument(
        "--data",
        default=r"F:\dev\AiTeammate\scratch\exp_v13\phase2_full\clean_pairs_v13.jsonl",
        help="Path to clean_pairs_v13.jsonl",
    )
    parser.add_argument(
        "--out-dir",
        default=r"F:\dev\AiTeammate\scratch\exp_v13\phase3",
        help="Output directory for candidate JSON and CV report",
    )
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--device", choices=["auto", "cuda", "cpu"], default="auto")
    args = parser.parse_args()
    dev_resolved = resolve_device(args.device)
    print(f"Using device: {dev_resolved} (requested={args.device})")

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    rows = load_pairs(args.data)
    dist_idx, indist_idx = split_distinguishable(rows, eps=CF_L1_EPS)
    fold_ids_all = assign_all_rows_to_folds(rows, dist_idx, n_splits=5, seed=args.seed)

    print(f"Loaded {len(rows)} rows | Distinguishable: {len(dist_idx)} | Excluded (cf_l1_diff<=1e-6): {len(indist_idx)}")
    for f in range(5):
        m_d = (fold_ids_all == f) & np.isin(np.arange(len(rows)), dist_idx)
        m_a = fold_ids_all == f
        y_d = [1 if float(rows[i]["delta_cost"]) < 0.0 else 0 for i in np.where(m_d)[0]]
        snaps_f = len(set(rows[i]["snapshot_id"] for i in np.where(m_a)[0]))
        print(f"  Fold {f}: snaps={snaps_f:2d}, all={int(m_a.sum()):2d}, dist={int(m_d.sum()):2d}, pos={sum(y_d):2d}, neg={len(y_d)-sum(y_d):2d}")

    # Fair same-fold comparison matrix across 3 capacities x 2 loss modes x 2 weight schemes
    configs: List[Tuple[str, TrainConfig]] = [
        # Primary: Residual Pairwise Bradley-Terry Loss + clipped_linear weight
        ("A_Linear_ResBT_clip", TrainConfig("linear_diff", "residual_bt", "clipped_linear", lr=5e-3, l2_reg=0.8, dropout=0.0, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
        ("B_MLP16_ResBT_clip", TrainConfig("siamese_mlp_16", "residual_bt", "clipped_linear", lr=5e-3, l2_reg=0.15, dropout=0.25, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
        ("C_MLP32_16_ResBT_clip", TrainConfig("siamese_mlp_32_16", "residual_bt", "clipped_linear", lr=5e-3, l2_reg=0.15, dropout=0.30, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
        # Control 1: Pure Pairwise Loss + Inner-CV Alpha Search (clipped_linear)
        ("A_Linear_PurePW_clip", TrainConfig("linear_diff", "pure_pairwise", "clipped_linear", lr=5e-3, l2_reg=0.25, dropout=0.0, seed=args.seed, device=args.device)),
        ("B_MLP16_PurePW_clip", TrainConfig("siamese_mlp_16", "pure_pairwise", "clipped_linear", lr=5e-3, l2_reg=0.10, dropout=0.25, seed=args.seed, device=args.device)),
        ("C_MLP32_16_PurePW_clip", TrainConfig("siamese_mlp_32_16", "pure_pairwise", "clipped_linear", lr=5e-3, l2_reg=0.10, dropout=0.30, seed=args.seed, device=args.device)),
        # Control 2: Residual BT with log1p(|delta_cost|) weights
        ("A_Linear_ResBT_log1p", TrainConfig("linear_diff", "residual_bt", "log1p", lr=5e-3, l2_reg=0.8, dropout=0.0, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
        ("B_MLP16_ResBT_log1p", TrainConfig("siamese_mlp_16", "residual_bt", "log1p", lr=5e-3, l2_reg=0.15, dropout=0.25, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
        ("C_MLP32_16_ResBT_log1p", TrainConfig("siamese_mlp_32_16", "residual_bt", "log1p", lr=5e-3, l2_reg=0.15, dropout=0.30, alpha_train=10.0, temperature=5.0, seed=args.seed, device=args.device)),
    ]

    results: Dict[str, Any] = {}
    print("\n=== 5-Fold GroupKFold OOF Comparison ===")
    header = (
        f"{'Experiment':<24} | {'NetHP(168)':>10} | {'PosF':>4} | {'FlipR':>6} | {'FlipP':>6} | "
        f"{'HP/Flp':>6} | {'Acc175':>6} | {'Acc168':>6} | {'Sat>95':>6} | {'|a*df|p50':>9} | {'PerFold'}"
    )
    print(header)
    print("-" * len(header))

    for name, cfg in configs:
        res = run_cv_experiment(rows, dist_idx, fold_ids_all, cfg, n_splits=5)
        results[name] = res
        m168 = res["oof_dist_168"]
        m175 = res["oof_all_175"]
        sat_vals = list(res["saturation"].values())
        max_sat = max(sat_vals) if sat_vals else 0.0
        print(
            f"{name:<24} | {m168['net_hp_saved']:>+10.1f} | {m168['pos_folds']:>2}/5 | "
            f"{m168['flip_rate']:>6.3f} | {m168['flip_precision']:>6.3f} | {m168['avg_hp_per_flip']:>+6.2f} | "
            f"{m175['decision_acc']:>6.3f} | {m168['decision_acc']:>6.3f} | {max_sat:>6.3f} | "
            f"{m168['abs_scaled_fdiff_p50']:>9.2f} | {m168['per_fold_saved']}"
        )

    # Select best model by stability-first + OOF net HP saved:
    # Score = net_hp_saved_168 + 15.0 * pos_folds - penalty if max_sat > 0.25
    def selection_score(name_res: Tuple[str, Dict[str, Any]]) -> Tuple[float, float]:
        _, r = name_res
        m = r["oof_dist_168"]
        sat_vals = list(r["saturation"].values())
        max_sat = max(sat_vals) if sat_vals else 0.0
        pen = 50.0 if max_sat > 0.25 else 0.0
        # Prefer positive net HP saved, high fold stability, and decent precision
        return (m["pos_folds"] * 15.0 + m["net_hp_saved"] - pen, m["flip_precision"])

    best_name, best_res = max(results.items(), key=selection_score)
    best_cfg = TrainConfig(**best_res["config"])
    print(f"\nSelected best candidate: {best_name}")
    print(f"  OOF Dist-168 Net HP Saved = {best_res['oof_dist_168']['net_hp_saved']:+.1f}, "
          f"PosFolds = {best_res['oof_dist_168']['pos_folds']}/5, "
          f"FlipPrec = {best_res['oof_dist_168']['flip_precision']:.3f}")

    # Fit final candidate on all 168 distinguishable samples using the exact same regularization & inner-CV calibration
    dist_rows = [rows[i] for i in dist_idx]
    tr_sids = [r["snapshot_id"] for r in dist_rows]
    tr_cfa = np.array([r["cf_a"] for r in dist_rows], dtype=np.float32)
    tr_cfb = np.array([r["cf_b"] for r in dist_rows], dtype=np.float32)
    tr_ctx = np.array([r["ctx_f"] for r in dist_rows], dtype=np.float32)
    tr_bdiff = np.array([float(r["base_score_b"]) - float(r["base_score_a"]) for r in dist_rows], dtype=np.float64)
    tr_dc = np.array([float(r["delta_cost"]) for r in dist_rows], dtype=np.float64)
    tr_y = (tr_dc < 0.0).astype(np.int64)

    final_model, final_scaler, final_alpha, final_epoch = fit_fold_model(
        cfg=best_cfg,
        tr_sids=tr_sids,
        tr_cfa_raw=tr_cfa,
        tr_cfb_raw=tr_cfb,
        tr_ctx_raw=tr_ctx,
        tr_bdiff=tr_bdiff,
        tr_dc=tr_dc,
        tr_y=tr_y,
        fold_idx=999,
    )

    # Also fit Model A (Linear-Diff, matching selected weight scheme or ResBT_log1p) on all 168 distinguishable samples
    lin_key = best_name if best_cfg.model_type == "linear_diff" else "A_Linear_ResBT_log1p"
    lin_cfg = dict(configs)[lin_key]
    lin_model, lin_scaler, lin_alpha, lin_epoch = fit_fold_model(
        cfg=lin_cfg,
        tr_sids=tr_sids,
        tr_cfa_raw=tr_cfa,
        tr_cfb_raw=tr_cfb,
        tr_ctx_raw=tr_ctx,
        tr_bdiff=tr_bdiff,
        tr_dc=tr_dc,
        tr_y=tr_y,
        fold_idx=888,
    )
    lin_weights_full = lin_model.fc.weight.detach().cpu().numpy().reshape(-1).tolist()
    lin_fold_std = results[lin_key].get("linear_fold_weights_std")
    top12_linear = get_top_k_linear_features(lin_weights_full, fold_std=lin_fold_std, k=12)

    print(f"\n=== Model A ({lin_key}) Top-12 Feature Weights (Full-168 Fit) ===")
    for item in top12_linear:
        print(f"  [{item['index']:2d}] {item['name']:<30s} : {item['weight']:+.5f} (5-fold std: {item.get('fold_std', 0.0):.5f})")

    candidate_json = export_model_to_json_dict(
        model=final_model,
        scaler=final_scaler,
        alpha=final_alpha,
        training_meta={
            "selected_experiment": best_name,
            "config": asdict(best_cfg),
            "final_epoch": final_epoch,
            "n_train_distinguishable": len(dist_idx),
            "n_excluded_indistinguishable": len(indist_idx),
            "oof_dist_168": best_res["oof_dist_168"],
            "oof_all_175": best_res["oof_all_175"],
            "saturation": best_res["saturation"],
        },
    )

    cand_path = out_dir / "reranker_v13_candidate.json"
    with open(cand_path, "w", encoding="utf-8") as f:
        json.dump(candidate_json, f, indent=2)
    print(f"\nExported candidate model JSON -> {cand_path}")

    # Verify JSON inference parity on all 168 samples
    max_err = 0.0
    final_model.eval()
    with torch.no_grad():
        t_cfa = torch.from_numpy(final_scaler.transform_cand(tr_cfa))
        t_ctx = torch.from_numpy(final_scaler.transform_ctx(tr_ctx))
        torch_out = final_model(t_cfa, t_ctx).numpy()
    for i in range(len(dist_rows)):
        j_out = infer_from_json_dict(candidate_json, tr_cfa[i].tolist(), tr_ctx[i].tolist())
        err = abs(float(torch_out[i]) - j_out)
        if err > max_err:
            max_err = err
    print(f"JSON vs PyTorch forward max abs error on 168 samples: {max_err:.3e}")

    report_path = out_dir / "phase3a_cv_report.json"
    with open(report_path, "w", encoding="utf-8") as f:
        json.dump(
            {
                "dataset": {
                    "path": str(args.data),
                    "total_rows": len(rows),
                    "distinguishable_rows": len(dist_idx),
                    "excluded_rows": len(indist_idx),
                    "unique_snapshots": len(set(r["snapshot_id"] for r in rows)),
                },
                "selected_experiment": best_name,
                "final_alpha": final_alpha,
                "final_epoch": final_epoch,
                "json_parity_max_err": max_err,
                "model_a_top12_features": top12_linear,
                "experiments": results,
            },
            f,
            indent=2,
        )
    print(f"Saved full CV report -> {report_path}")


if __name__ == "__main__":
    main()
