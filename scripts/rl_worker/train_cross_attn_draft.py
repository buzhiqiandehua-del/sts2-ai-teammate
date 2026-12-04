#!/usr/bin/env python3
"""
Directive #5.208 Task 2: Pure-Python 2-head Scaled Dot-Product Cross-Attention
offline trainer for dual-player drafting & build evaluation.

- 22-dim unified entity tokens (18-dim card/relic-left-aligned + 4-dim role one-hot)
- W_q, W_k, W_v: 22 -> 24 (H=2 heads, d_k=12)
- Rho: [attn_out(24), mean_out(24), q_proj(24), ctx(10)] = 82 -> 64 -> 32 -> 1 -> tanh
- Leave-One-Out (LOO) Query x Context samples from 4,600+ BattleTraces + HumanArchive + HumanMacroArchive
- Strict battle-file-level 80/20 split, Adam + L2 + early stopping, 5 golden samples exported.
"""

import argparse
import json
import math
import os
import random
import sys
import time

try:
    import numpy as np
    _HAS_NUMPY = True
except ImportError:
    np = None
    _HAS_NUMPY = False

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import train_deepsets_draft as tds  # noqa: E402
from train_from_traces import (  # noqa: E402
    apply_party_balance_to_samples,
    compute_recency_weight,
    format_recency_stats,
    is_human_archive_path,
)

VERSION = 2
TOKEN_DIM = 22
ATTN_DIM = 24
HEADS = 2
HEAD_DIM = 12
MAX_ENTITIES = 96
CTX_DIM = 11
RHO_IN_DIM = ATTN_DIM * 3 + CTX_DIM  # 83
RHO_H1 = 64
RHO_H2 = 32
ALPHA = 18.0
SCALE = 1.0
INV_SQRT_D = 1.0 / math.sqrt(HEAD_DIM)


def clamp(x, lo, hi):
    return lo if x < lo else (hi if x > hi else x)


def clamp01(x):
    return 0.0 if x < 0.0 else (1.0 if x > 1.0 else x)


def encode_card_token(card18, is_self, is_ally, is_query):
    return list(card18[:18]) + [1.0 if is_self else 0.0, 1.0 if is_ally else 0.0, 0.0, 1.0 if is_query else 0.0]


def encode_relic_token(relic12, is_query):
    return list(relic12[:12]) + [0.0] * 6 + [0.0, 0.0, 1.0, 1.0 if is_query else 0.0]


def is_basic_card(cid):
    u = str(cid or "").upper()
    return u.startswith("STRIKE_") or u.startswith("DEFEND_")


def build_cross_attn_samples(trace_dir, macro_dir, card_ema, seed=5208):
    files = tds.collect_dedup_battle_files(trace_dir)
    rng = random.Random(seed)
    now_ts = time.time()
    recency_weights = []
    train_samples, val_samples = [], []
    battles_with_relics = 0

    for path in files:
        recency_w = compute_recency_weight(path, now_ts=now_ts, is_human=is_human_archive_path(path))
        recency_weights.append(recency_w)
        events = []
        try:
            with open(path, "r", encoding="utf-8-sig", errors="ignore") as fh:
                for line in fh:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        events.append(json.loads(line))
                    except Exception:
                        continue
        except OSError:
            continue
        if not events:
            continue

        start = next((e for e in events if isinstance(e, dict) and e.get("ev") == "battle_start"), None)
        end = next((e for e in reversed(events) if isinstance(e, dict) and e.get("ev") == "battle_end"), None)
        if not start or not end:
            continue
        start_players = [p for p in (start.get("players") or []) if isinstance(p, dict)]
        end_players = [p for p in (end.get("players") or []) if isinstance(p, dict)]
        if not start_players:
            continue

        if any(p.get("relics") for p in start_players):
            battles_with_relics += 1

        result = str(end.get("result", "")).lower()
        if result not in ("win", "lose"):
            continue

        start_hp = sum(max(0.0, float(p.get("hp", 0))) for p in start_players)
        end_hp = sum(max(0.0, float(p.get("hp", 0))) for p in end_players) if end_players else start_hp
        loss_ratio = clamp((start_hp - end_hp) / max(1.0, start_hp), 0.0, 1.0)
        act = int(start.get("act", 1) or 1)
        room_type = str(start.get("room_type", "")).lower()
        enemies = [str(en.get("id", "")).upper() for en in (start.get("enemies") or []) if isinstance(en, dict)]
        is_boss = "boss" in room_type or any(e in tds.BOSS_IDS for e in enemies)
        boss_vantom = any("VANTOM" in e for e in enemies)
        human = any(str(e.get("actor_control", "")).lower() in ("human_local", "human_remote") for e in events)

        deck_avg = sum(len(p.get("deck", []) or []) for p in start_players) / max(1, len(start_players))
        floor_est = max(1, min(50, int(round((act - 1) * 17 + max(0, deck_avg - 10) * 1.5 + 1))))
        if result == "win":
            y = clamp(max(0.15, 1.0 - 0.75 * loss_ratio) + 0.15 * min(1.0, (act - 1) * 0.5 + floor_est / 34.0), -1.0, 1.0)
        else:
            y = clamp(-1.0 + 0.25 * min(1.0, floor_est / 34.0), -1.0, 1.0)

        team_relic_ids = []
        for p in start_players:
            for r in (p.get("relics", []) or []):
                team_relic_ids.append(r)

        is_val = (tds.stable_hash(os.path.basename(path)) % 5 == 0)
        target_bucket = val_samples if is_val else train_samples

        party_size = max(2, min(4, int(start.get("party_size") or len(start_players) or 2)))
        for idx, me in enumerate(start_players):
            hp = float(me.get("hp", 0))
            if hp <= 0:
                continue
            max_hp = max(1.0, float(me.get("max_hp", 1)))
            self_raw = list(me.get("deck", []) or [])
            if not self_raw:
                continue
            ally = next((p for j, p in enumerate(start_players) if j != idx and float(p.get("hp", 0)) > 0), None)
            ally_raw = list(ally.get("deck", []) or []) if ally else []
            ally_hp_r = (float(ally.get("hp", 0)) / max(1.0, float(ally.get("max_hp", 1)))) if ally else 0.0
            ctx = tds.extract_context(
                act, floor_est, len(self_raw), len(ally_raw), hp / max_hp, ally_hp_r,
                boss_vantom, False, False, str(me.get("character", "")), party_size=party_size,
            )
            w = 2.5 if human else 1.0
            if act >= 2 or is_boss:
                w *= 1.5
            w *= recency_w

            non_basic_indices = [ci for ci, cid in enumerate(self_raw) if not is_basic_card(cid)]
            if not non_basic_indices:
                non_basic_indices = [0]
            if len(non_basic_indices) > 2:
                non_basic_indices = rng.sample(non_basic_indices, 2)

            ally_tokens = [encode_card_token(tds.extract_card_features(c, card_ema), False, True, False) for c in ally_raw]
            relic_tokens = [encode_relic_token(tds.extract_relic_features(r), False) for r in team_relic_ids]

            for q_idx in non_basic_indices:
                q_tok = encode_card_token(tds.extract_card_features(self_raw[q_idx], card_ema), True, False, True)
                ents = [
                    encode_card_token(tds.extract_card_features(c, card_ema), True, False, False)
                    for ci, c in enumerate(self_raw) if ci != q_idx
                ] + ally_tokens + relic_tokens
                target_bucket.append({
                    "q": q_tok,
                    "ents": ents[:MAX_ENTITIES],
                    "ctx": ctx,
                    "party_size": party_size,
                    "y": y,
                    "w": w,
                })

    # Absorb HumanMacroArchive card_reward samples
    for hs in tds.load_human_macro_samples(macro_dir, card_ema):
        if not hs.get("self"):
            continue
        q_tok = encode_card_token(hs["self"][-1], True, False, True)
        ents = (
            [encode_card_token(c, True, False, False) for c in hs["self"][:-1]]
            + [encode_card_token(c, False, True, False) for c in hs.get("ally", [])]
            + [encode_relic_token(r, False) for r in hs.get("relics", [])]
        )
        train_samples.append({
            "q": q_tok,
            "ents": ents[:MAX_ENTITIES],
            "ctx": hs["ctx"],
            "party_size": hs.get("party_size", 2),
            "y": hs["y"],
            "w": hs["w"],
        })

    print(f"[cross_attn] {format_recency_stats(recency_weights)}")
    return train_samples, val_samples, battles_with_relics


def init_net(seed=5208):
    rng = random.Random(seed)

    def mat(rows, cols, scale=None):
        s = scale if scale is not None else (1.0 / math.sqrt(cols))
        return [rng.uniform(-s, s) for _ in range(rows * cols)]

    return {
        "w_q": mat(ATTN_DIM, TOKEN_DIM), "b_q": [0.0] * ATTN_DIM,
        "w_k": mat(ATTN_DIM, TOKEN_DIM), "b_k": [0.0] * ATTN_DIM,
        "w_v": mat(ATTN_DIM, TOKEN_DIM), "b_v": [0.0] * ATTN_DIM,
        "w_rho1": mat(RHO_H1, RHO_IN_DIM), "b_rho1": [0.0] * RHO_H1,
        "w_rho2": mat(RHO_H2, RHO_H1), "b_rho2": [0.0] * RHO_H2,
        "w_rho3": mat(1, RHO_H2), "b_rho3": [0.0],
    }


def clone_net(net):
    return {k: list(v) for k, v in net.items()}


def zero_grad():
    return {
        "w_q": [0.0] * (ATTN_DIM * TOKEN_DIM), "b_q": [0.0] * ATTN_DIM,
        "w_k": [0.0] * (ATTN_DIM * TOKEN_DIM), "b_k": [0.0] * ATTN_DIM,
        "w_v": [0.0] * (ATTN_DIM * TOKEN_DIM), "b_v": [0.0] * ATTN_DIM,
        "w_rho1": [0.0] * (RHO_H1 * RHO_IN_DIM), "b_rho1": [0.0] * RHO_H1,
        "w_rho2": [0.0] * (RHO_H2 * RHO_H1), "b_rho2": [0.0] * RHO_H2,
        "w_rho3": [0.0] * RHO_H2, "b_rho3": [0.0],
    }


def lin_proj(w, b, x, rows, cols):
    out = [0.0] * rows
    for o in range(rows):
        acc = b[o]
        row = o * cols
        for i in range(cols):
            acc += w[row + i] * x[i]
        out[o] = acc
    return out


def forward_sample(net, s):
    q_tok = s["q"]
    ents = s["ents"]
    ctx = s["ctx"]
    n = len(ents)

    q24 = lin_proj(net["w_q"], net["b_q"], q_tok, ATTN_DIM, TOKEN_DIM)
    k_list = []
    v_list = []
    mean_out = [0.0] * ATTN_DIM
    for ent in ents:
        kv = lin_proj(net["w_k"], net["b_k"], ent, ATTN_DIM, TOKEN_DIM)
        vv = lin_proj(net["w_v"], net["b_v"], ent, ATTN_DIM, TOKEN_DIM)
        k_list.append(kv)
        v_list.append(vv)
        for d in range(ATTN_DIM):
            mean_out[d] += vv[d]
    if n > 0:
        inv_n = 1.0 / n
        for d in range(ATTN_DIM):
            mean_out[d] *= inv_n

    attn_out = [0.0] * ATTN_DIM
    alphas = []
    for h in range(HEADS):
        h_off = h * HEAD_DIM
        if n == 0:
            alphas.append([])
            continue
        scores = [0.0] * n
        max_s = -1e30
        for i in range(n):
            dot = 0.0
            ki = k_list[i]
            for d in range(HEAD_DIM):
                dot += q24[h_off + d] * ki[h_off + d]
            sc = dot * INV_SQRT_D
            scores[i] = sc
            if sc > max_s:
                max_s = sc
        exps = [math.exp(sc - max_s) for sc in scores]
        sum_e = sum(exps)
        inv_e = (1.0 / sum_e) if sum_e > 1e-12 else (1.0 / n)
        al = [e * inv_e for e in exps]
        alphas.append(al)
        for i in range(n):
            ai = al[i]
            vi = v_list[i]
            for d in range(HEAD_DIM):
                attn_out[h_off + d] += ai * vi[h_off + d]

    rho_in = attn_out + mean_out + q24 + ctx
    h1_pre = lin_proj(net["w_rho1"], net["b_rho1"], rho_in, RHO_H1, RHO_IN_DIM)
    h1 = [clamp01(x) for x in h1_pre]
    h2_pre = lin_proj(net["w_rho2"], net["b_rho2"], h1, RHO_H2, RHO_H1)
    h2 = [clamp01(x) for x in h2_pre]
    out_pre = net["b_rho3"][0] + sum(net["w_rho3"][i] * h2[i] for i in range(RHO_H2))
    pred = math.tanh(out_pre)
    return pred, (q_tok, ents, q24, k_list, v_list, alphas, rho_in, h1_pre, h1, h2_pre, h2)


def backprop_sample(net, s, grad, w_scale):
    pred, cache = forward_sample(net, s)
    q_tok, ents, q24, k_list, v_list, alphas, rho_in, h1_pre, h1, h2_pre, h2 = cache
    n = len(ents)
    err = pred - s["y"]
    d_out = 2.0 * w_scale * err * (1.0 - pred * pred)

    grad["b_rho3"][0] += d_out
    d_h2 = [0.0] * RHO_H2
    for i in range(RHO_H2):
        grad["w_rho3"][i] += d_out * h2[i]
        if 0.0 < h2_pre[i] < 1.0:
            d_h2[i] = d_out * net["w_rho3"][i]

    d_h1 = [0.0] * RHO_H1
    for o in range(RHO_H2):
        do = d_h2[o]
        if do == 0.0:
            continue
        grad["b_rho2"][o] += do
        row = o * RHO_H1
        for i in range(RHO_H1):
            grad["w_rho2"][row + i] += do * h1[i]
            if 0.0 < h1_pre[i] < 1.0:
                d_h1[i] += do * net["w_rho2"][row + i]

    d_rho_in = [0.0] * RHO_IN_DIM
    for o in range(RHO_H1):
        do = d_h1[o]
        if do == 0.0:
            continue
        grad["b_rho1"][o] += do
        row = o * RHO_IN_DIM
        for i in range(RHO_IN_DIM):
            grad["w_rho1"][row + i] += do * rho_in[i]
            d_rho_in[i] += do * net["w_rho1"][row + i]

    d_attn = d_rho_in[0:ATTN_DIM]
    d_mean = d_rho_in[ATTN_DIM:ATTN_DIM * 2]
    d_q24 = list(d_rho_in[ATTN_DIM * 2:ATTN_DIM * 3])

    if n > 0:
        inv_n = 1.0 / n
        d_k_list = [[0.0] * ATTN_DIM for _ in range(n)]
        d_v_list = [[d_mean[d] * inv_n for d in range(ATTN_DIM)] for _ in range(n)]

        for h in range(HEADS):
            h_off = h * HEAD_DIM
            al = alphas[h]
            g = [0.0] * n
            g_bar = 0.0
            for i in range(n):
                ai = al[i]
                vi = v_list[i]
                gi = 0.0
                for d in range(HEAD_DIM):
                    gi += d_attn[h_off + d] * vi[h_off + d]
                    d_v_list[i][h_off + d] += ai * d_attn[h_off + d]
                g[i] = gi
                g_bar += ai * gi

            for i in range(n):
                ds = al[i] * (g[i] - g_bar) * INV_SQRT_D
                ki = k_list[i]
                for d in range(HEAD_DIM):
                    d_q24[h_off + d] += ds * ki[h_off + d]
                    d_k_list[i][h_off + d] += ds * q24[h_off + d]

        for i in range(n):
            ent = ents[i]
            dki = d_k_list[i]
            dvi = d_v_list[i]
            for o in range(ATTN_DIM):
                dk = dki[o]
                dv = dvi[o]
                grad["b_k"][o] += dk
                grad["b_v"][o] += dv
                row = o * TOKEN_DIM
                for j in range(TOKEN_DIM):
                    xj = ent[j]
                    grad["w_k"][row + j] += dk * xj
                    grad["w_v"][row + j] += dv * xj

    for o in range(ATTN_DIM):
        dq = d_q24[o]
        grad["b_q"][o] += dq
        row = o * TOKEN_DIM
        for j in range(TOKEN_DIM):
            grad["w_q"][row + j] += dq * q_tok[j]


def adam_step(net, st, grad, lr, l2, step):
    b1, b2, eps = 0.9, 0.999, 1e-8
    bc1 = 1.0 - (b1 ** step)
    bc2 = 1.0 - (b2 ** step)
    for k in net:
        m, v = st[k]
        w = net[k]
        g = grad[k]
        is_w = k.startswith("w_")
        for i in range(len(w)):
            gi = g[i] + (l2 * w[i] if is_w else 0.0)
            mi = b1 * m[i] + (1.0 - b1) * gi
            vi = b2 * v[i] + (1.0 - b2) * (gi * gi)
            m[i] = mi
            v[i] = vi
            w[i] -= lr * (mi / bc1) / (math.sqrt(vi / bc2) + eps)


def eval_samples(net, samples):
    if not samples:
        return 0.0, 0.0, 0.0
    preds = []
    ys = []
    ws = []
    for s in samples:
        p, _ = forward_sample(net, s)
        preds.append(p)
        ys.append(s["y"])
        ws.append(s["w"])
    wsum = sum(ws) or 1.0
    y_mean = sum(y * w for y, w in zip(ys, ws)) / wsum
    mse = sum(w * (p - y) ** 2 for p, y, w in zip(preds, ys, ws)) / wsum
    base_mse = sum(w * (y_mean - y) ** 2 for y, w in zip(ys, ws)) / wsum
    p_mean = sum(preds) / len(preds)
    yt_mean = sum(ys) / len(ys)
    num = sum((p - p_mean) * (y - yt_mean) for p, y in zip(preds, ys))
    den = math.sqrt(sum((p - p_mean) ** 2 for p in preds) * sum((y - yt_mean) ** 2 for y in ys))
    r = (num / den) if den > 1e-12 else 0.0
    return mse, base_mse, r


# ---------------------------------------------------------------------------
# Directive #5.231 Task 2.2: Optional NumPy vectorized forward / backward / Adam
# ---------------------------------------------------------------------------

_MAT_SHAPES = {
    "w_q": (ATTN_DIM, TOKEN_DIM),
    "w_k": (ATTN_DIM, TOKEN_DIM),
    "w_v": (ATTN_DIM, TOKEN_DIM),
    "w_rho1": (RHO_H1, RHO_IN_DIM),
    "w_rho2": (RHO_H2, RHO_H1),
}


def net_to_np(net):
    out = {}
    for k, v in net.items():
        if k in _MAT_SHAPES:
            out[k] = np.array(v, dtype=np.float64).reshape(_MAT_SHAPES[k])
        else:
            out[k] = np.array(v, dtype=np.float64)
    return out


def np_to_net(net_np):
    return {k: v.reshape(-1).tolist() for k, v in net_np.items()}


def clone_net_np(net_np):
    return {k: v.copy() for k, v in net_np.items()}


def zero_grad_np(net_np):
    return {k: np.zeros_like(v) for k, v in net_np.items()}


def pack_cross_attn_batch(samples):
    bsz = len(samples)
    lens = np.array([len(s["ents"]) for s in samples], dtype=np.int64)
    max_e = int(lens.max()) if bsz > 0 else 0
    q = np.array([s["q"] for s in samples], dtype=np.float64) if bsz > 0 else np.zeros((0, TOKEN_DIM), dtype=np.float64)
    if max_e > 0:
        ents = np.zeros((bsz, max_e, TOKEN_DIM), dtype=np.float64)
        for b, s in enumerate(samples):
            es = s["ents"]
            if es:
                ents[b, :len(es), :] = es
    else:
        ents = np.zeros((bsz, 0, TOKEN_DIM), dtype=np.float64)
    ctx = np.array([s["ctx"] for s in samples], dtype=np.float64) if bsz > 0 else np.zeros((0, CTX_DIM), dtype=np.float64)
    y = np.array([s["y"] for s in samples], dtype=np.float64)
    w = np.array([s["w"] for s in samples], dtype=np.float64)
    mask = (np.arange(max_e)[None, :] < lens[:, None]) if max_e > 0 else np.zeros((bsz, 0), dtype=np.bool_)
    return {"q": q, "ents": ents, "lens": lens, "mask": mask, "ctx": ctx, "y": y, "w": w}


def forward_batch_np(net_np, packed):
    Q = packed["q"]
    E = packed["ents"]
    lens = packed["lens"]
    mask = packed["mask"]
    bsz, M, _ = E.shape

    q24 = Q @ net_np["w_q"].T + net_np["b_q"]  # (B, 24)
    if M > 0:
        K = E @ net_np["w_k"].T + net_np["b_k"]  # (B, M, 24)
        V = E @ net_np["w_v"].T + net_np["b_v"]  # (B, M, 24)
        inv_n = np.where(lens > 0, 1.0 / np.maximum(lens, 1), 0.0)[:, None]
        mean_out = (V * mask[:, :, None]).sum(axis=1) * inv_n  # (B, 24)

        q_h = q24.reshape(bsz, HEADS, HEAD_DIM)
        k_h = K.reshape(bsz, M, HEADS, HEAD_DIM)
        v_h = V.reshape(bsz, M, HEADS, HEAD_DIM)
        scores = np.einsum("bhd,bmhd->bmh", q_h, k_h) * INV_SQRT_D  # (B, M, H)
        scores_masked = np.where(mask[:, :, None], scores, -1e30)
        max_s = scores_masked.max(axis=1, keepdims=True)
        exps = np.where(mask[:, :, None], np.exp(scores_masked - max_s), 0.0)
        sum_e = exps.sum(axis=1, keepdims=True)
        fallback = np.where(lens > 0, 1.0 / np.maximum(lens, 1), 0.0)[:, None, None]
        inv_e = np.where(sum_e > 1e-12, 1.0 / np.maximum(sum_e, 1e-30), fallback)
        alphas = exps * inv_e  # (B, M, H)
        attn_out = np.einsum("bmh,bmhd->bhd", alphas, v_h).reshape(bsz, ATTN_DIM)
    else:
        K = np.zeros((bsz, 0, ATTN_DIM), dtype=np.float64)
        V = np.zeros((bsz, 0, ATTN_DIM), dtype=np.float64)
        alphas = np.zeros((bsz, 0, HEADS), dtype=np.float64)
        mean_out = np.zeros((bsz, ATTN_DIM), dtype=np.float64)
        attn_out = np.zeros((bsz, ATTN_DIM), dtype=np.float64)

    rho_in = np.concatenate([attn_out, mean_out, q24, packed["ctx"]], axis=1)
    h1_pre = rho_in @ net_np["w_rho1"].T + net_np["b_rho1"]
    h1 = np.clip(h1_pre, 0.0, 1.0)
    h2_pre = h1 @ net_np["w_rho2"].T + net_np["b_rho2"]
    h2 = np.clip(h2_pre, 0.0, 1.0)
    out_pre = h2 @ net_np["w_rho3"] + net_np["b_rho3"][0]
    pred = np.tanh(out_pre)
    cache = (Q, E, lens, mask, q24, K, V, alphas, rho_in, h1_pre, h1, h2_pre, h2)
    return pred, cache


def backprop_batch_np(net_np, packed, grad_np, w_scale):
    pred, cache = forward_batch_np(net_np, packed)
    Q, E, lens, mask, q24, K, V, alphas, rho_in, h1_pre, h1, h2_pre, h2 = cache
    bsz, M, _ = E.shape
    d_out = 2.0 * w_scale * (pred - packed["y"]) * (1.0 - pred * pred)

    grad_np["b_rho3"][0] += d_out.sum()
    grad_np["w_rho3"] += d_out @ h2
    d_h2 = np.outer(d_out, net_np["w_rho3"]) * ((h2_pre > 0.0) & (h2_pre < 1.0))

    grad_np["b_rho2"] += d_h2.sum(axis=0)
    grad_np["w_rho2"] += d_h2.T @ h1
    d_h1 = (d_h2 @ net_np["w_rho2"]) * ((h1_pre > 0.0) & (h1_pre < 1.0))

    grad_np["b_rho1"] += d_h1.sum(axis=0)
    grad_np["w_rho1"] += d_h1.T @ rho_in
    d_rho_in = d_h1 @ net_np["w_rho1"]

    d_attn = d_rho_in[:, 0:ATTN_DIM]
    d_mean = d_rho_in[:, ATTN_DIM:ATTN_DIM * 2]
    d_q24 = d_rho_in[:, ATTN_DIM * 2:ATTN_DIM * 3].copy()

    if M > 0:
        inv_n = np.where(lens > 0, 1.0 / np.maximum(lens, 1), 0.0)[:, None, None]
        d_v_base = np.where(mask[:, :, None], d_mean[:, None, :] * inv_n, 0.0)
        d_attn_h = d_attn.reshape(bsz, HEADS, HEAD_DIM)
        v_h = V.reshape(bsz, M, HEADS, HEAD_DIM)
        k_h = K.reshape(bsz, M, HEADS, HEAD_DIM)
        q_h = q24.reshape(bsz, HEADS, HEAD_DIM)

        d_v_h = d_v_base.reshape(bsz, M, HEADS, HEAD_DIM) + alphas[:, :, :, None] * d_attn_h[:, None, :, :]
        d_v = d_v_h.reshape(bsz, M, ATTN_DIM)

        g = np.einsum("bhd,bmhd->bmh", d_attn_h, v_h)
        g_bar = (alphas * g).sum(axis=1, keepdims=True)
        ds = alphas * (g - g_bar) * INV_SQRT_D  # (B, M, H), zero on masked/empty
        d_q24 += np.einsum("bmh,bmhd->bhd", ds, k_h).reshape(bsz, ATTN_DIM)
        d_k = (ds[:, :, :, None] * q_h[:, None, :, :]).reshape(bsz, M, ATTN_DIM)

        E_2d = E.reshape(bsz * M, TOKEN_DIM)
        dK_2d = d_k.reshape(bsz * M, ATTN_DIM)
        dV_2d = d_v.reshape(bsz * M, ATTN_DIM)
        grad_np["b_k"] += dK_2d.sum(axis=0)
        grad_np["w_k"] += dK_2d.T @ E_2d
        grad_np["b_v"] += dV_2d.sum(axis=0)
        grad_np["w_v"] += dV_2d.T @ E_2d

    grad_np["b_q"] += d_q24.sum(axis=0)
    grad_np["w_q"] += d_q24.T @ Q


def adam_step_np(net_np, st_np, grad_np, lr, l2, step):
    b1, b2, eps = 0.9, 0.999, 1e-8
    bc1 = 1.0 - (b1 ** step)
    bc2 = 1.0 - (b2 ** step)
    for k in net_np:
        m, v = st_np[k]
        w = net_np[k]
        g = grad_np[k]
        gi = (g + l2 * w) if k.startswith("w_") else g
        m *= b1
        m += (1.0 - b1) * gi
        v *= b2
        v += (1.0 - b2) * (gi * gi)
        w -= lr * (m / bc1) / (np.sqrt(v / bc2) + eps)


def eval_samples_np(net_np, samples, batch_size=256):
    if not samples:
        return 0.0, 0.0, 0.0
    preds_all = []
    ys_all = []
    ws_all = []
    for start in range(0, len(samples), batch_size):
        chunk = samples[start:start + batch_size]
        packed = pack_cross_attn_batch(chunk)
        p, _ = forward_batch_np(net_np, packed)
        preds_all.append(p)
        ys_all.append(packed["y"])
        ws_all.append(packed["w"])
    preds = np.concatenate(preds_all)
    ys = np.concatenate(ys_all)
    ws = np.concatenate(ws_all)
    wsum = float(ws.sum()) or 1.0
    y_mean = float(np.sum(ys * ws)) / wsum
    mse = float(np.sum(ws * (preds - ys) ** 2)) / wsum
    base_mse = float(np.sum(ws * (y_mean - ys) ** 2)) / wsum
    p_c = preds - float(preds.mean())
    y_c = ys - float(ys.mean())
    num = float(np.sum(p_c * y_c))
    den = math.sqrt(float(np.sum(p_c ** 2)) * float(np.sum(y_c ** 2)))
    r = (num / den) if den > 1e-12 else 0.0
    return mse, base_mse, r


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--trace-dir", default=os.environ.get("AITEAMMATE_BATTLE_TRACE_DIR", os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\BattleTraces")))
    ap.add_argument("--macro-dir", default=os.environ.get("AITEAMMATE_MACRO_TRACE_DIR", os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\MacroTraces")))
    ap.add_argument("--out", default=r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\cross_attn_draft_weights.json")
    ap.add_argument("--mirror", default=r"F:\dev\AiTeammate\mod\cross_attn_draft_weights.json")
    ap.add_argument("--epochs", type=int, default=12)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--max-per-epoch", type=int, default=2048)
    ap.add_argument("--lr", type=float, default=0.002)
    ap.add_argument("--l2", type=float, default=1e-4)
    ap.add_argument("--seed", type=int, default=5208)
    args = ap.parse_args(argv)

    card_ema = tds.load_card_ema()
    train_s, val_s, battles_with_relics = build_cross_attn_samples(args.trace_dir, args.macro_dir, card_ema, args.seed)
    print(f"[cross_attn] samples train={len(train_s)} val={len(val_s)} battles_with_relics={battles_with_relics}")
    if len(train_s) < 20 or len(val_s) < 5:
        print("[cross_attn] insufficient samples")
        return 1
    apply_party_balance_to_samples(train_s, "cross_attn")

    net = init_net(args.seed)
    rng = random.Random(args.seed)
    val_eval = val_s if len(val_s) <= 1200 else rng.sample(val_s, 1200)
    best_net = clone_net(net)
    best_mse = float("inf")
    patience = 0
    step = 0

    if _HAS_NUMPY:
        print(f"[cross_attn][numpy] vectorized backend enabled (numpy={np.__version__})")
        net_np = net_to_np(net)
        st_np = {k: (np.zeros_like(v), np.zeros_like(v)) for k, v in net_np.items()}
        best_np = clone_net_np(net_np)
        for ep in range(1, args.epochs + 1):
            ep_samples = train_s if len(train_s) <= args.max_per_epoch else rng.sample(train_s, args.max_per_epoch)
            rng.shuffle(ep_samples)
            for start in range(0, len(ep_samples), args.batch):
                batch = ep_samples[start:start + args.batch]
                packed = pack_cross_attn_batch(batch)
                grad_np = zero_grad_np(net_np)
                wsum = float(packed["w"].sum()) or 1.0
                backprop_batch_np(net_np, packed, grad_np, packed["w"] / wsum)
                step += 1
                adam_step_np(net_np, st_np, grad_np, args.lr, args.l2, step)
            vmse, bmse, vr = eval_samples_np(net_np, val_eval)
            print(f"[cross_attn] epoch={ep:02d} val_mse={vmse:.4f} base_mse={bmse:.4f} pearson_r={vr:.4f}")
            if vmse < best_mse - 1e-5:
                best_mse = vmse
                best_np = clone_net_np(net_np)
                patience = 0
            else:
                patience += 1
                if patience >= 4:
                    break
        best_net = np_to_net(best_np)
        final_mse, base_mse, pearson_r = eval_samples_np(best_np, val_eval)
    else:
        st = {k: (zero_grad()[k], zero_grad()[k]) for k in net}
        for ep in range(1, args.epochs + 1):
            ep_samples = train_s if len(train_s) <= args.max_per_epoch else rng.sample(train_s, args.max_per_epoch)
            rng.shuffle(ep_samples)
            for start in range(0, len(ep_samples), args.batch):
                batch = ep_samples[start:start + args.batch]
                grad = zero_grad()
                wsum = sum(s["w"] for s in batch) or 1.0
                for s in batch:
                    backprop_sample(net, s, grad, s["w"] / wsum)
                step += 1
                adam_step(net, st, grad, args.lr, args.l2, step)

            vmse, bmse, vr = eval_samples(net, val_eval)
            print(f"[cross_attn] epoch={ep:02d} val_mse={vmse:.4f} base_mse={bmse:.4f} pearson_r={vr:.4f}")
            if vmse < best_mse - 1e-5:
                best_mse = vmse
                best_net = clone_net(net)
                patience = 0
            else:
                patience += 1
                if patience >= 4:
                    break

        final_mse, base_mse, pearson_r = eval_samples(best_net, val_eval)
    print(f"[cross_attn] final val_mse={final_mse:.4f} base_mse={base_mse:.4f} pearson_r={pearson_r:.4f}")
    if any(math.isnan(x) or math.isinf(x) for arr in best_net.values() for x in arr):
        print("[cross_attn] NaN/Inf detected in weights; aborting")
        return 1
    if final_mse >= base_mse or pearson_r <= 0.0:
        print("[cross_attn] quality gate failed; aborting export")
        return 1

    # Round weights cleanly for compact JSON
    rounded = {k: [round(x, 6) for x in v] for k, v in best_net.items()}
    golden = []
    for s in val_eval[:5]:
        out_val, _ = forward_sample(rounded, s)
        golden.append({
            "query": [round(x, 6) for x in s["q"]],
            "entities": [[round(x, 6) for x in ent] for ent in s["ents"]],
            "ctx": [round(x, 6) for x in s["ctx"]],
            "expected": round(out_val, 6),
        })

    payload = {
        "cross_attn_version": VERSION,
        "schema": "aiteammate_cross_attn_draft",
        "alpha": ALPHA,
        "scale": SCALE,
        "metrics": {
            "val_mse": round(final_mse, 6),
            "baseline_mse": round(base_mse, 6),
            "pearson_r": round(pearson_r, 6),
            "battles_with_relics": battles_with_relics,
            "train_samples": len(train_s),
            "val_samples": len(val_s),
        },
        "golden_samples": golden,
    }
    payload.update(rounded)

    for out_path in (args.out, args.mirror):
        if not out_path:
            continue
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        with open(out_path, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, separators=(",", ":"))
        print(f"[cross_attn] exported -> {out_path}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
