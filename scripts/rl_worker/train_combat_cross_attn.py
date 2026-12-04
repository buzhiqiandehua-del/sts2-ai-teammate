#!/usr/bin/env python3
"""
Directive #5.229 Task 1 (v3): 2-head Scaled Dot-Product Cross-Attention Combat Reranker
with Shared Backbone + 7 Per-Class Residual Heads + Optional NumPy Vectorized Trainer.

Matches src/CombatCrossAttnReranker5_226.cs (Version=3) bit-for-bit:
- Query tokens (max 4, Q_DIM=24): 16 numerical features + 8-dim Character Embedding.
- Key/Value tokens (max 5, K_DIM=24): 16 numerical features + 8-dim Monster ID Embedding.
- Shared Rho1 (56 -> 32) -> Shared head (w_rho2, b_rho2) + Per-Class residual (w_rho2_cls[c], b_rho2_cls[c]).
- Output: tanh(SCALE * ((w_rho2 + w_rho2_cls[c]) . h1 + b_rho2 + b_rho2_cls[c])).
- All output heads (shared + 7 per-class) are strictly zero-initialized (0 regression).
"""

import argparse
import collections
import json
import math
import os
import random
import re
import struct
import sys
import time

try:
    import numpy as np
    HAS_NUMPY = True
except ImportError:
    np = None
    HAS_NUMPY = False

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

from train_from_traces import (  # noqa: E402
    apply_party_balance_to_samples,
    compute_party_size_norm,
    compute_recency_weight,
    format_recency_stats,
    is_human_archive_path,
)
import train_nnue_value as tnv  # noqa: E402

VERSION = 4
MAX_QUERIES = 4
MAX_KEYS = 5
Q_NUM_DIM = 16
K_NUM_DIM = 16
CHAR_EMB_DIM = 8
CHAR_VOCAB_SIZE = 7
MONSTER_EMB_DIM = 8
MAX_MONSTER_TOP = 128
Q_DIM = Q_NUM_DIM + CHAR_EMB_DIM     # 24
K_DIM = K_NUM_DIM + MONSTER_EMB_DIM  # 24
ATTN_DIM = 24
HEADS = 2
HEAD_DIM = 12
CTX_DIM = 9
RHO_IN_DIM = ATTN_DIM * 2 + CTX_DIM  # 57
RHO_H1 = 32
DEFAULT_ALPHA = 45.0
SCALE = 1.0
GAMMA = 0.92


def f32(x: float) -> float:
    return struct.unpack("f", struct.pack("f", float(x)))[0]


def clamp(x: float, lo: float, hi: float) -> float:
    return lo if x < lo else (hi if x > hi else x)


def clamp01(x: float) -> float:
    return clamp(x, 0.0, 1.0)


def clamp11(x: float) -> float:
    return clamp(x, -1.0, 1.0)


def exp_num(x: float) -> float:
    return round(f32(x), 6)


_CARD_DMG_RE = re.compile(r"Dmg=(\d+)")


def resolve_char_index(char_id: str) -> int:
    if not char_id:
        return 0
    u = str(char_id).upper()
    if "IRONCLAD" in u:
        return 1
    if "SILENT" in u:
        return 2
    if "DEFECT" in u:
        return 3
    if "NECROBINDER" in u:
        return 4
    if "REGENT" in u:
        return 5
    if "FOOL" in u:
        return 6
    return 0


def normalize_monster_id(raw_id: str) -> str:
    if not raw_id:
        return ""
    s = str(raw_id).strip().upper()
    if "." in s:
        s = s.rsplit(".", 1)[-1]
    return s


def analyze_trace_hand(hand_list):
    hand = [str(c) for c in (hand_list or []) if c]
    h_cnt = len(hand)
    atk_cnt = 0
    blk_cnt = 0
    hi_burst = 0.0
    has_deb = 0.0
    has_aoe = 0.0
    for s in hand:
        u = s.upper()
        if "ATTACK" in u:
            atk_cnt += 1
            m = _CARD_DMG_RE.search(s)
            if m and int(m.group(1)) >= 12:
                hi_burst = 1.0
        if "BLOCK=" in u and "BLOCK=0" not in u:
            blk_cnt += 1
        if "ALLENEMIES" in u:
            has_aoe = 1.0
        if any(k in u for k in ("BASH", "NEUTRALIZE", "UPPERCUT", "TRIP", "TERROR", "SHOCKWAVE",
                                "CLOTHESLINE", "SUCKER_PUNCH", "LEG_SWEEP", "CRUSH_UNDER", "TAG_TEAM")):
            has_deb = 1.0
    return (
        clamp01(h_cnt / 10.0),
        clamp01(atk_cnt / 5.0),
        clamp01(blk_cnt / 5.0),
        hi_burst,
        has_deb,
        has_aoe,
    )


def extract_query_num_features(p: dict, is_self: bool) -> list:
    hp = max(0.0, float(p.get("hp", 0) or 0))
    max_hp = max(1.0, float(p.get("max_hp", 1) or 1))
    blk = max(0.0, float(p.get("block", 0) or 0))
    en = max(0.0, float(p.get("energy", 0) or 0))
    hand = p.get("hand") or []
    h_n, a_n, b_n, hi_burst, has_deb, has_aoe = analyze_trace_hand(hand)
    ended_turn = 0.0 if is_self else (1.0 if (en <= 0.0 and len(hand) == 0) else 0.0)
    powers = p.get("powers") or []
    p_str = tnv.power_amount(powers, "strength")
    p_dex = tnv.power_amount(powers, "dexterity")
    p_foc = tnv.power_amount(powers, "focus")
    p_weak = 1.0 if tnv.power_amount(powers, "weak") > 0 else 0.0
    return [
        1.0 if is_self else 0.0,
        1.0 if hp > 0.0 else 0.0,
        clamp01(hp / max_hp),
        clamp01(blk / 40.0),
        clamp01(en / 6.0),
        ended_turn,
        h_n,
        a_n,
        b_n,
        hi_burst,
        has_deb,
        has_aoe,
        clamp11(p_str / 10.0),
        clamp11(p_dex / 10.0),
        clamp11(p_foc / 10.0),
        p_weak,
    ]


def extract_key_num_features(e: dict) -> list:
    hp = max(0.0, float(e.get("hp", 0) or 0))
    max_hp = max(1.0, float(e.get("max_hp", 1) or 1))
    blk = max(0.0, float(e.get("block", 0) or 0))
    inc = max(0.0, float(e.get("intent_total_dmg", 0) or 0))
    hits = max(0.0, float(e.get("intent_hits", 0) or 0))
    powers = e.get("powers") or []
    is_vuln = 1.0 if tnv.power_amount(powers, "vulnerable") > 0 else 0.0
    is_weak = 1.0 if tnv.power_amount(powers, "weak") > 0 else 0.0
    e_str = tnv.power_amount(powers, "strength")
    poison = tnv.power_amount(powers, "poison")
    doom = tnv.power_amount(powers, "doom")
    thorns = 0.0
    artifact = 0.0
    is_scaling = 0.0
    for pw in powers:
        if not isinstance(pw, dict):
            continue
        pid = str(pw.get("id", "")).upper()
        amt = float(pw.get("amount", 0) or 0)
        if ("THORNS" in pid and "TEMPORARY" not in pid) or "FLAME_BARRIER" in pid or "SHARP_HIDE" in pid:
            thorns += max(0.0, amt)
        elif "ARTIFACT" in pid:
            artifact += max(0.0, amt)
        elif any(k in pid for k in ("RITUAL", "TERRITORIAL", "RAMPART", "DAMPEN", "HIGH_VOLTAGE")):
            is_scaling = 1.0
    dying_soon = 1.0 if (hp <= max(1.0, max_hp * 0.20) or (doom + poison) * 2.0 >= hp) else 0.0
    return [
        1.0,
        clamp01(hp / max_hp),
        clamp01(hp / 150.0),
        clamp01(blk / 40.0),
        clamp01(inc / 50.0),
        clamp01(hits / 5.0),
        1.0 if inc > 0.0 else 0.0,
        is_vuln,
        is_weak,
        clamp11(e_str / 10.0),
        clamp01(poison / 30.0),
        clamp01(doom / max(1.0, hp)),
        clamp01(thorns / 10.0),
        clamp01(artifact / 3.0),
        dying_soon,
        is_scaling,
    ]


def build_samples_from_battles(trace_dir: str):
    files = tnv.collect_dedup_battle_files(trace_dir)
    now_ts = time.time()
    recency_ws = []
    parsed_battles = []
    monster_counts = collections.Counter()

    for path in files:
        recency_w = compute_recency_weight(path, now_ts=now_ts, is_human=is_human_archive_path(path))
        recency_ws.append(recency_w)
        events = []
        try:
            with open(path, "r", encoding="utf-8", errors="ignore") as fh:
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

        bs = next((e for e in events if isinstance(e, dict) and e.get("ev") == "battle_start"), None)
        be = next((e for e in events if isinstance(e, dict) and e.get("ev") == "battle_end"), None)
        if not bs or not be:
            continue

        result = str(be.get("result", "")).lower()
        start = {p.get("actor"): p for p in bs.get("players", []) if isinstance(p, dict)}
        final = {p.get("actor"): p for p in be.get("final_players", []) if isinstance(p, dict)}
        start_hp = sum(float(p.get("hp", 0)) for p in start.values())
        start_max = max(1.0, sum(float(p.get("max_hp", 1)) for p in start.values()))
        end_hp = sum(float(p.get("hp", 0)) for p in final.values())
        loss_ratio = clamp01((start_hp - end_hp) / start_max)
        if result == "abandoned":
            if not final:
                continue
            if end_hp <= 0 or (start_hp > 0 and loss_ratio >= 0.55):
                result = "lose"
            else:
                continue
        if result not in ("win", "lose"):
            continue

        for ev in events:
            if not isinstance(ev, dict):
                continue
            for en in (ev.get("enemies") or []):
                if isinstance(en, dict):
                    nm = normalize_monster_id(en.get("id", ""))
                    if nm and nm != "UNKNOWN":
                        monster_counts[nm] += 1

        parsed_battles.append((path, events, bs, be, start, result, loss_ratio, recency_w))

    monster_vocab = ["<UNK>"] + [m for m, _ in monster_counts.most_common(MAX_MONSTER_TOP)]
    monster_to_idx = {m: i for i, m in enumerate(monster_vocab)}

    train_s, val_s = [], []
    a2_w = a2_l = a3_w = a3_l = 0
    for path, events, bs, be, start, result, loss_ratio, recency_w in parsed_battles:
        char_by_actor = {act: resolve_char_index(p.get("character", "")) for act, p in start.items()}
        enemies_bs = [str(e.get("id", "")).upper() for e in bs.get("enemies", []) if isinstance(e, dict)]
        rt_bs = str(bs.get("room_type", "")).lower()
        is_boss_bs = ("boss" in rt_bs or any(e in tnv.BOSS_IDS for e in enemies_bs))
        boss_act_hint = tnv.classify_boss_act(enemies_bs, is_boss=is_boss_bs)
        act_b = 3 if boss_act_hint == 3 else (2 if (boss_act_hint == 2 or any(e in tnv.ACT2_IDS for e in enemies_bs)) else 1)
        is_elite_or_boss = ("boss" in rt_bs or "elite" in rt_bs
                            or any(e in tnv.BOSS_IDS or e in tnv.ELITE_IDS for e in enemies_bs))
        boss_w, boss_act = tnv.compute_boss_sample_weight(enemies_bs, result, is_boss=is_boss_bs, act_hint=act_b)
        turns = max(1, int(be.get("turns", 1) or 1))
        base = max(0.15, 1.0 - 0.85 * loss_ratio) if result == "win" else -1.0

        has_te = any(isinstance(ev, dict) and ev.get("ev") == "turn_end_state" for ev in events)
        target_ev = "turn_end_state" if has_te else "turn_start"
        is_val = (hash(os.path.basename(path)) % 5 == 0)
        bucket = val_s if is_val else train_s

        for ev in events:
            if not isinstance(ev, dict) or ev.get("ev") != target_ev:
                continue
            actor = str(ev.get("actor", "P1"))
            players = [p for p in (ev.get("players") or []) if isinstance(p, dict)]
            if not players:
                continue
            me = next((p for p in players if p.get("actor") == actor), players[0])

            q_feats = [extract_query_num_features(me, True)]
            me_char = resolve_char_index(me.get("character", "")) or char_by_actor.get(me.get("actor"), 0)
            q_chars = [me_char]

            alive_players = 1 if float(me.get("hp", 0) or 0) > 0 else 0
            for p in players:
                if p is me:
                    continue
                if float(p.get("hp", 0) or 0) > 0:
                    alive_players += 1
                    if len(q_feats) < MAX_QUERIES:
                        q_feats.append(extract_query_num_features(p, False))
                        pc = resolve_char_index(p.get("character", "")) or char_by_actor.get(p.get("actor"), 0)
                        q_chars.append(pc)

            enemies = [e for e in (ev.get("enemies") or []) if isinstance(e, dict) and float(e.get("hp", 0) or 0) > 0]
            k_feats = []
            k_monsters = []
            for e in enemies[:MAX_KEYS]:
                k_feats.append(extract_key_num_features(e))
                k_monsters.append(monster_to_idx.get(normalize_monster_id(e.get("id", "")), 0))

            total_inc = sum(max(0.0, float(e.get("intent_total_dmg", 0) or 0)) for e in enemies)
            self_blk = max(0.0, float(ev.get("block", me.get("block", 0)) or 0))
            self_net = max(0.0, total_inc - self_blk)
            turn = max(1, int(ev.get("turn", 1) or 1))
            act = max(1, int(ev.get("act", act_b) or act_b))
            rt = str(ev.get("room_tier", "")).lower()
            eb = 1.0 if (rt in ("elite", "boss") or is_elite_or_boss) else 0.0
            party_size = max(2, min(4, int(ev.get("party_size") or len(players) or len(start) or 2)))
            ctx = [
                clamp01(len(k_feats) / 5.0),
                clamp01(alive_players / 4.0),
                clamp01(total_inc / 80.0),
                clamp01(self_net / 40.0),
                1.0 if len(k_feats) == 0 else 0.0,
                clamp01(turn / 12.0),
                clamp01(act / 3.0),
                eb,
                compute_party_size_norm(party_size),
            ]

            y = clamp(base * (GAMMA ** max(0, turns - turn)), -1.0, 1.0)
            control = str(ev.get("actor_control", "")).lower()
            human = control in ("human_local", "human_remote") or is_human_archive_path(path)
            w = (2.5 if human else 1.0) * recency_w
            if act >= 2 or eb > 0.5:
                w *= 1.5
            if not is_val:
                w *= boss_w
                if boss_act == 2:
                    if result == "win":
                        a2_w += 1
                    else:
                        a2_l += 1
                elif boss_act == 3:
                    if result == "win":
                        a3_w += 1
                    else:
                        a3_l += 1
            bucket.append({
                "q_feats": q_feats,
                "q_chars": q_chars,
                "k_feats": k_feats,
                "k_monsters": k_monsters,
                "ctx": ctx,
                "party_size": party_size,
                "y": f32(y),
                "w": w,
            })

    print(f"[combat_cross_attn] {format_recency_stats(recency_ws)} monster_vocab={len(monster_vocab)}")
    print(f"[combat_cross_attn] boss_w (train only): act2_boss W={a2_w} L={a2_l} (2.0x/1.0x), act3_boss W={a3_w} L={a3_l} (3.0x/1.0x)")
    return train_s, val_s, monster_vocab


def init_net(monster_vocab_size: int = 1, seed: int = 5229):
    """Xavier init for Attention/Rho1/Embeddings; ZERO init for shared + 7 per-class heads."""
    rng = random.Random(seed)

    def mat(rows, cols):
        s = 1.0 / math.sqrt(cols)
        return [rng.uniform(-s, s) for _ in range(rows * cols)]

    mv = max(1, int(monster_vocab_size))
    return {
        "w_q": mat(ATTN_DIM, Q_DIM), "b_q": [0.0] * ATTN_DIM,
        "w_k": mat(ATTN_DIM, K_DIM), "b_k": [0.0] * ATTN_DIM,
        "w_v": mat(ATTN_DIM, K_DIM), "b_v": [0.0] * ATTN_DIM,
        "w_rho1": mat(RHO_H1, RHO_IN_DIM), "b_rho1": [0.0] * RHO_H1,
        # Zero-initialized shared + per-class residual heads (0 regression on day 1)
        "w_rho2": [0.0] * RHO_H1,
        "b_rho2": [0.0],
        "w_rho2_cls": [0.0] * (CHAR_VOCAB_SIZE * RHO_H1),
        "b_rho2_cls": [0.0] * CHAR_VOCAB_SIZE,
        "char_emb": [rng.uniform(-0.25, 0.25) for _ in range(CHAR_VOCAB_SIZE * CHAR_EMB_DIM)],
        "monster_emb": [rng.uniform(-0.25, 0.25) for _ in range(mv * MONSTER_EMB_DIM)],
    }


def clone_net(net):
    return {k: list(v) for k, v in net.items()}


def zero_grad(monster_vocab_size: int = 1):
    mv = max(1, int(monster_vocab_size))
    return {
        "w_q": [0.0] * (ATTN_DIM * Q_DIM), "b_q": [0.0] * ATTN_DIM,
        "w_k": [0.0] * (ATTN_DIM * K_DIM), "b_k": [0.0] * ATTN_DIM,
        "w_v": [0.0] * (ATTN_DIM * K_DIM), "b_v": [0.0] * ATTN_DIM,
        "w_rho1": [0.0] * (RHO_H1 * RHO_IN_DIM), "b_rho1": [0.0] * RHO_H1,
        "w_rho2": [0.0] * RHO_H1, "b_rho2": [0.0],
        "w_rho2_cls": [0.0] * (CHAR_VOCAB_SIZE * RHO_H1), "b_rho2_cls": [0.0] * CHAR_VOCAB_SIZE,
        "char_emb": [0.0] * (CHAR_VOCAB_SIZE * CHAR_EMB_DIM),
        "monster_emb": [0.0] * (mv * MONSTER_EMB_DIM),
    }


def resolve_sample_tokens(net, sample):
    if "queries" in sample and "keys" in sample:
        q_chars = sample.get("q_chars")
        actor_cls = q_chars[0] if q_chars else int(sample.get("actor_cls", 0) or 0)
        return sample["queries"], sample["keys"], q_chars, None, actor_cls

    char_emb = net["char_emb"]
    mon_emb = net["monster_emb"]
    mv = max(1, len(mon_emb) // MONSTER_EMB_DIM)

    q_chars = sample.get("q_chars") or [0] * len(sample["q_feats"])
    queries = []
    for qf, ci in zip(sample["q_feats"], q_chars):
        cidx = ci if 0 <= ci < CHAR_VOCAB_SIZE else 0
        coff = cidx * CHAR_EMB_DIM
        queries.append(list(qf) + char_emb[coff:coff + CHAR_EMB_DIM])

    k_mons = sample.get("k_monsters") or [0] * len(sample["k_feats"])
    keys = []
    for kf, mi in zip(sample["k_feats"], k_mons):
        midx = mi if 0 <= mi < mv else 0
        moff = midx * MONSTER_EMB_DIM
        keys.append(list(kf) + mon_emb[moff:moff + MONSTER_EMB_DIM])

    actor_cls = q_chars[0] if (q_chars and 0 <= q_chars[0] < CHAR_VOCAB_SIZE) else 0
    return queries, keys, q_chars, k_mons, actor_cls


def forward_sample(net, sample):
    queries, keys, q_chars, k_mons, actor_cls = resolve_sample_tokens(net, sample)
    ctx = sample["ctx"]
    nq = len(queries)
    nk = len(keys)

    q_projs = []
    for qx in queries:
        qp = [0.0] * ATTN_DIM
        for r in range(ATTN_DIM):
            acc = net["b_q"][r]
            row = r * Q_DIM
            for c in range(Q_DIM):
                acc += net["w_q"][row + c] * qx[c]
            qp[r] = acc
        q_projs.append(qp)

    k_projs, v_projs = [], []
    for kx in keys:
        kp = [0.0] * ATTN_DIM
        vp = [0.0] * ATTN_DIM
        for r in range(ATTN_DIM):
            acck = net["b_k"][r]
            accv = net["b_v"][r]
            row = r * K_DIM
            for c in range(K_DIM):
                x = kx[c]
                acck += net["w_k"][row + c] * x
                accv += net["w_v"][row + c] * x
            kp[r] = acck
            vp[r] = accv
        k_projs.append(kp)
        v_projs.append(vp)

    q_attns = [[0.0] * ATTN_DIM for _ in range(nq)]
    probs_cache = []
    inv_sqrt_d = 1.0 / math.sqrt(HEAD_DIM)
    if nk > 0:
        for qi in range(nq):
            q_head_probs = []
            for h in range(HEADS):
                off = h * HEAD_DIM
                scores = []
                for kj in range(nk):
                    dot = sum(q_projs[qi][off + d] * k_projs[kj][off + d] for d in range(HEAD_DIM))
                    scores.append(dot * inv_sqrt_d)
                mx = max(scores)
                exps = [math.exp(s - mx) for s in scores]
                sm = sum(exps) or 1.0
                probs = [e / sm for e in exps]
                q_head_probs.append(probs)
                for kj in range(nk):
                    wt = probs[kj]
                    for d in range(HEAD_DIM):
                        q_attns[qi][off + d] += wt * v_projs[kj][off + d]
            probs_cache.append(q_head_probs)

    attn_self = q_attns[0]
    if nq > 1:
        inv_a = 1.0 / (nq - 1)
        attn_ally = [sum(q_attns[qi][d] for qi in range(1, nq)) * inv_a for d in range(ATTN_DIM)]
    else:
        attn_ally = [0.0] * ATTN_DIM

    rho_in = attn_self + attn_ally + ctx
    h1 = [0.0] * RHO_H1
    for r in range(RHO_H1):
        acc = net["b_rho1"][r]
        row = r * RHO_IN_DIM
        for c in range(RHO_IN_DIM):
            acc += net["w_rho1"][row + c] * rho_in[c]
        h1[r] = 0.0 if acc <= 0.0 else (1.0 if acc >= 1.0 else acc)

    cls_idx = actor_cls if 0 <= actor_cls < CHAR_VOCAB_SIZE else 0
    cls_off = cls_idx * RHO_H1
    w_cls = net.get("w_rho2_cls")
    b_cls = net.get("b_rho2_cls")
    raw = net["b_rho2"][0] + (b_cls[cls_idx] if b_cls else 0.0)
    for r in range(RHO_H1):
        w_eff = net["w_rho2"][r] + (w_cls[cls_off + r] if w_cls else 0.0)
        raw += w_eff * h1[r]
    out = math.tanh(SCALE * raw)
    cache = (queries, keys, q_chars, k_mons, cls_idx, q_projs, k_projs, v_projs, probs_cache, rho_in, h1, out)
    return out, cache


def backprop_sample(net, sample, grad, cache, weight_scale: float):
    queries, keys, q_chars, k_mons, cls_idx, q_projs, k_projs, v_projs, probs_cache, rho_in, h1, out = cache
    nq = len(queries)
    nk = len(keys)
    inv_sqrt_d = 1.0 / math.sqrt(HEAD_DIM)
    mv = max(1, len(net["monster_emb"]) // MONSTER_EMB_DIM)
    cls_off = cls_idx * RHO_H1
    w_cls = net.get("w_rho2_cls")

    d_out = weight_scale * (out - sample["y"]) * (1.0 - out * out) * SCALE
    grad["b_rho2"][0] += d_out
    grad["b_rho2_cls"][cls_idx] += d_out
    d_h1 = [0.0] * RHO_H1
    for r in range(RHO_H1):
        g_r = d_out * h1[r]
        grad["w_rho2"][r] += g_r
        grad["w_rho2_cls"][cls_off + r] += g_r
        if 0.0 < h1[r] < 1.0:
            w_eff = net["w_rho2"][r] + (w_cls[cls_off + r] if w_cls else 0.0)
            d_h1[r] = d_out * w_eff

    d_rho_in = [0.0] * RHO_IN_DIM
    for r in range(RHO_H1):
        dh = d_h1[r]
        if dh == 0.0:
            continue
        grad["b_rho1"][r] += dh
        row = r * RHO_IN_DIM
        for c in range(RHO_IN_DIM):
            grad["w_rho1"][row + c] += dh * rho_in[c]
            d_rho_in[c] += dh * net["w_rho1"][row + c]

    if nk <= 0:
        return

    d_q_attns = [d_rho_in[:ATTN_DIM]]
    if nq > 1:
        inv_a = 1.0 / (nq - 1)
        ally_grad = [g * inv_a for g in d_rho_in[ATTN_DIM:ATTN_DIM * 2]]
        for _ in range(1, nq):
            d_q_attns.append(ally_grad)

    d_queries = [[0.0] * Q_DIM for _ in range(nq)]
    d_keys = [[0.0] * K_DIM for _ in range(nk)]

    for qi in range(nq):
        d_qa = d_q_attns[qi]
        for h in range(HEADS):
            off = h * HEAD_DIM
            probs = probs_cache[qi][h]
            d_probs = [0.0] * nk
            for kj in range(nk):
                wt = probs[kj]
                for d in range(HEAD_DIM):
                    gd = d_qa[off + d]
                    d_probs[kj] += gd * v_projs[kj][off + d]
                    dv = gd * wt
                    grad["b_v"][off + d] += dv
                    row = (off + d) * K_DIM
                    for c in range(K_DIM):
                        grad["w_v"][row + c] += dv * keys[kj][c]
                        d_keys[kj][c] += dv * net["w_v"][row + c]

            dot_dp = sum(probs[kj] * d_probs[kj] for kj in range(nk))
            for kj in range(nk):
                ds = probs[kj] * (d_probs[kj] - dot_dp) * inv_sqrt_d
                for d in range(HEAD_DIM):
                    dq = ds * k_projs[kj][off + d]
                    dk = ds * q_projs[qi][off + d]
                    grad["b_q"][off + d] += dq
                    grad["b_k"][off + d] += dk
                    rowq = (off + d) * Q_DIM
                    for c in range(Q_DIM):
                        grad["w_q"][rowq + c] += dq * queries[qi][c]
                        d_queries[qi][c] += dq * net["w_q"][rowq + c]
                    rowk = (off + d) * K_DIM
                    for c in range(K_DIM):
                        grad["w_k"][rowk + c] += dk * keys[kj][c]
                        d_keys[kj][c] += dk * net["w_k"][rowk + c]

    if q_chars is not None:
        for qi, ci in enumerate(q_chars):
            cidx = ci if 0 <= ci < CHAR_VOCAB_SIZE else 0
            coff = cidx * CHAR_EMB_DIM
            for e in range(CHAR_EMB_DIM):
                grad["char_emb"][coff + e] += d_queries[qi][Q_NUM_DIM + e]

    if k_mons is not None:
        for kj, mi in enumerate(k_mons):
            midx = mi if 0 <= mi < mv else 0
            moff = midx * MONSTER_EMB_DIM
            for e in range(MONSTER_EMB_DIM):
                grad["monster_emb"][moff + e] += d_keys[kj][K_NUM_DIM + e]


def adam_step(net, grad, st, lr: float, l2: float, t: int):
    b1, b2, eps = 0.9, 0.999, 1e-8
    c1 = 1.0 - (b1 ** t)
    c2 = 1.0 - (b2 ** t)
    for k in net:
        p = net[k]
        g = grad[k]
        m, v = st[k]
        decay = 0.0 if k.startswith("b_") else l2
        for i in range(len(p)):
            gi = g[i] + decay * p[i]
            m[i] = b1 * m[i] + (1.0 - b1) * gi
            v[i] = b2 * v[i] + (1.0 - b2) * gi * gi
            mh = m[i] / c1
            vh = v[i] / c2
            p[i] -= lr * mh / (math.sqrt(vh) + eps)


def eval_samples(net, samples):
    if not samples:
        return 0.0, 0.0, 0.0
    wsum = sum(s["w"] for s in samples) or 1.0
    mean_y = sum(s["w"] * s["y"] for s in samples) / wsum
    mse, bmse = 0.0, 0.0
    preds = []
    for s in samples:
        p, _ = forward_sample(net, s)
        mse += s["w"] * ((p - s["y"]) ** 2)
        bmse += s["w"] * ((mean_y - s["y"]) ** 2)
        preds.append((p, s["y"]))
    mp = sum(p for p, _ in preds) / len(preds)
    my = sum(y for _, y in preds) / len(preds)
    num = sum((p - mp) * (y - my) for p, y in preds)
    dx = sum((p - mp) ** 2 for p, _ in preds)
    dy = sum((y - my) ** 2 for _, y in preds)
    r = (num / math.sqrt(dx * dy)) if (dx > 0 and dy > 0) else 0.0
    return mse / wsum, bmse / wsum, clamp(r, -1.0, 1.0)


# ---------------- Optional NumPy Vectorized Backend ----------------


def _pack_samples_numpy(samples):
    n = len(samples)
    qf = np.zeros((n, MAX_QUERIES, Q_NUM_DIM), dtype=np.float64)
    qc = np.zeros((n, MAX_QUERIES), dtype=np.int64)
    qm = np.zeros((n, MAX_QUERIES), dtype=np.float64)
    kf = np.zeros((n, MAX_KEYS, K_NUM_DIM), dtype=np.float64)
    km = np.zeros((n, MAX_KEYS), dtype=np.int64)
    k_mask = np.zeros((n, MAX_KEYS), dtype=np.float64)
    ctx = np.zeros((n, CTX_DIM), dtype=np.float64)
    actor_cls = np.zeros((n,), dtype=np.int64)
    y = np.zeros((n,), dtype=np.float64)
    w = np.zeros((n,), dtype=np.float64)
    for i, s in enumerate(samples):
        nq = min(MAX_QUERIES, len(s["q_feats"]))
        for qi in range(nq):
            qf[i, qi, :] = s["q_feats"][qi]
            qc[i, qi] = s["q_chars"][qi] if 0 <= s["q_chars"][qi] < CHAR_VOCAB_SIZE else 0
            qm[i, qi] = 1.0
        actor_cls[i] = qc[i, 0]
        nk = min(MAX_KEYS, len(s["k_feats"]))
        for kj in range(nk):
            kf[i, kj, :] = s["k_feats"][kj]
            km[i, kj] = s["k_monsters"][kj]
            k_mask[i, kj] = 1.0
        ctx[i, :] = s["ctx"]
        y[i] = s["y"]
        w[i] = s["w"]
    return qf, qc, qm, kf, km, k_mask, ctx, actor_cls, y, w


def _net_to_numpy(net, mv):
    return {
        "w_q": np.asarray(net["w_q"], dtype=np.float64).reshape(ATTN_DIM, Q_DIM),
        "b_q": np.asarray(net["b_q"], dtype=np.float64),
        "w_k": np.asarray(net["w_k"], dtype=np.float64).reshape(ATTN_DIM, K_DIM),
        "b_k": np.asarray(net["b_k"], dtype=np.float64),
        "w_v": np.asarray(net["w_v"], dtype=np.float64).reshape(ATTN_DIM, K_DIM),
        "b_v": np.asarray(net["b_v"], dtype=np.float64),
        "w_rho1": np.asarray(net["w_rho1"], dtype=np.float64).reshape(RHO_H1, RHO_IN_DIM),
        "b_rho1": np.asarray(net["b_rho1"], dtype=np.float64),
        "w_rho2": np.asarray(net["w_rho2"], dtype=np.float64),
        "b_rho2": np.asarray(net["b_rho2"], dtype=np.float64),
        "w_rho2_cls": np.asarray(net["w_rho2_cls"], dtype=np.float64).reshape(CHAR_VOCAB_SIZE, RHO_H1),
        "b_rho2_cls": np.asarray(net["b_rho2_cls"], dtype=np.float64),
        "char_emb": np.asarray(net["char_emb"], dtype=np.float64).reshape(CHAR_VOCAB_SIZE, CHAR_EMB_DIM),
        "monster_emb": np.asarray(net["monster_emb"], dtype=np.float64).reshape(mv, MONSTER_EMB_DIM),
    }


def _numpy_to_net(np_net):
    return {k: v.reshape(-1).tolist() for k, v in np_net.items()}


def _forward_np_batch(np_net, qf, qc, qm, kf, km, k_mask, ctx, actor_cls):
    b = qf.shape[0]
    inv_sqrt_d = 1.0 / math.sqrt(HEAD_DIM)
    q_full = np.concatenate([qf, np_net["char_emb"][qc]], axis=-1)      # (B, 4, 24)
    k_full = np.concatenate([kf, np_net["monster_emb"][km]], axis=-1)   # (B, 5, 24)

    qp = q_full @ np_net["w_q"].T + np_net["b_q"]                       # (B, 4, 24)
    kp = k_full @ np_net["w_k"].T + np_net["b_k"]                       # (B, 5, 24)
    vp = k_full @ np_net["w_v"].T + np_net["b_v"]                       # (B, 5, 24)

    qp_h = qp.reshape(b, MAX_QUERIES, HEADS, HEAD_DIM)
    kp_h = kp.reshape(b, MAX_KEYS, HEADS, HEAD_DIM)
    vp_h = vp.reshape(b, MAX_KEYS, HEADS, HEAD_DIM)

    scores = np.einsum("bqhd,bkhd->bhqk", qp_h, kp_h) * inv_sqrt_d    # (B, 2, 4, 5)
    valid_any = np.any(k_mask > 0.5, axis=1)                            # (B,)
    scores = np.where(k_mask[:, None, None, :] > 0.5, scores, -1e9)
    mx = np.max(scores, axis=-1, keepdims=True)
    exps = np.exp(scores - mx) * k_mask[:, None, None, :]
    denom = np.maximum(1e-12, np.sum(exps, axis=-1, keepdims=True))
    probs = (exps / denom) * valid_any[:, None, None, None]             # (B, 2, 4, 5)

    q_attn = np.einsum("bhqk,bkhd->bqhd", probs, vp_h).reshape(b, MAX_QUERIES, ATTN_DIM)
    attn_self = q_attn[:, 0, :]                                         # (B, 24)
    ally_mask = qm[:, 1:]                                               # (B, 3)
    ally_cnt = np.sum(ally_mask, axis=1, keepdims=True)
    attn_ally = (
        np.sum(q_attn[:, 1:, :] * ally_mask[:, :, None], axis=1)
        / np.maximum(1.0, ally_cnt)
    ) * (ally_cnt > 0.5)

    rho_in = np.concatenate([attn_self, attn_ally, ctx], axis=-1)       # (B, 56)
    h1 = np.clip(rho_in @ np_net["w_rho1"].T + np_net["b_rho1"], 0.0, 1.0)
    w_eff = np_net["w_rho2"][None, :] + np_net["w_rho2_cls"][actor_cls] # (B, 32)
    b_eff = np_net["b_rho2"][0] + np_net["b_rho2_cls"][actor_cls]       # (B,)
    out = np.tanh(SCALE * (np.sum(w_eff * h1, axis=1) + b_eff))
    return out, (q_full, k_full, qc, qm, km, k_mask, actor_cls, qp_h, kp_h, vp_h, probs, rho_in, h1, w_eff, out)


def forward_sample_numpy(net, sample):
    """Single-sample NumPy forward helper for parity testing against pure Python & C#."""
    mv = max(1, len(net["monster_emb"]) // MONSTER_EMB_DIM)
    np_net = _net_to_numpy(net, mv)
    qf, qc, qm, kf, km, k_mask, ctx, actor_cls, _, _ = _pack_samples_numpy([sample])
    out, _ = _forward_np_batch(np_net, qf, qc, qm, kf, km, k_mask, ctx, actor_cls)
    return float(out[0])


def _train_numpy(train_s, val_s, mv: int, epochs: int, batch_size: int, lr: float, l2: float, seed: int):
    net0 = init_net(mv, seed)
    np_net = _net_to_numpy(net0, mv)
    st_m = {k: np.zeros_like(v) for k, v in np_net.items()}
    st_v = {k: np.zeros_like(v) for k, v in np_net.items()}

    qf_tr, qc_tr, qm_tr, kf_tr, km_tr, kmk_tr, ctx_tr, cls_tr, y_tr, w_tr = _pack_samples_numpy(train_s)
    qf_va, qc_va, qm_va, kf_va, km_va, kmk_va, ctx_va, cls_va, y_va, w_va = _pack_samples_numpy(val_s)

    def eval_np():
        wsum = float(np.sum(w_va)) or 1.0
        mean_y = float(np.sum(w_va * y_va)) / wsum
        bmse = float(np.sum(w_va * ((mean_y - y_va) ** 2))) / wsum
        preds, _ = _forward_np_batch(np_net, qf_va, qc_va, qm_va, kf_va, km_va, kmk_va, ctx_va, cls_va)
        mse = float(np.sum(w_va * ((preds - y_va) ** 2))) / wsum
        if len(preds) < 2:
            r = 0.0
        else:
            mp = float(np.mean(preds))
            my = float(np.mean(y_va))
            dx = float(np.sum((preds - mp) ** 2))
            dy = float(np.sum((y_va - my) ** 2))
            r = float(np.sum((preds - mp) * (y_va - my))) / math.sqrt(dx * dy) if (dx > 0.0 and dy > 0.0) else 0.0
        return mse, bmse, clamp(r, -1.0, 1.0)

    best_net = clone_net(net0)
    best_mse, base_mse, _ = eval_np()
    patience = 0
    step = 0
    bs = max(batch_size, 256)
    n_tr = len(train_s)
    rng = np.random.default_rng(seed)
    b1, b2, eps = 0.9, 0.999, 1e-8
    inv_sqrt_d = 1.0 / math.sqrt(HEAD_DIM)

    for ep in range(1, epochs + 1):
        perm = rng.permutation(n_tr)
        for start in range(0, n_tr, bs):
            idx = perm[start:start + bs]
            wb = w_tr[idx]
            wsum = float(np.sum(wb)) or 1.0
            out, cache = _forward_np_batch(
                np_net, qf_tr[idx], qc_tr[idx], qm_tr[idx],
                kf_tr[idx], km_tr[idx], kmk_tr[idx], ctx_tr[idx], cls_tr[idx],
            )
            (q_full, k_full, qc_b, qm_b, km_b, kmk_b, cls_b,
             qp_h, kp_h, vp_h, probs, rho_in, h1, w_eff, _) = cache

            d_out = (wb / wsum) * (out - y_tr[idx]) * (1.0 - out * out) * SCALE  # (B,)
            g_wr2 = np.sum(d_out[:, None] * h1, axis=0)
            g_br2 = np.asarray([float(np.sum(d_out))], dtype=np.float64)
            g_wr2_cls = np.zeros_like(np_net["w_rho2_cls"])
            g_br2_cls = np.zeros_like(np_net["b_rho2_cls"])
            np.add.at(g_wr2_cls, cls_b, d_out[:, None] * h1)
            np.add.at(g_br2_cls, cls_b, d_out)

            dh1 = (d_out[:, None] * w_eff) * ((h1 > 0.0) & (h1 < 1.0))
            g_wr1 = dh1.T @ rho_in
            g_br1 = np.sum(dh1, axis=0)
            d_rho_in = dh1 @ np_net["w_rho1"]                                    # (B, 56)

            d_self = d_rho_in[:, :ATTN_DIM]
            d_ally = d_rho_in[:, ATTN_DIM:ATTN_DIM * 2]
            ally_cnt = np.maximum(1.0, np.sum(qm_b[:, 1:], axis=1, keepdims=True))
            d_qattn = np.zeros((len(idx), MAX_QUERIES, ATTN_DIM), dtype=np.float64)
            d_qattn[:, 0, :] = d_self
            d_qattn[:, 1:, :] = (d_ally / ally_cnt)[:, None, :] * qm_b[:, 1:, None]
            d_qattn_h = d_qattn.reshape(len(idx), MAX_QUERIES, HEADS, HEAD_DIM)

            d_vp_h = np.einsum("bhqk,bqhd->bkhd", probs, d_qattn_h)
            d_probs = np.einsum("bqhd,bkhd->bhqk", d_qattn_h, vp_h)
            dot_dp = np.sum(probs * d_probs, axis=-1, keepdims=True)
            d_scores = probs * (d_probs - dot_dp) * inv_sqrt_d * kmk_b[:, None, None, :]

            d_qp_h = np.einsum("bhqk,bkhd->bqhd", d_scores, kp_h)
            d_kp_h = np.einsum("bhqk,bqhd->bkhd", d_scores, qp_h)

            d_qp = d_qp_h.reshape(len(idx), MAX_QUERIES, ATTN_DIM) * qm_b[:, :, None]
            d_kp = d_kp_h.reshape(len(idx), MAX_KEYS, ATTN_DIM) * kmk_b[:, :, None]
            d_vp = d_vp_h.reshape(len(idx), MAX_KEYS, ATTN_DIM) * kmk_b[:, :, None]

            g_wq = np.einsum("bqr,bqc->rc", d_qp, q_full)
            g_bq = np.sum(d_qp, axis=(0, 1))
            g_wk = np.einsum("bkr,bkc->rc", d_kp, k_full)
            g_bk = np.sum(d_kp, axis=(0, 1))
            g_wv = np.einsum("bkr,bkc->rc", d_vp, k_full)
            g_bv = np.sum(d_vp, axis=(0, 1))

            d_qfull = d_qp @ np_net["w_q"]
            d_kfull = d_kp @ np_net["w_k"] + d_vp @ np_net["w_v"]
            g_char = np.zeros_like(np_net["char_emb"])
            g_mon = np.zeros_like(np_net["monster_emb"])
            np.add.at(g_char, qc_b.reshape(-1), d_qfull[:, :, Q_NUM_DIM:].reshape(-1, CHAR_EMB_DIM))
            np.add.at(g_mon, km_b.reshape(-1), d_kfull[:, :, K_NUM_DIM:].reshape(-1, MONSTER_EMB_DIM))

            grads = {
                "w_q": g_wq, "b_q": g_bq, "w_k": g_wk, "b_k": g_bk, "w_v": g_wv, "b_v": g_bv,
                "w_rho1": g_wr1, "b_rho1": g_br1, "w_rho2": g_wr2, "b_rho2": g_br2,
                "w_rho2_cls": g_wr2_cls, "b_rho2_cls": g_br2_cls,
                "char_emb": g_char, "monster_emb": g_mon,
            }
            step += 1
            c1 = 1.0 - (b1 ** step)
            c2 = 1.0 - (b2 ** step)
            for key, arr in np_net.items():
                decay = 0.0 if key.startswith("b_") else l2
                gi = grads[key] + decay * arr
                st_m[key] = b1 * st_m[key] + (1.0 - b1) * gi
                st_v[key] = b2 * st_v[key] + (1.0 - b2) * (gi * gi)
                arr -= lr * (st_m[key] / c1) / (np.sqrt(st_v[key] / c2) + eps)

        vmse, _, pr = eval_np()
        print(f"[combat_cross_attn][numpy] epoch={ep} val_mse={vmse:.6f} base={base_mse:.6f} pearson_r={pr:.4f}")
        if vmse < best_mse - 1e-5:
            best_mse = vmse
            best_net = _numpy_to_net(np_net)
            patience = 0
        else:
            patience += 1
            if patience >= 4:
                break

    final_mse, base_mse, pearson_r = eval_samples(best_net, val_s)
    return best_net, final_mse, base_mse, pearson_r


def build_export_payload(
    net,
    val_samples,
    monster_vocab=None,
    alpha=DEFAULT_ALPHA,
    val_mse=0.0,
    base_mse=0.0,
    pearson_r=0.0,
    train_n=0,
):
    rounded = {k: [exp_num(x) for x in v] for k, v in net.items()}
    vocab = list(monster_vocab or ["<UNK>"])
    golden = []
    for s in (val_samples or [])[:5]:
        out_val, _ = forward_sample(rounded, s)
        q_tokens, k_tokens, _, _, actor_cls = resolve_sample_tokens(rounded, s)
        golden.append({
            "actor_cls": actor_cls,
            "queries": [[exp_num(x) for x in q] for q in q_tokens],
            "keys": [[exp_num(x) for x in k] for k in k_tokens],
            "ctx": [exp_num(x) for x in s["ctx"]],
            "expected": exp_num(out_val),
        })
    payload = {
        "combat_cross_attn_version": VERSION,
        "schema": "aiteammate_combat_cross_attn_reranker_v4",
        "alpha": exp_num(alpha),
        "scale": SCALE,
        "monster_vocab": vocab,
        "metrics": {
            "val_mse": round(val_mse, 6),
            "baseline_mse": round(base_mse, 6),
            "pearson_r": round(pearson_r, 6),
            "monster_vocab_size": len(vocab),
            "per_class_heads": CHAR_VOCAB_SIZE,
            "train_samples": train_n,
            "val_samples": len(val_samples or []),
        },
        "golden_samples": golden,
    }
    payload.update(rounded)
    return payload


def main(argv=None):
    ap = argparse.ArgumentParser(description="Train #5.229 v3 Combat Cross-Attention Reranker (Per-Class Heads).")
    ap.add_argument("--trace-dir", default=tnv.default_trace_dir())
    ap.add_argument("--out", default=r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\combat_cross_attn_weights.json")
    ap.add_argument("--mirror", default=r"F:\dev\AiTeammate\mod\combat_cross_attn_weights.json")
    ap.add_argument("--epochs", type=int, default=14)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--lr", type=float, default=0.002)
    ap.add_argument("--l2", type=float, default=1e-4)
    ap.add_argument("--seed", type=int, default=5229)
    args = ap.parse_args(argv)

    train_s, val_s, monster_vocab = build_samples_from_battles(args.trace_dir)
    print(f"[combat_cross_attn] v4 samples train={len(train_s)} val={len(val_s)} monster_vocab={len(monster_vocab)} numpy={HAS_NUMPY}")
    if len(train_s) < 20 or len(val_s) < 5:
        print("[combat_cross_attn] insufficient samples")
        return 1
    apply_party_balance_to_samples(train_s, "combat_cross_attn")

    mv = len(monster_vocab)
    if HAS_NUMPY:
        best_net, final_mse, base_mse, pearson_r = _train_numpy(
            train_s, val_s, mv, args.epochs, args.batch, args.lr, args.l2, args.seed,
        )
    else:
        net = init_net(mv, args.seed)
        st = {k: (zero_grad(mv)[k], zero_grad(mv)[k]) for k in net}
        rng = random.Random(args.seed)
        best_net = clone_net(net)
        best_mse, base_mse, _ = eval_samples(net, val_s)
        patience = 0
        step = 0

        for ep in range(1, args.epochs + 1):
            idx = list(range(len(train_s)))
            rng.shuffle(idx)
            for start in range(0, len(idx), args.batch):
                batch_ids = idx[start:start + args.batch]
                grad = zero_grad(mv)
                wsum = sum(train_s[i]["w"] for i in batch_ids) or 1.0
                for i in batch_ids:
                    s = train_s[i]
                    _, cache = forward_sample(net, s)
                    backprop_sample(net, s, grad, cache, s["w"] / wsum)
                step += 1
                adam_step(net, grad, st, args.lr, args.l2, step)
            vmse, _, pr = eval_samples(net, val_s)
            print(f"[combat_cross_attn] epoch={ep} val_mse={vmse:.6f} base={base_mse:.6f} pearson_r={pr:.4f}")
            if vmse < best_mse - 1e-5:
                best_mse = vmse
                best_net = clone_net(net)
                patience = 0
            else:
                patience += 1
                if patience >= 4:
                    break
        final_mse, base_mse, pearson_r = eval_samples(best_net, val_s)

    if any(math.isnan(x) or math.isinf(x) for arr in best_net.values() for x in arr):
        print("[combat_cross_attn] NaN/Inf detected; falling back to zero-head baseline")
        best_net = init_net(mv, args.seed)
    elif final_mse >= base_mse or pearson_r <= 0.0:
        print("[combat_cross_attn] quality gate failed; exporting zero-head baseline (0 regression)")
        best_net = init_net(mv, args.seed)

    payload = build_export_payload(
        best_net, val_s, monster_vocab=monster_vocab, alpha=DEFAULT_ALPHA,
        val_mse=final_mse, base_mse=base_mse, pearson_r=pearson_r, train_n=len(train_s),
    )
    for out_path in (args.out, args.mirror):
        if not out_path:
            continue
        os.makedirs(os.path.dirname(out_path), exist_ok=True)
        with open(out_path, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, separators=(",", ":"))
        print(f"[combat_cross_attn] exported v4 -> {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
