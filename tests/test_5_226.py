#!/usr/bin/env python3
"""Directive #5.226 / #5.227 / #5.229 v3 unit tests: Per-Class Heads, NumPy Parity & 4-way Parallelism."""

import json
import math
import os
import py_compile
import random
import sys
import tempfile

REPO_ROOT = r"F:\dev\AiTeammate"
RL_DIR = os.path.join(REPO_ROOT, "scripts", "rl_worker")
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
for d in (RL_DIR, SCRIPTS_DIR):
    if d not in sys.path:
        sys.path.insert(0, d)

import train_combat_cross_attn as cca
import train_nnue_value as tnv


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_py_compile():
    for path in (
        os.path.join(RL_DIR, "train_from_traces.py"),
        os.path.join(RL_DIR, "train_nnue_value.py"),
        os.path.join(RL_DIR, "train_deepsets_draft.py"),
        os.path.join(RL_DIR, "train_cross_attn_draft.py"),
        os.path.join(RL_DIR, "train_combat_cross_attn.py"),
        os.path.join(SCRIPTS_DIR, "run_ab_reranker_5_227.py"),
    ):
        py_compile.compile(path, doraise=True)
    print("[PASS] py_compile all training & A/B scripts")


def test_v3_per_class_heads_and_zero_init():
    assert_true(cca.VERSION == 3, f"expected VERSION==3, got {cca.VERSION}")
    assert_true(cca.Q_DIM == 24 and cca.K_DIM == 24, f"expected 24/24, got {cca.Q_DIM}/{cca.K_DIM}")
    assert_true(cca.DEFAULT_ALPHA == 45.0, f"expected DEFAULT_ALPHA==45.0, got {cca.DEFAULT_ALPHA}")

    net = cca.init_net(monster_vocab_size=5, seed=5229)
    for k in ("w_rho2", "b_rho2", "w_rho2_cls", "b_rho2_cls"):
        assert_true(all(v == 0.0 for v in net[k]), f"{k} not zero-initialized")

    rng = random.Random(123)
    sample = {
        "q_feats": [[rng.uniform(0.0, 1.0) for _ in range(16)] for _ in range(4)],
        "q_chars": [6, 1, 2, 3],
        "k_feats": [[rng.uniform(0.0, 1.0) for _ in range(16)] for _ in range(5)],
        "k_monsters": [0, 1, 2, 3, 4],
        "ctx": [rng.uniform(0.0, 1.0) for _ in range(cca.CTX_DIM)],
        "y": 0.75,
        "w": 1.0,
    }
    out, cache = cca.forward_sample(net, sample)
    assert_true(out == 0.0, f"zero-head v3 forward must equal 0.0, got {out}")

    grad = cca.zero_grad(5)
    cca.backprop_sample(net, sample, grad, cache, 1.0)
    assert_true(abs(grad["b_rho2"][0]) > 1e-4, "grad b_rho2 must be non-zero")
    assert_true(abs(grad["b_rho2_cls"][6]) > 1e-4, "grad b_rho2_cls[6] must be non-zero for Fool actor")
    assert_true(all(grad["b_rho2_cls"][c] == 0.0 for c in range(6)), "other class heads must stay untouched")

    # Verify independent per-class heads differentiate Fool (cls 6) vs Ironclad (cls 1)
    cnet = {
        "w_q": [0.0] * (cca.ATTN_DIM * cca.Q_DIM), "b_q": [0.0] * cca.ATTN_DIM,
        "w_k": [0.0] * (cca.ATTN_DIM * cca.K_DIM), "b_k": [0.0] * cca.ATTN_DIM,
        "w_v": [0.1] * (cca.ATTN_DIM * cca.K_DIM), "b_v": [0.0] * cca.ATTN_DIM,
        "w_rho1": [0.01] * (cca.RHO_H1 * cca.RHO_IN_DIM), "b_rho1": [0.0] * cca.RHO_H1,
        "w_rho2": [0.02] * cca.RHO_H1, "b_rho2": [0.05],
        "w_rho2_cls": [0.0] * (cca.CHAR_VOCAB_SIZE * cca.RHO_H1),
        "b_rho2_cls": [0.0] * cca.CHAR_VOCAB_SIZE,
        "char_emb": [1.0] * (cca.CHAR_VOCAB_SIZE * cca.CHAR_EMB_DIM),
        "monster_emb": [1.0] * (2 * cca.MONSTER_EMB_DIM),
    }
    cnet["b_rho2_cls"][1] = -0.25   # IRONCLAD residual
    cnet["b_rho2_cls"][6] = 0.30    # FOOL residual
    for r in range(cca.RHO_H1):
        cnet["w_rho2_cls"][6 * cca.RHO_H1 + r] = 0.01

    s_iron = {"q_feats": [[1.0] * 16, [1.0] * 16], "q_chars": [1, 2], "k_feats": [[1.0] * 16] * 5, "k_monsters": [1] * 5, "ctx": [0.5] * 8, "y": 0.0, "w": 1.0}
    s_fool = {"q_feats": [[1.0] * 16, [1.0] * 16], "q_chars": [6, 2], "k_feats": [[1.0] * 16] * 5, "k_monsters": [1] * 5, "ctx": [0.5] * 8, "y": 0.0, "w": 1.0}
    out_iron, _ = cca.forward_sample(cnet, s_iron)
    out_fool, _ = cca.forward_sample(cnet, s_fool)
    # h1 = 1.0 -> iron raw = 0.69 - 0.25 = 0.44; fool raw = 0.69 + 0.32 + 0.30 = 1.31
    assert_true(abs(out_iron - math.tanh(0.44)) < 1e-4, f"iron mismatch: {out_iron}")
    assert_true(abs(out_fool - math.tanh(1.31)) < 1e-4, f"fool mismatch: {out_fool}")

    if cca.HAS_NUMPY:
        np_iron = cca.forward_sample_numpy(cnet, s_iron)
        np_fool = cca.forward_sample_numpy(cnet, s_fool)
        assert_true(abs(np_iron - out_iron) < 1e-4, f"numpy parity iron: {np_iron} vs {out_iron}")
        assert_true(abs(np_fool - out_fool) < 1e-4, f"numpy parity fool: {np_fool} vs {out_fool}")
        # Verify NNUE numpy forward matches pure python
        nnet = tnv.init_net(5193)
        z = [0.25] * tnv.INPUT_DIM
        py_n, _, _, _, _ = tnv.forward(nnet, z)
        np_n, _, _ = tnv.forward_numpy_batch(nnet, cca.np.asarray([z], dtype=cca.np.float64))
        assert_true(abs(float(np_n[0]) - py_n) < 1e-6, f"nnue numpy parity: {np_n[0]} vs {py_n}")
        print("[PASS] Optional NumPy forward parity verified (< 1e-4)")
    else:
        print("[SKIP] numpy not installed in this environment (fallback pure-Python verified)")

    print(f"[PASS] v3 Per-Class Head verified: iron={out_iron:.6f} fool={out_fool:.6f}")


def test_parallel_orchestration_wiring():
    tft_txt = open(os.path.join(RL_DIR, "train_from_traces.py"), "r", encoding="utf-8").read()
    assert_true("concurrent.futures.ThreadPoolExecutor(max_workers=4)" in tft_txt, "missing 4-way ThreadPoolExecutor")
    for s in ("train_nnue_value.py", "train_deepsets_draft.py", "train_cross_attn_draft.py", "train_combat_cross_attn.py"):
        assert_true(s in tft_txt, f"missing {s} in train_from_traces.py parallel tasks")

    cca_cs = open(os.path.join(REPO_ROOT, "src", "CombatCrossAttnReranker5_226.cs"), "r", encoding="utf-8").read()
    assert_true("public const int Version = 3;" in cca_cs, "C# Version != 3")
    assert_true("w_rho2_cls" in cca_cs and "b_rho2_cls" in cca_cs, "C# missing per-class heads")
    assert_true("LegacyVersion2" in cca_cs, "C# missing v2 backward compat")
    print("[PASS] 4-way parallel & C# v3 wiring verified")


if __name__ == "__main__":
    test_py_compile()
    test_v3_per_class_heads_and_zero_init()
    test_parallel_orchestration_wiring()
    print("[ALL PASS] test_5_226.py (v3)")
