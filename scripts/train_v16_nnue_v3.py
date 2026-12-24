#!/usr/bin/env python3
"""
Directive #6.1.1 Task 2 — v1.6.0 Stage 1 NNUE v3 (72-dim residual MLP, 3 heads)
PyTorch trainer & compact JSON exporter.

Features:
- Hard startup seed-isolation check via verify_v16_sample_isolation.py (Lockbox60 U Clean60 = 0 leaks).
- Exact 72-dim feature reconstruction matching C# CombatNnueEvaluator5_193.ExtractFeaturesV3.
- Seed-grouped 90/10 train/val split (zero seed leakage between train and val).
- Multi-task heads: [win_logit, hp_loss_raw, rem_turns_raw] with MC warmup + TD(lambda) hybrid targets.
- Boss & Act 2/3 sample weighting.
- Auto-detects CUDA (RTX 5060) with automatic CPU fallback.
- Exports compact JSON (6 significant digits) consumable by C# CombatNnueEvaluator5_193.LoadFromPath.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import random
import sys
import time
from collections import defaultdict
from pathlib import Path
from typing import Dict, List, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

_THIS_DIR = os.path.dirname(os.path.abspath(__file__))
if _THIS_DIR not in sys.path:
    sys.path.insert(0, _THIS_DIR)

import verify_v16_sample_isolation as iso_verifier

NNUE_VERSION = 3
INPUT_DIM = 72
HIDDEN1 = 128
HIDDEN2 = 64
OUTPUT_DIM = 3
DEFAULT_HEAD_WEIGHTS = [1.0, -1.2, -0.35]
DEFAULT_ALPHA = 15.0
DEFAULT_SCALE = 1.0
STD_FLOOR = 1e-4
ENEMY_HP_CAP = 5000.0


def _clamp(v: float, lo: float, hi: float) -> float:
    if v < lo:
        return lo
    if v > hi:
        return hi
    return v


def reconstruct_features_72(rec: dict) -> np.ndarray:
    """
    Reconstruct the exact 72-dim float32 feature vector matching C#
    CombatNnueEvaluator5_193.ExtractFeaturesV3.
    """
    dst = np.zeros(INPUT_DIM, dtype=np.float32)
    nnue56 = rec.get("nnue56") or []
    for i in range(min(56, len(nnue56))):
        v = float(nnue56[i])
        dst[i] = 0.0 if (math.isnan(v) or math.isinf(v)) else v
    dst[23] = min(float(dst[23]), ENEMY_HP_CAP / 200.0)
    dst[24] = min(float(dst[24]), ENEMY_HP_CAP / 100.0)

    allies = rec.get("allies") or []
    enemies = rec.get("enemies") or []
    party_size = int(rec.get("party_size") or len(allies) or 1)
    if party_size < 1:
        party_size = 1

    actor_slot = int(rec.get("actor_slot", -1))
    nnue_actor_slot = int(rec.get("nnue_actor_slot", -1))
    view_slot = actor_slot if actor_slot >= 0 else nnue_actor_slot

    alive_enemies = [e for e in enemies if isinstance(e, dict) and float(e.get("hp", 0) or 0) > 0.0]
    board_cleared = len(alive_enemies) == 0

    alive_count = 0
    below50 = 0
    below35 = 0
    lethal_count = 0
    min1 = 2.0
    min2 = 2.0
    team_net_inc = 0.0
    team_raw_inc = 0.0
    team_block = 0.0
    team_scaling = 0.0
    team_potions = 0

    actor_alive = False
    actor_hp_ratio = 2.0
    actor_final_block = 0.0
    actor_final_raw_inc = 0.0

    for a in allies:
        if not isinstance(a, dict):
            continue
        alive = int(a.get("alive", 0) or 0)
        hp = max(0.0, float(a.get("hp", 0) or 0))
        if alive != 1 or hp <= 0.0:
            continue
        max_hp = max(1.0, float(a.get("max_hp", 1) or 1))
        hp_ratio = _clamp(hp / max_hp, 0.0, 1.0)

        alive_count += 1
        if hp_ratio <= min1:
            min2 = min1
            min1 = hp_ratio
        elif hp_ratio < min2:
            min2 = hp_ratio
        if hp_ratio < 0.5:
            below50 += 1
        if hp_ratio < 0.35:
            below35 += 1

        blk = max(0.0, float(a.get("block", 0) or 0))
        p_raw = 0.0 if board_cleared else max(0.0, float(a.get("raw_incoming", 0) or 0))
        p_net = 0.0 if board_cleared else max(0.0, float(a.get("net_incoming", 0) or 0))

        slot = int(a.get("slot", -1))
        if slot == view_slot:
            actor_alive = True
            actor_hp_ratio = hp_ratio
            actor_final_block = blk
            actor_final_raw_inc = p_raw

        team_block += blk
        team_raw_inc += p_raw
        team_net_inc += p_net
        if (not board_cleared) and p_net >= hp:
            lethal_count += 1

        p_str = float(a.get("str", 0) or 0)
        p_dex = float(a.get("dex", 0) or 0)
        p_foc = float(a.get("focus", 0) or 0)
        team_scaling += (p_str + p_dex + p_foc)
        team_potions += max(0, int(a.get("potions_n", 0) or 0))

    enemy_total_hp = 0.0
    enemy_total_max_hp = 0.0
    enemy_revive_or_phase = 0
    enemy_total_poison = 0.0
    enemy_total_doom = 0.0
    enemy_attack_hits = 0

    if not board_cleared:
        for e in alive_enemies:
            enemy_total_hp += min(ENEMY_HP_CAP, max(0.0, float(e.get("hp", 0) or 0)))
            enemy_total_max_hp += min(ENEMY_HP_CAP, max(0.0, float(e.get("max_hp", 0) or 0)))
            if int(e.get("has_revive_or_phase", 0) or 0) != 0:
                enemy_revive_or_phase += 1
            enemy_total_poison += max(0.0, float(e.get("poison", 0) or 0))
            enemy_total_doom += max(0.0, float(e.get("doom", 0) or 0))
            enemy_attack_hits += max(0, int(e.get("intent_hits", 0) or 0))

    second_min = 0.0
    if alive_count == 1:
        second_min = min1
    elif alive_count >= 2:
        second_min = min2

    inv_alive = (1.0 / float(alive_count)) if alive_count > 0 else 0.0
    enemy_hp_ratio = _clamp(enemy_total_hp / enemy_total_max_hp, 0.0, 1.0) if enemy_total_max_hp > 0.0 else 0.0
    dot_ratio = _clamp((enemy_total_poison + enemy_total_doom) / max(1.0, enemy_total_hp), 0.0, 2.0) if enemy_total_hp > 0.0 else 0.0
    team_blk_ratio = _clamp(team_block / max(1.0, team_raw_inc), 0.0, 2.0)
    actor_blk_ratio = _clamp(actor_final_block / max(1.0, actor_final_raw_inc), 0.0, 2.0)

    dst[56] = second_min
    dst[57] = below50 * inv_alive
    dst[58] = below35 * inv_alive
    dst[59] = team_net_inc / 100.0
    dst[60] = lethal_count * inv_alive
    dst[61] = enemy_total_max_hp / 500.0
    dst[62] = enemy_hp_ratio
    dst[63] = enemy_revive_or_phase / 4.0
    dst[64] = dot_ratio
    dst[65] = team_scaling / 20.0
    dst[66] = team_blk_ratio
    dst[67] = float(alive_count) / float(party_size)
    dst[68] = 1.0 if (actor_alive and alive_count > 0 and actor_hp_ratio <= min1 + 1e-6) else 0.0
    dst[69] = enemy_attack_hits / 12.0
    dst[70] = team_potions / 12.0
    dst[71] = actor_blk_ratio

    return dst


class NnueV3Net(nn.Module):
    """72 -> 128 (ClipReLU) -> Res(128->128, ClipReLU) -> 64 (ClipReLU) -> 3 heads."""

    def __init__(self) -> None:
        super().__init__()
        self.fc1 = nn.Linear(INPUT_DIM, HIDDEN1)
        self.fcr = nn.Linear(HIDDEN1, HIDDEN1)
        self.fc2 = nn.Linear(HIDDEN1, HIDDEN2)
        self.fc3 = nn.Linear(HIDDEN2, OUTPUT_DIM)

    def forward(self, x_norm: torch.Tensor) -> torch.Tensor:
        h1 = torch.clamp(self.fc1(x_norm), 0.0, 1.0)
        h1_res = torch.clamp(h1 + self.fcr(h1), 0.0, 1.0)
        h2 = torch.clamp(self.fc2(h1_res), 0.0, 1.0)
        return self.fc3(h2)


def forward_v3_from_weights_dict(weights: dict, raw72: np.ndarray) -> Tuple[float, float, float, float]:
    """
    Reference float32 forward pass directly from an exported JSON weight dictionary,
    matching C# CombatNnueEvaluator5_193.ForwardRawV3.
    Returns (combined, p_win, hp_loss_hat, rem_turns_hat).
    """
    mean = np.asarray(weights["mean"], dtype=np.float32)
    std = np.asarray(weights["std"], dtype=np.float32)
    std = np.where(std < 1e-5, 1e-4, std).astype(np.float32)
    x = np.asarray(raw72, dtype=np.float32)
    xn = np.clip((x - mean) / std, -5.0, 5.0)

    w1 = np.asarray(weights["w1"], dtype=np.float32).reshape(HIDDEN1, INPUT_DIM)
    b1 = np.asarray(weights["b1"], dtype=np.float32)
    wr = np.asarray(weights["wr"], dtype=np.float32).reshape(HIDDEN1, HIDDEN1)
    br = np.asarray(weights["br"], dtype=np.float32)
    w2 = np.asarray(weights["w2"], dtype=np.float32).reshape(HIDDEN2, HIDDEN1)
    b2 = np.asarray(weights["b2"], dtype=np.float32)
    w3 = np.asarray(weights["w3"], dtype=np.float32).reshape(OUTPUT_DIM, HIDDEN2)
    b3 = np.asarray(weights["b3"], dtype=np.float32)
    hw = [float(v) for v in weights.get("head_weights", DEFAULT_HEAD_WEIGHTS)]

    h1 = np.clip(w1 @ xn + b1, 0.0, 1.0)
    h1_res = np.clip(h1 + (wr @ h1 + br), 0.0, 1.0)
    h2 = np.clip(w2 @ h1_res + b2, 0.0, 1.0)
    out = w3 @ h2 + b3

    win_logit = _clamp(float(out[0]), -20.0, 20.0)
    p_win = 1.0 / (1.0 + math.exp(-win_logit))
    hp_loss_hat = _clamp(float(out[1]), 0.0, 2.0)
    rem_turns_hat = _clamp(float(out[2]), 0.0, 2.0)
    lin = hw[0] * (2.0 * p_win - 1.0) + hw[1] * hp_loss_hat + hw[2] * rem_turns_hat
    combined = math.tanh(lin)
    return combined, p_win, hp_loss_hat, rem_turns_hat


def compute_auroc(y_true: np.ndarray, y_score: np.ndarray) -> float:
    """Rank-based AUROC without external dependencies. Returns NaN if single class."""
    y_true = np.asarray(y_true, dtype=np.float64)
    y_score = np.asarray(y_score, dtype=np.float64)
    n_pos = int(np.sum(y_true > 0.5))
    n_neg = int(len(y_true) - n_pos)
    if n_pos == 0 or n_neg == 0:
        return float("nan")
    order = np.argsort(y_score)
    ranks = np.empty(len(y_score), dtype=np.float64)
    i = 0
    n = len(y_score)
    while i < n:
        j = i
        while j + 1 < n and y_score[order[j + 1]] == y_score[order[i]]:
            j += 1
        avg_rank = 0.5 * (i + j) + 1.0
        for k in range(i, j + 1):
            ranks[order[k]] = avg_rank
        i = j + 1
    sum_pos_ranks = float(np.sum(ranks[y_true > 0.5]))
    return (sum_pos_ranks - n_pos * (n_pos + 1) / 2.0) / float(n_pos * n_neg)


def load_samples(data_dir: str, boss_weight: float, act23_weight: float) -> List[dict]:
    root = Path(data_dir)
    files = sorted(root.rglob("samples_*.jsonl"))
    rows: List[dict] = []
    for fp in files:
        with fp.open("r", encoding="utf-8") as fh:
            for line in fh:
                line = line.strip()
                if not line:
                    continue
                rec = json.loads(line)
                x72 = reconstruct_features_72(rec)
                seed_int = int(str(rec["seed"]).strip())
                team_max_hp = max(1.0, float(rec.get("team_max_hp", 1) or 1))
                team_hp_now = max(0.0, float(rec.get("team_hp_now", 0) or 0))
                y_win = float(rec["fight_won"])
                y_hp_mc = _clamp(float(rec.get("team_hp_loss_remaining", 0) or 0) / team_max_hp, 0.0, 2.0)
                y_ttk_mc = _clamp(float(rec.get("remaining_turns", 0) or 0) / 15.0, 0.0, 2.0)

                w = 1.0
                room_type = str(rec.get("room_type", "")).lower()
                act = int(rec.get("act", 0) or 0)
                if room_type == "boss":
                    w *= boss_weight
                if act >= 2:
                    w *= act23_weight

                rows.append({
                    "x": x72,
                    "seed": seed_int,
                    "battle_key": f"{seed_int}:{rec.get('battle_id', '')}",
                    "round": int(rec.get("round", 0) or 0),
                    "phase_ord": 0 if str(rec.get("phase", "")) == "actor_turn_end" else 1,
                    "actor_slot": int(rec.get("actor_slot", -1)),
                    "team_hp_now": team_hp_now,
                    "team_max_hp": team_max_hp,
                    "y_win": y_win,
                    "y_hp_mc": y_hp_mc,
                    "y_ttk_mc": y_ttk_mc,
                    "weight": w,
                })
    return rows


def split_by_seed(rows: List[dict], val_frac: float, split_seed: int) -> Tuple[List[dict], List[dict]]:
    seeds = sorted(set(r["seed"] for r in rows))
    rng = random.Random(split_seed)
    if len(seeds) >= 2:
        rng.shuffle(seeds)
        n_val = max(1, int(round(len(seeds) * val_frac)))
        if n_val >= len(seeds):
            n_val = len(seeds) - 1
        val_seeds = set(seeds[:n_val])
        train_rows = [r for r in rows if r["seed"] not in val_seeds]
        val_rows = [r for r in rows if r["seed"] in val_seeds]
        return train_rows, val_rows

    # Fallback when input has only 1 seed: split by battle_key
    bkeys = sorted(set(r["battle_key"] for r in rows))
    rng.shuffle(bkeys)
    if len(bkeys) >= 2:
        n_val = max(1, int(round(len(bkeys) * val_frac)))
        if n_val >= len(bkeys):
            n_val = len(bkeys) - 1
        val_bkeys = set(bkeys[:n_val])
        train_rows = [r for r in rows if r["battle_key"] not in val_bkeys]
        val_rows = [r for r in rows if r["battle_key"] in val_bkeys]
        return train_rows, val_rows

    return rows, rows


def build_battle_round_transitions(train_rows: List[dict]) -> Dict[int, Tuple[int, float]]:
    """
    For each train row index i, map to (next_round_anchor_idx, delta_hp_ratio)
    within the same battle_key, where next_round_anchor_idx is the first sample
    in the next available round > round[i].
    """
    by_battle: Dict[str, List[int]] = defaultdict(list)
    for idx, r in enumerate(train_rows):
        by_battle[r["battle_key"]].append(idx)

    transitions: Dict[int, Tuple[int, float]] = {}
    for _, idxs in by_battle.items():
        idxs.sort(key=lambda i: (train_rows[i]["round"], train_rows[i]["phase_ord"], train_rows[i]["actor_slot"]))
        # Group by round -> representative anchor (first sample of that round)
        round_to_anchor: Dict[int, int] = {}
        rounds_sorted: List[int] = []
        for i in idxs:
            rd = train_rows[i]["round"]
            if rd not in round_to_anchor:
                round_to_anchor[rd] = i
                rounds_sorted.append(rd)
        next_round_map: Dict[int, int] = {}
        for k in range(len(rounds_sorted) - 1):
            next_round_map[rounds_sorted[k]] = round_to_anchor[rounds_sorted[k + 1]]
        for i in idxs:
            rd = train_rows[i]["round"]
            nxt = next_round_map.get(rd)
            if nxt is not None:
                hp_now = train_rows[i]["team_hp_now"]
                hp_nxt = train_rows[nxt]["team_hp_now"]
                max_hp = train_rows[i]["team_max_hp"]
                delta_hp = max(0.0, hp_now - hp_nxt) / max(1.0, max_hp)
                transitions[i] = (nxt, delta_hp)
    return transitions


def compute_td_lambda_targets(
    model: NnueV3Net,
    x_train_norm: torch.Tensor,
    train_rows: List[dict],
    transitions: Dict[int, Tuple[int, float]],
    td_lambda: float,
    device: torch.device,
) -> Tuple[np.ndarray, np.ndarray]:
    """
    Compute hybrid MC + TD(lambda) targets for win and hp_loss across battle trajectories.
    """
    n = len(train_rows)
    y_win_mc = np.array([r["y_win"] for r in train_rows], dtype=np.float32)
    y_hp_mc = np.array([r["y_hp_mc"] for r in train_rows], dtype=np.float32)
    if td_lambda >= 0.999 or not transitions:
        return y_win_mc, y_hp_mc

    model.eval()
    with torch.no_grad():
        preds = model(x_train_norm.to(device)).cpu().numpy()
    p_win_hat = 1.0 / (1.0 + np.exp(-np.clip(preds[:, 0], -20.0, 20.0)))
    hp_loss_hat = np.clip(preds[:, 1], 0.0, 2.0)

    # Evaluate in descending round order so recursive TD(lambda) propagates cleanly
    order_desc = sorted(range(n), key=lambda i: train_rows[i]["round"], reverse=True)
    g_win = y_win_mc.copy()
    g_hp = y_hp_mc.copy()

    lam = float(_clamp(td_lambda, 0.0, 1.0))
    for i in order_desc:
        tr = transitions.get(i)
        if tr is None:
            continue
        nxt, delta_hp = tr
        td1_hp = _clamp(delta_hp + float(hp_loss_hat[nxt]), 0.0, 2.0)
        mc_tail_hp = _clamp(delta_hp + float(g_hp[nxt]), 0.0, 2.0)
        g_hp[i] = (1.0 - lam) * td1_hp + lam * mc_tail_hp
        g_win[i] = (1.0 - lam) * float(p_win_hat[nxt]) + lam * float(g_win[nxt])

    return g_win.astype(np.float32), g_hp.astype(np.float32)


def _round_sig6(arr: np.ndarray) -> List[float]:
    return [float(f"{float(v):.6g}") for v in arr.reshape(-1)]


def export_v3_json(
    model: NnueV3Net,
    mean: np.ndarray,
    std: np.ndarray,
    out_path: Path,
    head_weights: List[float],
    alpha: float,
    scale: float,
    meta: dict,
) -> dict:
    sd = model.state_dict()
    w1 = sd["fc1.weight"].detach().cpu().numpy()  # (128, 72)
    b1 = sd["fc1.bias"].detach().cpu().numpy()    # (128,)
    wr = sd["fcr.weight"].detach().cpu().numpy()  # (128, 128)
    br = sd["fcr.bias"].detach().cpu().numpy()    # (128,)
    w2 = sd["fc2.weight"].detach().cpu().numpy()  # (64, 128)
    b2 = sd["fc2.bias"].detach().cpu().numpy()    # (64,)
    w3 = sd["fc3.weight"].detach().cpu().numpy()  # (3, 64)
    b3 = sd["fc3.bias"].detach().cpu().numpy()    # (3,)

    param_count = (
        w1.size + b1.size + wr.size + br.size + w2.size + b2.size + w3.size + b3.size
    )
    payload = {
        "schema": "aiteammate_nnue_value_v3",
        "nnue_version": NNUE_VERSION,
        "input_dim": INPUT_DIM,
        "hidden1": HIDDEN1,
        "hidden2": HIDDEN2,
        "output_dim": OUTPUT_DIM,
        "param_count": int(param_count),
        "alpha": float(alpha),
        "scale": float(scale),
        "head_weights": [float(f"{float(v):.6g}") for v in head_weights],
        "mean": _round_sig6(mean),
        "std": _round_sig6(std),
        "w1": _round_sig6(w1),
        "b1": _round_sig6(b1),
        "wr": _round_sig6(wr),
        "br": _round_sig6(br),
        "w2": _round_sig6(w2),
        "b2": _round_sig6(b2),
        "w3": _round_sig6(w3),
        "b3": _round_sig6(b3),
        "meta": meta,
    }
    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("w", encoding="utf-8") as fh:
        json.dump(payload, fh, ensure_ascii=False, separators=(",", ":"))
    return payload


def parse_args(argv=None) -> argparse.Namespace:
    ap = argparse.ArgumentParser(description="Train v1.6.0 NNUE v3 (72d residual MLP, 3 heads) with PyTorch.")
    ap.add_argument("--data-dir", required=True, help="Directory containing samples_*.jsonl files")
    ap.add_argument(
        "--out",
        default=r"F:\dev\AiTeammate\scratch\exp_v16\stage1_models\nnue_v3_candidate.json",
        help="Output JSON path (never write to frozen mod/ weights)",
    )
    ap.add_argument("--diagnosis-md", default=iso_verifier.DEFAULT_DIAGNOSIS_MD, help="Path to v14_diagnosis.md")
    ap.add_argument("--epochs", type=int, default=40, help="Training epochs (default 40)")
    ap.add_argument("--mc-warmup-epochs", type=int, default=1, help="Initial pure-MC epochs before TD(lambda) (default 1)")
    ap.add_argument("--td-lambda", type=float, default=0.7, help="TD(lambda) blending factor (default 0.7)")
    ap.add_argument("--batch-size", type=int, default=256, help="Mini-batch size (default 256)")
    ap.add_argument("--lr", type=float, default=1.5e-3, help="AdamW learning rate (default 1.5e-3)")
    ap.add_argument("--weight-decay", type=float, default=1e-4, help="AdamW weight decay (default 1e-4)")
    ap.add_argument("--boss-weight", type=float, default=3.0, help="Sample weight multiplier for boss rooms (default 3.0)")
    ap.add_argument("--act23-weight", type=float, default=1.5, help="Sample weight multiplier for Act 2/3 (default 1.5)")
    ap.add_argument("--val-frac", type=float, default=0.1, help="Seed-grouped validation fraction (default 0.1)")
    ap.add_argument("--seed", type=int, default=42, help="Random seed (default 42)")
    ap.add_argument("--alpha", type=float, default=DEFAULT_ALPHA, help="Residual alpha scale (default 15.0)")
    ap.add_argument("--scale", type=float, default=DEFAULT_SCALE, help="Residual scale (default 1.0)")
    ap.add_argument("--device", choices=["auto", "cuda", "cpu"], default="auto", help="Compute device (default auto)")
    return ap.parse_args(argv)


def main(argv=None) -> int:
    args = parse_args(argv)
    t0 = time.perf_counter()

    # Safety guard: refuse writing to frozen mod/*.json
    out_path = Path(args.out).resolve()
    if out_path.parent.name.lower() == "mod" and out_path.suffix.lower() == ".json":
        print(f"[FAIL] Refusing to overwrite frozen mod weight file: {out_path}", file=sys.stderr)
        return 2

    # 1. Hard seed-isolation check before touching any training data
    iso_rc, iso_summary = iso_verifier.verify_sample_dir(args.data_dir, diagnosis_md=args.diagnosis_md)
    if iso_rc != 0:
        print("[FAIL] Aborting training due to seed isolation / schema verification failure.", file=sys.stderr)
        return iso_rc

    # 2. Device selection
    if args.device == "cuda":
        if not torch.cuda.is_available():
            print("[FAIL] --device cuda requested, but CUDA is not available.", file=sys.stderr)
            return 2
        device = torch.device("cuda")
    elif args.device == "cpu":
        device = torch.device("cpu")
    else:
        device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

    dev_desc = torch.cuda.get_device_name(0) if device.type == "cuda" else "CPU"
    print(f"[train_v3] device={device} ({dev_desc}) torch={torch.__version__}")

    # Determinism
    random.seed(args.seed)
    np.random.seed(args.seed)
    torch.manual_seed(args.seed)
    if device.type == "cuda":
        torch.cuda.manual_seed_all(args.seed)

    # 3. Load & reconstruct 72d features
    rows = load_samples(args.data_dir, boss_weight=args.boss_weight, act23_weight=args.act23_weight)
    if len(rows) < 2:
        print(f"[FAIL] Not enough samples to train: {len(rows)}", file=sys.stderr)
        return 2

    train_rows, val_rows = split_by_seed(rows, val_frac=args.val_frac, split_seed=args.seed)
    train_seeds = sorted(set(r["seed"] for r in train_rows))
    val_seeds = sorted(set(r["seed"] for r in val_rows))
    if len(set(r["seed"] for r in rows)) >= 2:
        assert set(train_seeds).isdisjoint(set(val_seeds)), "Seed leakage detected between train and val!"
    print(
        f"[train_v3] loaded={len(rows)} train={len(train_rows)} ({len(train_seeds)} seeds) "
        f"val={len(val_rows)} ({len(val_seeds)} seeds)"
    )

    x_train_raw = np.stack([r["x"] for r in train_rows], axis=0).astype(np.float32)
    x_val_raw = np.stack([r["x"] for r in val_rows], axis=0).astype(np.float32)

    mean = np.mean(x_train_raw, axis=0).astype(np.float32)
    std = np.std(x_train_raw, axis=0).astype(np.float32)
    std = np.maximum(std, STD_FLOOR).astype(np.float32)

    x_train_norm = np.clip((x_train_raw - mean) / std, -5.0, 5.0).astype(np.float32)
    x_val_norm = np.clip((x_val_raw - mean) / std, -5.0, 5.0).astype(np.float32)

    x_tr_t = torch.from_numpy(x_train_norm)
    x_va_t = torch.from_numpy(x_val_norm).to(device)
    w_tr_t = torch.tensor([r["weight"] for r in train_rows], dtype=torch.float32)
    y_ttk_tr_t = torch.tensor([r["y_ttk_mc"] for r in train_rows], dtype=torch.float32)

    y_win_val = np.array([r["y_win"] for r in val_rows], dtype=np.float32)
    y_hp_val = np.array([r["y_hp_mc"] for r in val_rows], dtype=np.float32)
    y_ttk_val = np.array([r["y_ttk_mc"] for r in val_rows], dtype=np.float32)

    transitions = build_battle_round_transitions(train_rows)

    # 4. Train multi-task residual MLP
    model = NnueV3Net().to(device)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=args.weight_decay)
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=max(1, args.epochs))

    n_train = len(train_rows)
    batch_size = max(1, min(args.batch_size, n_train))
    best_val_loss = float("inf")
    best_state = None

    for epoch in range(1, args.epochs + 1):
        if epoch <= args.mc_warmup_epochs:
            y_win_np = np.array([r["y_win"] for r in train_rows], dtype=np.float32)
            y_hp_np = np.array([r["y_hp_mc"] for r in train_rows], dtype=np.float32)
        else:
            y_win_np, y_hp_np = compute_td_lambda_targets(
                model, x_tr_t, train_rows, transitions, args.td_lambda, device
            )

        y_win_t = torch.from_numpy(y_win_np)
        y_hp_t = torch.from_numpy(y_hp_np)

        model.train()
        perm = torch.randperm(n_train)
        ep_loss_sum = 0.0
        ep_count = 0

        for start in range(0, n_train, batch_size):
            idx = perm[start:start + batch_size]
            bx = x_tr_t[idx].to(device)
            bw = w_tr_t[idx].to(device)
            by_win = y_win_t[idx].to(device)
            by_hp = y_hp_t[idx].to(device)
            by_ttk = y_ttk_tr_t[idx].to(device)

            out = model(bx)
            l_win = F.binary_cross_entropy_with_logits(out[:, 0], by_win, reduction="none")
            l_hp = F.smooth_l1_loss(out[:, 1], by_hp, reduction="none", beta=0.25)
            l_ttk = F.smooth_l1_loss(out[:, 2], by_ttk, reduction="none", beta=0.25)

            loss = ((l_win + 1.5 * l_hp + 0.5 * l_ttk) * bw).mean()
            optimizer.zero_grad()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 2.0)
            optimizer.step()

            ep_loss_sum += float(loss.item()) * len(idx)
            ep_count += len(idx)

        scheduler.step()

        # Validation pass
        model.eval()
        with torch.no_grad():
            v_out = model(x_va_t).cpu().numpy()
        v_logit = np.clip(v_out[:, 0], -20.0, 20.0)
        v_pwin = 1.0 / (1.0 + np.exp(-v_logit))
        v_hp = np.clip(v_out[:, 1], 0.0, 2.0)
        v_ttk = np.clip(v_out[:, 2], 0.0, 2.0)

        v_bce = float(np.mean(
            -(y_win_val * np.log(np.clip(v_pwin, 1e-6, 1.0 - 1e-6))
              + (1.0 - y_win_val) * np.log(np.clip(1.0 - v_pwin, 1e-6, 1.0 - 1e-6)))
        ))
        v_hp_mae = float(np.mean(np.abs(v_hp - y_hp_val)))
        v_ttk_mae = float(np.mean(np.abs(v_ttk - y_ttk_val)))
        v_score = v_bce + 1.5 * v_hp_mae + 0.5 * v_ttk_mae

        if v_score < best_val_loss:
            best_val_loss = v_score
            best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}

        if epoch == 1 or epoch == args.epochs or epoch % max(1, args.epochs // 5) == 0:
            mode = "MC" if epoch <= args.mc_warmup_epochs else f"TD({args.td_lambda:.2f})"
            print(
                f"[train_v3] epoch {epoch:3d}/{args.epochs} [{mode}] "
                f"train_loss={ep_loss_sum / max(1, ep_count):.4f} "
                f"val_bce={v_bce:.4f} val_hp_mae={v_hp_mae:.4f} val_ttk_mae={v_ttk_mae:.4f}"
            )

    if best_state is not None:
        model.load_state_dict(best_state)
    model.eval()

    # Final validation metrics
    with torch.no_grad():
        v_out = model(x_va_t).cpu().numpy()
    v_logit = np.clip(v_out[:, 0], -20.0, 20.0)
    v_pwin = 1.0 / (1.0 + np.exp(-v_logit))
    v_hp = np.clip(v_out[:, 1], 0.0, 2.0)
    v_ttk = np.clip(v_out[:, 2], 0.0, 2.0)

    val_auroc = compute_auroc(y_win_val, v_pwin)
    val_brier = float(np.mean((v_pwin - y_win_val) ** 2))
    val_hp_mae = float(np.mean(np.abs(v_hp - y_hp_val)))
    val_hp_rmse = float(math.sqrt(float(np.mean((v_hp - y_hp_val) ** 2))))
    val_ttk_mae = float(np.mean(np.abs(v_ttk - y_ttk_val)))

    elapsed = time.perf_counter() - t0
    meta = {
        "train_samples": len(train_rows),
        "val_samples": len(val_rows),
        "train_seeds": len(train_seeds),
        "val_seeds": len(val_seeds),
        "epochs": int(args.epochs),
        "td_lambda": float(args.td_lambda),
        "boss_weight": float(args.boss_weight),
        "act23_weight": float(args.act23_weight),
        "device": dev_desc,
        "elapsed_sec": round(elapsed, 3),
        "val_win_auroc": None if math.isnan(val_auroc) else round(val_auroc, 6),
        "val_win_brier": round(val_brier, 6),
        "val_hp_loss_mae": round(val_hp_mae, 6),
        "val_hp_loss_rmse": round(val_hp_rmse, 6),
        "val_rem_turns_mae": round(val_ttk_mae, 6),
    }

    payload = export_v3_json(
        model=model,
        mean=mean,
        std=std,
        out_path=out_path,
        head_weights=list(DEFAULT_HEAD_WEIGHTS),
        alpha=args.alpha,
        scale=args.scale,
        meta=meta,
    )
    file_kb = out_path.stat().st_size / 1024.0

    print("")
    print("[train_v3] === EXPORT SUMMARY ===")
    print(f"  out_path          : {out_path}")
    print(f"  file_size         : {file_kb:.1f} KB ({out_path.stat().st_size} bytes)")
    print(f"  param_count       : {payload['param_count']}")
    print(f"  device            : {device} ({dev_desc})")
    print(f"  elapsed_sec       : {elapsed:.2f}s")
    print(f"  val Win AUROC     : {'N/A (single class)' if math.isnan(val_auroc) else f'{val_auroc:.4f}'}")
    print(f"  val Win Brier     : {val_brier:.4f}")
    print(f"  val HP Loss MAE   : {val_hp_mae:.4f} (RMSE={val_hp_rmse:.4f})")
    print(f"  val Rem Turns MAE : {val_ttk_mae:.4f} (scaled /15; raw turns={val_ttk_mae * 15.0:.2f})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
