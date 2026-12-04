#!/usr/bin/env python3
"""Directive #5.247 verification suite: AlphaDefect IRONCLAD v28 Macro ONNX Export, Parity, INT8 & Audit."""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as ort
import torch

REPO = Path(r"F:\dev\AiTeammate")
ML_DIR = REPO / "ml" / "alphadefect"
REF_DIR = REPO / "scratch" / "alphadefect_ref"
CKPT_PATH = REF_DIR / "weights" / "ironclad_ema_v24782.pt"
EXPECTED_CKPT_SHA256 = "78ba58312335b1a49823fdaf6aa263ee46f9dae46b5d4753bc609eb671588f20"

if str(ML_DIR) not in sys.path:
    sys.path.insert(0, str(ML_DIR))
if str(REF_DIR / "python") not in sys.path:
    sys.path.insert(0, str(REF_DIR / "python"))

from export_macro_onnx import (  # noqa: E402
    CAND_FEATS_V28,
    MODE_RUN,
    TOK_FEATS_V28,
    generate_macro_frames,
    load_reference_net,
)
from sts2rl.catalog import Catalog  # noqa: E402
from sts2rl.features import Ragged, collate_ragged  # noqa: E402

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


def run_tests() -> int:
    # 1. Compliance & deliverable layout checks
    required_files = [
        "macro_ironclad_v28_fp32.onnx",
        "macro_ironclad_v28_int8.onnx",
        "macro_io_spec.json",
        "macro_ironclad_v28_meta.json",
        "vocab_ironclad_v28.json",
        "macro_int8_benchmark.json",
        "obs_version_audit.md",
        "export_macro_onnx.py",
        "benchmark_int8.py",
    ]
    for fname in required_files:
        p = ML_DIR / fname
        check(p.exists() and p.stat().st_size > 0, f"Artifact exists and non-empty: ml/alphadefect/{fname}")

    # Verify NO Mega Crit catalog files leaked into mod/ or ml/alphadefect/
    mod_dir = REPO / "mod"
    leaked_ml = [p.name for p in ML_DIR.rglob("*catalog*.json")]
    leaked_mod = [p.name for p in mod_dir.rglob("*catalog*.json")] if mod_dir.exists() else []
    leaked_onnx_mod = [p.name for p in mod_dir.rglob("*.onnx")] if mod_dir.exists() else []
    check(not leaked_ml and not leaked_mod and not leaked_onnx_mod,
          f"No catalog tables in ml/mod and no Phase 1 ONNX bundled in mod/: {leaked_ml + leaked_mod + leaked_onnx_mod}")

    ckpt_sha = hashlib.sha256(CKPT_PATH.read_bytes()).hexdigest()
    check(ckpt_sha == EXPECTED_CKPT_SHA256, f"Checkpoint SHA256 verified: {ckpt_sha[:16]}...")

    # 2. Metadata & Vocab & IO Spec integrity
    meta = json.loads((ML_DIR / "macro_ironclad_v28_meta.json").read_text(encoding="utf-8"))
    vocab_doc = json.loads((ML_DIR / "vocab_ironclad_v28.json").read_text(encoding="utf-8"))
    io_spec = json.loads((ML_DIR / "macro_io_spec.json").read_text(encoding="utf-8"))

    check(meta["character"] == "IRONCLAD" and meta["obs_format"] == 28, "Meta character=IRONCLAD, obs_format=28")
    check(abs(float(meta["hl_beta"])) == 0.0, f"hl_beta == 0.0 confirmed ({meta['hl_beta']})")
    check(meta["content_names_count"] == 1195 and len(meta["content_names"]) == 1195, "content_names count == 1195")
    check(vocab_doc["vocab_n"] == 2557 and len(vocab_doc["keys"]) == 2557, "vocab_n == 2557 and keys len == 2557")
    check(vocab_doc["keys"][0] == "<pad>" and vocab_doc["keys"][1] == "<unk>", "Vocab indices 0=<pad>, 1=<unk>")
    check(len(vocab_doc["aliases"]) >= 7, f"Vocab aliases present ({len(vocab_doc['aliases'])})")
    check(set(io_spec["dynamic_axes"].keys()) == {"tok_ints", "tok_feats", "cand_ints", "cand_feats", "cand_logits"},
          "IO spec declares N_records & N_candidates dynamic axes cleanly")

    # 3. ONNX graph checks (FP32 & INT8): stripped heads, NO x86 CPU FP16, quantized ops present
    fp32_path = ML_DIR / "macro_ironclad_v28_fp32.onnx"
    int8_path = ML_DIR / "macro_ironclad_v28_int8.onnx"
    onnx.checker.check_model(str(fp32_path))
    onnx.checker.check_model(str(int8_path))
    check(True, "onnx.checker.check_model passed for FP32 and INT8 graphs")

    fp32_model = onnx.load(str(fp32_path))
    int8_model = onnx.load(str(int8_path))

    in_names = [i.name for i in fp32_model.graph.input]
    out_names = [o.name for o in fp32_model.graph.output]
    check(in_names == ["header", "tok_ints", "tok_feats", "cand_ints", "cand_feats"], f"ONNX inputs: {in_names}")
    check(out_names == ["cand_logits", "state_value"], f"ONNX outputs: {out_names}")

    # Confirm no FP16 tensors exist anywhere in FP32 or INT8 models
    fp16_elem_type = onnx.TensorProto.FLOAT16
    has_fp16_fp32 = any(t.data_type == fp16_elem_type for t in fp32_model.graph.initializer)
    has_fp16_int8 = any(t.data_type == fp16_elem_type for t in int8_model.graph.initializer)
    check(not has_fp16_fp32 and not has_fp16_int8, "Strictly NO x86 CPU FP16 initializers in FP32 or INT8 graphs")

    # Confirm combat / privileged / diagnostic heads are stripped from initializers
    init_names = [t.name for t in fp32_model.graph.initializer]
    forbidden_prefixes = (
        "cand_mlp.", "value_mlp.", "value_hl", "value_aux",
        "fh_pred", "fh_res", "fut_", "phi_mlp", "priv_enc", "priv_roll",
    )
    leaked_inits = [n for n in init_names if any(p in n for p in forbidden_prefixes)]
    check(not leaked_inits, f"Stripped heads absent from ONNX initializers (leaked={leaked_inits})")

    int8_ops = {n.op_type for n in int8_model.graph.node}
    check(bool(int8_ops & {"DynamicQuantizeLinear", "MatMulInteger", "QLinearMatMul"}),
          f"INT8 dynamic quantization ops present: {sorted(int8_ops & {'DynamicQuantizeLinear', 'MatMulInteger', 'QLinearMatMul'})}")

    # 4. >= 50-frame live parity check: Reference PyTorch vs ORT FP32 and edge-case N_candidates == 1
    net, blob = load_reference_net(CKPT_PATH)
    vocab = Catalog(str(blob["catalog_version"])).vocab
    cat_json = REF_DIR / "engine" / "catalog" / str(blob["catalog_version"]) / "catalog.json"
    frames = generate_macro_frames(vocab, cat_json, count=60, seed=20261203)

    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    sess_fp32 = ort.InferenceSession(str(fp32_path), sess_options=so, providers=["CPUExecutionProvider"])
    sess_int8 = ort.InferenceSession(str(int8_path), sess_options=so, providers=["CPUExecutionProvider"])

    max_lg_diff = 0.0
    max_val_diff = 0.0
    fp32_top1 = 0
    int8_top1 = 0
    saw_single_cand = False

    for f in frames:
        if f.num_actions == 1:
            saw_single_cand = True
        b = collate_ragged(Ragged.from_obs([f], mode=np.array([MODE_RUN], dtype=np.int64)), attend=False).to("cpu")
        with torch.inference_mode():
            ref_lg, ref_v = net.forward_infer(b)
            ref_lg_np = ref_lg[0, : f.num_actions].cpu().numpy()
            ref_v_np = ref_v[0].cpu().numpy().reshape(1)

        feed = {
            "header": f.header.astype(np.int64),
            "tok_ints": f.tok_ints.astype(np.int64),
            "tok_feats": f.tok_feats[:, :TOK_FEATS_V28].astype(np.float32),
            "cand_ints": f.cand_ints.astype(np.int64),
            "cand_feats": f.cand_feats[:, :CAND_FEATS_V28].astype(np.float32),
        }
        ort_lg, ort_v = sess_fp32.run(["cand_logits", "state_value"], feed)
        int8_lg, _ = sess_int8.run(["cand_logits", "state_value"], feed)

        max_lg_diff = max(max_lg_diff, float(np.max(np.abs(ort_lg - ref_lg_np))))
        max_val_diff = max(max_val_diff, float(np.max(np.abs(ort_v - ref_v_np))))
        if int(np.argmax(ort_lg)) == int(np.argmax(ref_lg_np)):
            fp32_top1 += 1
        if int(np.argmax(int8_lg)) == int(np.argmax(ort_lg)):
            int8_top1 += 1

    check(saw_single_cand, "Tested N_candidates == 1 dynamic edge case cleanly in both FP32 & INT8")
    check(max_lg_diff < 1e-4 and max_val_diff < 1e-4,
          f"PyTorch vs ORT FP32 over {len(frames)} frames: max_logit_diff={max_lg_diff:.3e} (<1e-4), max_val_diff={max_val_diff:.3e}")
    check(fp32_top1 == len(frames), f"PyTorch vs ORT FP32 Top-1: {fp32_top1}/{len(frames)} (100%)")
    check(int8_top1 / len(frames) >= 0.985, f"Live 60-frame INT8 vs FP32 Top-1: {int8_top1}/{len(frames)} ({int8_top1/len(frames)*100:.2f}%)")

    # 5. 500-frame INT8 benchmark target validation
    bench = json.loads((ML_DIR / "macro_int8_benchmark.json").read_text(encoding="utf-8"))
    bq = bench["quality"]
    check(bq["num_frames"] >= 500, f"INT8 benchmark evaluated >= 500 frames ({bq['num_frames']})")
    check(bq["top1_agreement"] >= 0.985, f"500-frame INT8 Top-1={bq['top1_agreement']*100:.2f}% >= 98.5%")
    check(bq["top2_agreement"] >= 0.998, f"500-frame INT8 Top-2={bq['top2_agreement']*100:.2f}% >= 99.8%")
    check("int8_1t" in bench["latency"] and "int8_4t" in bench["latency"], "1T & 4T CPU latency benchmarks present")

    # 6. Audit markdown required topic coverage
    audit_txt = (ML_DIR / "obs_version_audit.md").read_text(encoding="utf-8")
    for token in ("v19", "v20", "v23", "v27", "v28", "v0.111.0", "v0.113.1", "v0.114.0", "ContentPrior", "SetDllImportResolver", "LRU"):
        check(token in audit_txt, f"obs_version_audit.md documents '{token}'")

    print(f"RESULT: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(run_tests())
