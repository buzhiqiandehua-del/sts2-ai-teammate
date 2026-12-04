#!/usr/bin/env python3
"""Directive #5.225 unit tests: retention cap, recency decay, and NNUE room_is_elite."""

import json
import math
import os
import py_compile
import sys
import tempfile
import time
from datetime import datetime, timedelta

REPO_ROOT = r"F:\dev\AiTeammate"
RL_DIR = os.path.join(REPO_ROOT, "scripts", "rl_worker")
if RL_DIR not in sys.path:
    sys.path.insert(0, RL_DIR)

import train_from_traces as tft
import train_nnue_value as nnue


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_py_compile_all():
    for name in (
        "train_from_traces.py",
        "train_nnue_value.py",
        "train_deepsets_draft.py",
        "train_cross_attn_draft.py",
    ):
        py_compile.compile(os.path.join(RL_DIR, name), doraise=True)
    print("[PASS] py_compile all 4 trainer scripts")


def test_retention_cap_source():
    btr_path = os.path.join(REPO_ROOT, "src", "BattleTraceRecorder.cs")
    with open(btr_path, "r", encoding="utf-8") as fh:
        txt = fh.read()
    assert_true("EnforceRetention(dir, 20000);" in txt, "BattleTraceRecorder.cs missing EnforceRetention(dir, 20000);")
    assert_true("SearchOption.TopDirectoryOnly" in txt, "BattleTraceRecorder.cs missing TopDirectoryOnly")
    print("[PASS] BattleTraceRecorder.cs retention cap=20000 & TopDirectoryOnly")


def test_recency_weight():
    now_dt = datetime(2026, 11, 26, 12, 0, 0)
    now_ts = now_dt.timestamp()

    def fname(days_ago, prefix="battle"):
        dt = now_dt - timedelta(days=days_ago)
        if prefix == "macro":
            return f"macro-{dt.strftime('%Y%m%d-%H%M%S')}.jsonl"
        return f"battle-{dt.strftime('%Y%m%d-%H%M%S')}-1234.jsonl"

    w_0d = tft.compute_recency_weight(fname(0), now_ts=now_ts, is_human=False)
    w_3d = tft.compute_recency_weight(fname(3), now_ts=now_ts, is_human=False)
    w_7d = tft.compute_recency_weight(fname(7), now_ts=now_ts, is_human=False)
    w_14d = tft.compute_recency_weight(fname(14), now_ts=now_ts, is_human=False)
    w_30d = tft.compute_recency_weight(fname(30), now_ts=now_ts, is_human=False)
    w_macro_7d = tft.compute_recency_weight(fname(7, "macro"), now_ts=now_ts, is_human=False)
    w_human_30d = tft.compute_recency_weight(fname(30), now_ts=now_ts, is_human=True)

    for val in (w_0d, w_3d, w_7d, w_14d, w_30d, w_macro_7d, w_human_30d):
        assert_true(math.isfinite(val) and not math.isnan(val), f"non-finite weight: {val}")

    assert_true(abs(w_0d - 1.30) < 1e-9, f"expected 0d=1.30, got {w_0d}")
    assert_true(abs(w_3d - 1.30) < 1e-9, f"expected 3d=1.30, got {w_3d}")
    assert_true(0.80 < w_7d < 1.30, f"expected 0.80 < 7d < 1.30, got {w_7d}")
    assert_true(abs(w_7d - w_macro_7d) < 1e-9, f"macro vs battle mismatch: {w_7d} vs {w_macro_7d}")
    assert_true(abs(w_14d - 0.80) < 1e-9, f"expected 14d=0.80, got {w_14d}")
    assert_true(abs(w_30d - 0.50) < 1e-9, f"expected 30d=0.50, got {w_30d}")
    assert_true(w_0d >= w_7d >= w_30d, f"not monotonic: {w_0d}, {w_7d}, {w_30d}")
    assert_true(abs(w_human_30d - 1.0) < 1e-9, f"expected is_human=True -> 1.0, got {w_human_30d}")

    # Fallback to os.path.getmtime when filename has no timestamp
    with tempfile.TemporaryDirectory() as tmp:
        p = os.path.join(tmp, "custom_trace.jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.write("{}\n")
        old_ts = (now_dt - timedelta(days=30)).timestamp()
        os.utime(p, (old_ts, old_ts))
        w_mtime = tft.compute_recency_weight(p, now_ts=now_ts, is_human=False)
        assert_true(abs(w_mtime - 0.50) < 1e-9, f"expected mtime 30d=0.50, got {w_mtime}")

    print(
        f"[PASS] compute_recency_weight: 0d={w_0d:.3f} 7d={w_7d:.3f} "
        f"14d={w_14d:.3f} 30d={w_30d:.3f} human_30d={w_human_30d:.3f}"
    )


def test_nnue_room_is_elite():
    assert_true(nnue.INPUT_DIM == 48, f"INPUT_DIM={nnue.INPUT_DIM}")
    assert_true(nnue.WEIGHT_COUNT == 5249, f"WEIGHT_COUNT={nnue.WEIGHT_COUNT}")
    assert_true(len(nnue.FEATURE_NAMES) == 48, "FEATURE_NAMES len != 48")
    assert_true(nnue.FEATURE_NAMES[44] == "room_is_elite", f"idx 44={nnue.FEATURE_NAMES[44]}")
    assert_true(nnue.FEATURE_NAMES[45] == "room_is_boss", f"idx 45={nnue.FEATURE_NAMES[45]}")

    with tempfile.TemporaryDirectory() as tmp:
        def write_battle(name, enemy_id, room_tier, result="win"):
            p = os.path.join(tmp, name)
            lines = [
                {
                    "ev": "battle_start",
                    "battle_id": name,
                    "room_type": "CombatRoom",
                    "players": [{"actor": "P1", "hp": 70, "max_hp": 80, "deck": ["STRIKE_IRONCLAD"]}],
                    "enemies": [{"id": enemy_id, "hp": 100, "max_hp": 100}],
                },
                {
                    "ev": "turn_end_state",
                    "turn": 1,
                    "actor": "P1",
                    "room_tier": room_tier,
                    "act": 1,
                    "players": [{"actor": "P1", "hp": 65, "max_hp": 80, "block": 5, "energy": 0}],
                    "enemies": [{"id": enemy_id, "hp": 80, "max_hp": 100, "block": 0}],
                },
                {
                    "ev": "battle_end",
                    "result": result,
                    "turns": 3,
                    "final_players": [{"actor": "P1", "hp": 60, "max_hp": 80}],
                },
            ]
            with open(p, "w", encoding="utf-8") as fh:
                for obj in lines:
                    fh.write(json.dumps(obj) + "\n")

        write_battle("battle-20261126-100001-1.jsonl", "MONSTER.BYGONE_EFFIGY", "Normal", "win")
        write_battle("battle-20261126-100002-2.jsonl", "MONSTER.TERROR_EEL", "Elite", "lose")
        write_battle("battle-20261126-100003-3.jsonl", "MONSTER.CEREMONIAL_BEAST", "Boss", "win")
        write_battle("battle-20261126-100004-4.jsonl", "MONSTER.NIBBIT", "Normal", "win")

        battles = nnue.load_battles(tmp)
        assert_true(len(battles) == 4, f"expected 4 battles, got {len(battles)}")
        samples = nnue.build_samples(battles)
        assert_true(len(samples) == 4, f"expected 4 samples, got {len(samples)}")

        elite_vals = [s["x"][44] for s in samples]
        boss_vals = [s["x"][45] for s in samples]
        assert_true(sum(elite_vals) == 2.0, f"expected 2 elite samples (from ELITE_IDS + room_tier), got {elite_vals}")
        assert_true(sum(boss_vals) == 1.0, f"expected 1 boss sample, got {boss_vals}")

        mean = [sum(s["x"][i] for s in samples) / len(samples) for i in range(nnue.INPUT_DIM)]
        std = [max(0.05, math.sqrt(sum((s["x"][i] - mean[i]) ** 2 for s in samples) / len(samples))) for i in range(nnue.INPUT_DIM)]
        assert_true(mean[44] > 0.0 and std[44] > 0.05, f"room_is_elite mean/std dead: mean={mean[44]} std={std[44]}")
        nnue.normalize(samples, mean, std)
        net, mse = nnue.train(samples, samples, seed=42, epochs=5, batch=2, lr=0.01, l2=1e-4)
        w44 = sum(abs(net["w1"][o][44]) for o in range(nnue.HIDDEN1))
        assert_true(w44 > 1e-5 and math.isfinite(mse), f"room_is_elite dead or non-finite: w44={w44} mse={mse}")

    print("[PASS] NNUE room_is_elite active & non-dead (48-dim, WEIGHT_COUNT=5249)")


if __name__ == "__main__":
    test_py_compile_all()
    test_retention_cap_source()
    test_recency_weight()
    test_nnue_room_is_elite()
    print("[ALL PASS] test_5_225.py")
