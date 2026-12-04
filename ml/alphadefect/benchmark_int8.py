#!/usr/bin/env python3
"""Quantize IRONCLAD v28 macro ONNX to INT8 (dynamic) and benchmark 1T / 4T CPU over 500 frames.

Uses onnxruntime.quantization.shape_inference.quant_pre_process (skip_symbolic_shape=True),
targets weight-bearing MatMul/Gemm nodes (per_channel=True, QuantType.QInt8) while preserving
sparse Gather embedding lookups in FP32, and runs an automatic multi-stage sensitivity
cascade until Top-1 >= 98.5% and Top-2 >= 99.8% across all 500 frames.
NO x86 CPU FP16 is used anywhere.
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from typing import Any

import numpy as np
import onnx
import onnxruntime as ort
from onnxruntime.quantization import QuantType, quantize_dynamic, shape_inference

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from export_macro_onnx import CAND_FEATS_V28, REF_ROOT, TOK_FEATS_V28, generate_macro_frames  # noqa: E402
from sts2rl.catalog import Catalog  # noqa: E402


def _make_session(onnx_path: Path, threads: int) -> ort.InferenceSession:
    so = ort.SessionOptions()
    so.intra_op_num_threads = int(threads)
    so.inter_op_num_threads = 1
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    return ort.InferenceSession(str(onnx_path), sess_options=so, providers=["CPUExecutionProvider"])


def _obs_to_feed(f) -> dict[str, np.ndarray]:
    return {
        "header": f.header.astype(np.int64),
        "tok_ints": f.tok_ints.astype(np.int64),
        "tok_feats": f.tok_feats[:, :TOK_FEATS_V28].astype(np.float32),
        "cand_ints": f.cand_ints.astype(np.int64),
        "cand_feats": f.cand_feats[:, :CAND_FEATS_V28].astype(np.float32),
    }


def _eval_quality(
    fp32_sess: ort.InferenceSession, test_sess: ort.InferenceSession, feeds: list[dict[str, np.ndarray]]
) -> dict[str, Any]:
    top1_ok = 0
    top2_ok = 0
    max_lg_diff = 0.0
    mean_lg_diffs: list[float] = []
    max_val_diff = 0.0

    for feed in feeds:
        lg_f, v_f = fp32_sess.run(["cand_logits", "state_value"], feed)
        lg_q, v_q = test_sess.run(["cand_logits", "state_value"], feed)
        if int(np.argmax(lg_q)) == int(np.argmax(lg_f)):
            top1_ok += 1
        k = min(2, lg_f.shape[0])
        top2_f = set(np.argsort(-lg_f)[:k].tolist())
        if int(np.argmax(lg_q)) in top2_f:
            top2_ok += 1
        diffs = np.abs(lg_q - lg_f)
        max_lg_diff = max(max_lg_diff, float(np.max(diffs)))
        mean_lg_diffs.append(float(np.mean(diffs)))
        max_val_diff = max(max_val_diff, float(np.max(np.abs(v_q - v_f))))

    n = len(feeds)
    return {
        "num_frames": n,
        "top1_matches": top1_ok,
        "top1_agreement": top1_ok / n,
        "top2_matches": top2_ok,
        "top2_agreement": top2_ok / n,
        "max_abs_logit_diff": max_lg_diff,
        "mean_abs_logit_diff": float(np.mean(mean_lg_diffs)),
        "max_abs_value_diff": max_val_diff,
    }


def _bench_latency(sess: ort.InferenceSession, feeds: list[dict[str, np.ndarray]], warmup: int = 20) -> dict[str, float]:
    for feed in feeds[:warmup]:
        sess.run(["cand_logits", "state_value"], feed)
    lat_ms = np.empty(len(feeds), dtype=np.float64)
    for i, feed in enumerate(feeds):
        t0 = time.perf_counter()
        sess.run(["cand_logits", "state_value"], feed)
        lat_ms[i] = (time.perf_counter() - t0) * 1000.0
    return {
        "mean_ms": float(np.mean(lat_ms)),
        "p50_ms": float(np.percentile(lat_ms, 50)),
        "p95_ms": float(np.percentile(lat_ms, 95)),
        "p99_ms": float(np.percentile(lat_ms, 99)),
    }


def _build_quant_stages(prep_model: onnx.ModelProto) -> list[tuple[str, set[str], list[str]]]:
    """Return ordered (stage_name, target_nodes_to_quantize, nodes_to_exclude) from widest to sharpest."""
    inits = {i.name for i in prep_model.graph.initializer}
    all_mm = [n for n in prep_model.graph.node if n.op_type in ("MatMul", "Gemm")]
    all_mm_names = [n.name for n in all_mm]
    w_nodes = [n.name for n in all_mm if any(inp in inits for inp in n.input)]

    def make_excl(keep: set[str]) -> list[str]:
        excl: list[str] = []
        for n in all_mm_names:
            if n not in keep:
                excl.append(n)
                excl.append(n + "_MatMul")
        return excl

    enc_ffn_all = {n for n in w_nodes if "/linear1" in n or "/linear2" in n}
    enc_ffn_pass2_all = {n for n in enc_ffn_all if "_1/" in n}
    enc_ffn_l2_5_pass2 = {
        n for n in enc_ffn_pass2_all if any(f"/enc_layers.{L}/" in n for L in (2, 3, 4, 5))
    }
    enc_ffn_l3_5_pass2 = {
        n for n in enc_ffn_pass2_all if any(f"/enc_layers.{L}/" in n for L in (3, 4, 5))
    }
    enc_ffn_l3_5_l2 = {
        n for n in w_nodes if any(f"/enc_layers.{L}/linear2" in n for L in (3, 4, 5))
    }
    enc_ffn_l4_5_l2 = {
        n for n in w_nodes if any(f"/enc_layers.{L}/linear2" in n for L in (4, 5))
    }

    candidates = [
        ("all_weight_matmul_gemm", set(w_nodes)),
        ("enc_ffn_all_layers", enc_ffn_all),
        ("enc_ffn_pass2_all", enc_ffn_pass2_all),
        ("enc_ffn_pass2_L2_to_5", enc_ffn_l2_5_pass2),
        ("enc_ffn_pass2_L3_to_5", enc_ffn_l3_5_pass2),
        ("enc_ffn_L3_to_5_linear2", enc_ffn_l3_5_l2),
        ("enc_ffn_L4_to_5_linear2", enc_ffn_l4_5_l2),
    ]
    return [(name, keep, make_excl(keep)) for name, keep in candidates if keep]


def run_quantize_and_bench(
    fp32_path: Path,
    int8_path: Path,
    n_frames: int = 500,
    seed: int = 20261202,
    top1_target: float = 0.985,
    top2_target: float = 0.998,
) -> dict[str, Any]:
    meta_path = fp32_path.parent / "macro_ironclad_v28_meta.json"
    meta_doc = json.loads(meta_path.read_text(encoding="utf-8"))
    vocab = Catalog(meta_doc["catalog_version"]).vocab
    catalog_json = REF_ROOT / "engine" / "catalog" / meta_doc["catalog_version"] / "catalog.json"
    frames = generate_macro_frames(vocab, catalog_json, count=n_frames, seed=seed)
    feeds = [_obs_to_feed(f) for f in frames]

    prep_path = int8_path.with_name(int8_path.stem + "_prep.onnx")
    shape_inference.quant_pre_process(str(fp32_path), str(prep_path), skip_symbolic_shape=True)
    prep_model = onnx.load(str(prep_path))
    stages = _build_quant_stages(prep_model)

    fp32_1t = _make_session(fp32_path, threads=1)
    sensitivity_log: list[dict[str, Any]] = []
    chosen_stage = None
    chosen_qual: dict[str, Any] = {}
    chosen_quantized_nodes: list[str] = []
    chosen_excluded_nodes: list[str] = []

    try:
        for stage_name, keep_nodes, excl_nodes in stages:
            cand_path = int8_path.with_name(int8_path.stem + f"_{stage_name}.onnx")
            quantize_dynamic(
                model_input=str(prep_path),
                model_output=str(cand_path),
                op_types_to_quantize=["MatMul", "Gemm"],
                weight_type=QuantType.QInt8,
                per_channel=True,
                nodes_to_exclude=excl_nodes,
            )
            sess_cand = _make_session(cand_path, threads=1)
            q_cand = _eval_quality(fp32_1t, sess_cand, feeds)
            sensitivity_log.append(
                {
                    "stage": stage_name,
                    "quantized_matmul_gemm_count": len(keep_nodes),
                    **q_cand,
                }
            )
            if chosen_stage is None and q_cand["top1_agreement"] >= top1_target and q_cand["top2_agreement"] >= top2_target:
                cand_path.replace(int8_path)
                chosen_stage = stage_name
                chosen_qual = q_cand
                chosen_quantized_nodes = sorted(keep_nodes)
                chosen_excluded_nodes = sorted(excl_nodes)
                break
            else:
                # Keep fallback best in case none passes, otherwise remove
                if stage_name == stages[-1][0] and chosen_stage is None:
                    cand_path.replace(int8_path)
                    chosen_stage = stage_name
                    chosen_qual = q_cand
                    chosen_quantized_nodes = sorted(keep_nodes)
                    chosen_excluded_nodes = sorted(excl_nodes)
                else:
                    cand_path.unlink(missing_ok=True)
    finally:
        prep_path.unlink(missing_ok=True)

    # Benchmark 1T and 4T CPU for FP32 and chosen INT8
    fp32_4t = _make_session(fp32_path, threads=4)
    int8_1t = _make_session(int8_path, threads=1)
    int8_4t = _make_session(int8_path, threads=4)

    lat_fp32_1t = _bench_latency(fp32_1t, feeds)
    lat_fp32_4t = _bench_latency(fp32_4t, feeds)
    lat_int8_1t = _bench_latency(int8_1t, feeds)
    lat_int8_4t = _bench_latency(int8_4t, feeds)

    fp32_bytes = fp32_path.stat().st_size
    int8_bytes = int8_path.stat().st_size

    int8_model = onnx.load(str(int8_path))
    quant_ops_count = {
        op: sum(1 for n in int8_model.graph.node if n.op_type == op)
        for op in ("DynamicQuantizeLinear", "MatMulInteger", "QLinearMatMul")
    }

    report = {
        "fp32_file": fp32_path.name,
        "int8_file": int8_path.name,
        "fp32_size_bytes": fp32_bytes,
        "fp32_size_mb": round(fp32_bytes / (1024 * 1024), 3),
        "int8_size_bytes": int8_bytes,
        "int8_size_mb": round(int8_bytes / (1024 * 1024), 3),
        "size_reduction_ratio": round(fp32_bytes / max(1, int8_bytes), 3),
        "quantization_strategy": {
            "selected_stage": chosen_stage,
            "op_types_to_quantize": ["MatMul", "Gemm"],
            "weight_type": "QInt8",
            "per_channel": True,
            "gather_embeddings_kept_fp32": True,
            "quantized_node_count": len(chosen_quantized_nodes),
            "quantized_nodes": chosen_quantized_nodes,
            "excluded_matmul_gemm_count": len(chosen_excluded_nodes),
            "onnx_quant_ops": quant_ops_count,
        },
        "quality": chosen_qual,
        "sensitivity_log": sensitivity_log,
        "latency": {
            "fp32_1t": lat_fp32_1t,
            "fp32_4t": lat_fp32_4t,
            "int8_1t": lat_int8_1t,
            "int8_4t": lat_int8_4t,
        },
        "targets": {
            "top1_min": top1_target,
            "top2_min": top2_target,
            "passed": bool(chosen_qual["top1_agreement"] >= top1_target and chosen_qual["top2_agreement"] >= top2_target),
        },
    }
    out_json = fp32_path.parent / "macro_int8_benchmark.json"
    out_json.write_text(json.dumps(report, indent=2), encoding="utf-8")
    return report


def main() -> None:
    parser = argparse.ArgumentParser(description="Dynamic INT8 quantization + 500-frame 1T/4T CPU benchmark")
    parser.add_argument("--fp32", type=Path, default=SCRIPT_DIR / "macro_ironclad_v28_fp32.onnx")
    parser.add_argument("--int8", type=Path, default=SCRIPT_DIR / "macro_ironclad_v28_int8.onnx")
    parser.add_argument("--frames", type=int, default=500)
    args = parser.parse_args()

    rep = run_quantize_and_bench(args.fp32, args.int8, n_frames=args.frames)
    q = rep["quality"]
    l = rep["latency"]
    qs = rep["quantization_strategy"]
    print(
        f"[STAGE] selected={qs['selected_stage']} (quantized={qs['quantized_node_count']} MatMul/Gemm nodes, "
        f"MatMulInteger={qs['onnx_quant_ops']['MatMulInteger']}, DynamicQuantizeLinear={qs['onnx_quant_ops']['DynamicQuantizeLinear']})"
    )
    print(f"[SIZE] FP32={rep['fp32_size_mb']:.2f} MB -> INT8={rep['int8_size_mb']:.2f} MB (ratio={rep['size_reduction_ratio']:.2f}x)")
    print(
        f"[QUALITY {q['num_frames']} frames] Top-1={q['top1_matches']}/{q['num_frames']} ({q['top1_agreement']*100:.2f}%), "
        f"Top-2={q['top2_matches']}/{q['num_frames']} ({q['top2_agreement']*100:.2f}%), "
        f"max_logit_diff={q['max_abs_logit_diff']:.4f}, mean_logit_diff={q['mean_abs_logit_diff']:.4f}, "
        f"max_val_diff={q['max_abs_value_diff']:.4f}"
    )
    print(
        f"[LATENCY 1T] FP32 p50={l['fp32_1t']['p50_ms']:.2f}ms p95={l['fp32_1t']['p95_ms']:.2f}ms | "
        f"INT8 p50={l['int8_1t']['p50_ms']:.2f}ms p95={l['int8_1t']['p95_ms']:.2f}ms"
    )
    print(
        f"[LATENCY 4T] FP32 p50={l['fp32_4t']['p50_ms']:.2f}ms p95={l['fp32_4t']['p95_ms']:.2f}ms | "
        f"INT8 p50={l['int8_4t']['p50_ms']:.2f}ms p95={l['int8_4t']['p95_ms']:.2f}ms"
    )
    if not rep["targets"]["passed"]:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
