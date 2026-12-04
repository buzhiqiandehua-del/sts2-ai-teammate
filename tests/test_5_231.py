#!/usr/bin/env python3
"""Directive #5.231 unit tests:
1. NumPy vs pure-Python forward & 1-step gradient/Adam parity (< 1e-5) + JSON schema/finiteness
   for train_deepsets_draft.py and train_cross_attn_draft.py.
2. headless_climb_runner.py --workers validation, per-worker AppData/env isolation,
   single-writer JSONL merge, and cleanup without mutating profile1 save.
3. C# WorkerIsolation5_231 source & build wiring checks.
"""

import json
import math
import os
import py_compile
import random
import sys
import tempfile

REPO_ROOT = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO_ROOT, "scripts")
RL_DIR = os.path.join(SCRIPTS_DIR, "rl_worker")
for p in (SCRIPTS_DIR, RL_DIR):
    if p not in sys.path:
        sys.path.insert(0, p)

import headless_climb_runner as hcr
import train_deepsets_draft as tds
import train_cross_attn_draft as tca


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def _rand_vec(rng, n, lo=-1.0, hi=1.0):
    return [rng.uniform(lo, hi) for _ in range(n)]


def _make_deepsets_samples(seed=5231, count=12):
    rng = random.Random(seed)
    samples = []
    for i in range(count):
        n_self = 0 if i == 0 else rng.randint(1, 10)
        n_ally = 0 if i == 1 else rng.randint(1, 10)
        n_rel = 0 if i % 4 == 0 else rng.randint(1, 6)
        samples.append({
            "self": [_rand_vec(rng, tds.CARD_DIM, 0.0, 1.0) for _ in range(n_self)],
            "ally": [_rand_vec(rng, tds.CARD_DIM, 0.0, 1.0) for _ in range(n_ally)],
            "relics": [_rand_vec(rng, tds.RELIC_DIM, 0.0, 1.0) for _ in range(n_rel)],
            "ctx": _rand_vec(rng, tds.CTX_DIM, 0.0, 1.0),
            "y": rng.uniform(-1.0, 1.0),
            "w": rng.uniform(0.5, 2.0),
            "bid": f"b_{i}",
        })
    return samples


def _make_cross_attn_samples(seed=5232, count=12):
    rng = random.Random(seed)
    samples = []
    for i in range(count):
        n_ent = 0 if i == 0 else rng.randint(1, 16)
        samples.append({
            "q": _rand_vec(rng, tca.TOKEN_DIM, -0.5, 1.0),
            "ents": [_rand_vec(rng, tca.TOKEN_DIM, -0.5, 1.0) for _ in range(n_ent)],
            "ctx": _rand_vec(rng, tca.CTX_DIM, 0.0, 1.0),
            "y": rng.uniform(-1.0, 1.0),
            "w": rng.uniform(0.5, 2.0),
        })
    return samples


def test_deepsets_numpy_parity_and_schema():
    py_compile.compile(os.path.join(RL_DIR, "train_deepsets_draft.py"), doraise=True)
    if not tds._HAS_NUMPY:
        print("[SKIP] numpy not installed; skipping DeepSets NumPy parity test")
        return

    import numpy as np

    samples = _make_deepsets_samples(seed=5231, count=12)
    net_py = tds.init_net(5195)
    net_np = tds.net_to_np(net_py)

    packed = tds.pack_deepsets_batch(samples)
    preds_np, cache_np = tds.forward_batch_np(net_np, packed)
    max_fwd_err = 0.0
    for i, s in enumerate(samples):
        p_py, _ = tds.forward_sample(net_py, s)
        max_fwd_err = max(max_fwd_err, abs(p_py - float(preds_np[i])))
    assert_true(max_fwd_err < 1e-5, f"DeepSets forward parity err={max_fwd_err}")

    grad_py = tds.zero_grad()
    wsum = sum(s["w"] for s in samples) or 1.0
    for s in samples:
        _, c_py = tds.forward_sample(net_py, s)
        tds.backprop_sample(net_py, s, grad_py, c_py, s["w"] / wsum)

    grad_np = tds.zero_grad_np(net_np)
    tds.backprop_batch_np(net_np, packed, cache_np, grad_np, packed["w"] / wsum)

    max_grad_err = 0.0
    for k in net_py:
        arr_py = np.array(grad_py[k], dtype=np.float64)
        max_grad_err = max(max_grad_err, float(np.max(np.abs(arr_py - grad_np[k]))))
    assert_true(max_grad_err < 1e-5, f"DeepSets grad parity err={max_grad_err}")

    st_py = {k: (tds.zero_grad()[k], tds.zero_grad()[k]) for k in net_py}
    st_np = {k: (np.zeros_like(v), np.zeros_like(v)) for k, v in net_np.items()}
    tds.adam_step(net_py, grad_py, st_py, 0.0015, 1e-4, 1)
    tds.adam_step_np(net_np, grad_np, st_np, 0.0015, 1e-4, 1)

    max_step_err = 0.0
    for k in net_py:
        arr_py = np.array(net_py[k], dtype=np.float64)
        assert_true(bool(np.all(np.isfinite(net_np[k]))), f"non-finite DeepSets param {k}")
        max_step_err = max(max_step_err, float(np.max(np.abs(arr_py - net_np[k]))))
    assert_true(max_step_err < 1e-5, f"DeepSets 1-step Adam parity err={max_step_err}")

    flat = tds.flatten_net(tds.np_to_net(net_np))
    assert_true(len(flat["w_card"]) == tds.CARD_HIDDEN * tds.CARD_DIM, "bad w_card flat len")
    assert_true(len(flat["w_relic"]) == tds.RELIC_HIDDEN * tds.RELIC_DIM, "bad w_relic flat len")
    assert_true(len(flat["w_rho1"]) == tds.RHO_H1 * tds.RHO_IN, "bad w_rho1 flat len")
    assert_true(len(flat["w_rho2"]) == tds.RHO_H2 * tds.RHO_H1, "bad w_rho2 flat len")
    assert_true(len(flat["w_rho3"]) == tds.RHO_H2, "bad w_rho3 flat len")
    assert_true(all(math.isfinite(x) for arr in flat.values() for x in arr), "non-finite flat weights")
    print(f"[PASS] DeepSets NumPy parity (fwd={max_fwd_err:.2e}, grad={max_grad_err:.2e}, step={max_step_err:.2e})")


def test_cross_attn_numpy_parity_and_schema():
    py_compile.compile(os.path.join(RL_DIR, "train_cross_attn_draft.py"), doraise=True)
    if not tca._HAS_NUMPY:
        print("[SKIP] numpy not installed; skipping CrossAttn NumPy parity test")
        return

    import numpy as np

    samples = _make_cross_attn_samples(seed=5232, count=12)
    net_py = tca.init_net(5208)
    net_np = tca.net_to_np(net_py)

    packed = tca.pack_cross_attn_batch(samples)
    preds_np, _ = tca.forward_batch_np(net_np, packed)
    max_fwd_err = 0.0
    for i, s in enumerate(samples):
        p_py, _ = tca.forward_sample(net_py, s)
        max_fwd_err = max(max_fwd_err, abs(p_py - float(preds_np[i])))
    assert_true(max_fwd_err < 1e-5, f"CrossAttn forward parity err={max_fwd_err}")

    grad_py = tca.zero_grad()
    wsum = sum(s["w"] for s in samples) or 1.0
    for s in samples:
        tca.backprop_sample(net_py, s, grad_py, s["w"] / wsum)

    grad_np = tca.zero_grad_np(net_np)
    tca.backprop_batch_np(net_np, packed, grad_np, packed["w"] / wsum)

    max_grad_err = 0.0
    for k in net_py:
        arr_py = np.array(grad_py[k], dtype=np.float64).reshape(grad_np[k].shape)
        max_grad_err = max(max_grad_err, float(np.max(np.abs(arr_py - grad_np[k]))))
    assert_true(max_grad_err < 1e-5, f"CrossAttn grad parity err={max_grad_err}")

    st_py = {k: (tca.zero_grad()[k], tca.zero_grad()[k]) for k in net_py}
    st_np = {k: (np.zeros_like(v), np.zeros_like(v)) for k, v in net_np.items()}
    tca.adam_step(net_py, st_py, grad_py, 0.002, 1e-4, 1)
    tca.adam_step_np(net_np, st_np, grad_np, 0.002, 1e-4, 1)

    max_step_err = 0.0
    exported = tca.np_to_net(net_np)
    for k in net_py:
        arr_py = np.array(net_py[k], dtype=np.float64)
        arr_np_flat = np.array(exported[k], dtype=np.float64)
        assert_true(bool(np.all(np.isfinite(arr_np_flat))), f"non-finite CrossAttn param {k}")
        max_step_err = max(max_step_err, float(np.max(np.abs(arr_py - arr_np_flat))))
    assert_true(max_step_err < 1e-5, f"CrossAttn 1-step Adam parity err={max_step_err}")

    mse_py, b_py, r_py = tca.eval_samples(net_py, samples)
    mse_np, b_np, r_np = tca.eval_samples_np(net_np, samples)
    assert_true(abs(mse_py - mse_np) < 1e-5 and abs(b_py - b_np) < 1e-5 and abs(r_py - r_np) < 1e-5,
                "eval_samples_np mismatch")
    assert_true(len(exported["w_q"]) == tca.ATTN_DIM * tca.TOKEN_DIM, "bad w_q len")
    assert_true(len(exported["w_k"]) == tca.ATTN_DIM * tca.TOKEN_DIM, "bad w_k len")
    assert_true(len(exported["w_v"]) == tca.ATTN_DIM * tca.TOKEN_DIM, "bad w_v len")
    print(f"[PASS] CrossAttn NumPy parity (fwd={max_fwd_err:.2e}, grad={max_grad_err:.2e}, step={max_step_err:.2e})")


def test_runner_workers_isolation_merge_cleanup():
    py_compile.compile(os.path.join(SCRIPTS_DIR, "headless_climb_runner.py"), doraise=True)

    assert_true(hcr.clamp_workers(0) == 1, "clamp_workers(0) != 1")
    assert_true(hcr.clamp_workers(-3) == 1, "clamp_workers(-3) != 1")
    assert_true(hcr.clamp_workers(4) == 4, "clamp_workers(4) != 4")
    assert_true(hcr.clamp_workers(99) == 8, "clamp_workers(99) != 8")

    args_def = hcr.parse_args(["--runs", "2"])
    assert_true(args_def.workers == 1, f"default workers != 1: {args_def.workers}")
    args_w = hcr.parse_args(["--runs", "6", "--workers", "4", "--act1-boss-curriculum"])
    assert_true(args_w.workers == 4, "workers=4 not parsed")

    with tempfile.TemporaryDirectory() as tmp:
        real_app = os.path.join(tmp, "real_app")
        p1_dir = os.path.join(real_app, "SlayTheSpire2", "steam", "76561198000000001", "modded", "profile1")
        p1_saves = os.path.join(p1_dir, "saves")
        def_dir = os.path.join(real_app, "SlayTheSpire2", "default", "1")
        os.makedirs(p1_saves, exist_ok=True)
        os.makedirs(def_dir, exist_ok=True)
        with open(os.path.join(def_dir, "settings.save"), "w", encoding="utf-8") as fh:
            fh.write('{"language":"zhs"}')
        with open(os.path.join(p1_dir, "progress.save"), "w", encoding="utf-8") as fh:
            fh.write('{"unlocks":[]}')
        with open(os.path.join(p1_saves, "current_run_mp.save"), "w", encoding="utf-8") as fh:
            fh.write("PLAYER_ACTIVE_SAVE")

        workers_root = os.path.join(tmp, "workers_root")
        w1_app, w1_saves = hcr.prepare_worker_appdata(real_app, os.path.join(workers_root, "w1"))
        assert_true(os.path.isfile(os.path.join(w1_app, "SlayTheSpire2", "default", "1", "settings.save")),
                    "missing seeded settings.save")
        assert_true(os.path.isfile(os.path.join(os.path.dirname(w1_saves), "progress.save")),
                    "missing seeded progress.save")
        assert_true(not os.path.exists(os.path.join(w1_saves, "current_run_mp.save")),
                    "must NOT copy live current_run_mp.save into worker")

        w1_sum = os.path.join(tmp, "headless_runs_w1.jsonl")
        env = hcr.build_worker_env(args_w, 3, w1_sum, worker_id="w1", real_appdata=real_app,
                                   worker_appdata=w1_app, worker_saves_dir=w1_saves)
        assert_true(env.get("AITEAMMATE_WORKER_ID") == "w1", "missing AITEAMMATE_WORKER_ID")
        assert_true(env.get("AITEAMMATE_APPDATA_ISOLATED") == "1", "missing AITEAMMATE_APPDATA_ISOLATED")
        assert_true(env.get("AITEAMMATE_WORKER_SAVES_DIR") == w1_saves, "missing AITEAMMATE_WORKER_SAVES_DIR")
        assert_true(env.get("APPDATA") == w1_app, "missing per-worker APPDATA")
        assert_true(env.get("AITEAMMATE_SUMMARY_PATH") == w1_sum, "missing worker summary path")

        main_sum = os.path.join(tmp, "headless_runs.jsonl")
        hcr.append_jsonl_record(main_sum, {"run_idx": 1, "worker_id": "w1", "result": "win"})
        hcr.append_jsonl_record(main_sum, {"run_idx": 2, "worker_id": "w2", "result": "lose"})
        lines = [json.loads(ln) for ln in open(main_sum, "r", encoding="utf-8").read().splitlines() if ln.strip()]
        assert_true(len(lines) == 2 and lines[0]["worker_id"] == "w1" and lines[1]["worker_id"] == "w2",
                    "merged JSONL mismatch")

        with open(w1_sum, "w", encoding="utf-8") as fh:
            fh.write("{}\n")
        hcr.cleanup_worker_artifacts(workers_root, [w1_sum])
        assert_true(not os.path.exists(workers_root), "workers_root not cleaned up")
        assert_true(not os.path.exists(w1_sum), "worker summary file not cleaned up")
        assert_true(open(os.path.join(p1_saves, "current_run_mp.save"), "r").read() == "PLAYER_ACTIVE_SAVE",
                    "original profile1 save mutated!")
    print("[PASS] runner --workers clamping, worker AppData isolation, merge & cleanup")


def test_csharp_source_wiring():
    wi_txt = open(os.path.join(REPO_ROOT, "src", "WorkerIsolation5_231.cs"), "r", encoding="utf-8").read()
    for sym in (
        "BuildBattleTraceFileName",
        "BuildMacroTraceFileName",
        "RewriteRunSaveFileName",
        "ResolveActiveSavesDir",
        "GetRunSavePathPrefix",
    ):
        assert_true(sym in wi_txt, f"WorkerIsolation5_231.cs missing {sym}")

    bt_txt = open(os.path.join(REPO_ROOT, "src", "BattleTraceRecorder.cs"), "r", encoding="utf-8").read()
    assert_true("WorkerIsolation5_231.BuildBattleTraceFileName" in bt_txt, "BattleTraceRecorder missing worker filename")
    assert_true("WorkerIsolation5_231.BuildMacroTraceFileName" in bt_txt, "MacroTraceRecorder missing worker filename")

    mod_txt = open(os.path.join(REPO_ROOT, "src", "AiTeammateMod.cs"), "r", encoding="utf-8").read()
    assert_true("WorkerIsolation5_231.InstallPatches(harmony);" in mod_txt, "AiTeammateMod missing InstallPatches")
    print("[PASS] C# WorkerIsolation5_231 & trace/save wiring verified")


if __name__ == "__main__":
    test_deepsets_numpy_parity_and_schema()
    test_cross_attn_numpy_parity_and_schema()
    test_runner_workers_isolation_merge_cleanup()
    test_csharp_source_wiring()
    print("[ALL PASS] test_5_231.py")
