#!/usr/bin/env python3
"""
AiTeammate v1.3 (Route A - Stage 1): Same-seed A/B Weight Evaluation Runner.

Compares Arm A (baseline) vs Arm B (candidate) across identical seed sequences via:
  - AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH
  - AITEAMMATE_NNUE_WEIGHTS_PATH

Supports --dry-run for offline syntax & configuration verification without launching STS2.
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import re
import sys
import tempfile
import types
from typing import Dict, List, Optional, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import headless_climb_runner as hcr  # noqa: E402

_STATS_RE = re.compile(
    r"\[AiTeammate\]\[CombatCrossAttn\]\[Stats\]\s+"
    r"calls=(\d+)\s+changed=(\d+)\s+rate=([\d.]+)%\s+"
    r"last_ms=([\d.]+)\s+avg_ms=([\d.]+)"
)
_PERF_BEAM_RE = re.compile(r"\[AiTeammate\]\[PerfDiag\]\s+kind=BeamSearch\s+ms=([\d.]+)")


def parse_seeds(seeds_str: Optional[str], seed_base: int, runs: int) -> Tuple[List[int], bool]:
    """Return (seed_list, is_contiguous_range)."""
    if seeds_str:
        parts = [p.strip() for p in seeds_str.split(",") if p.strip()]
        if len(parts) == 1:
            base = int(parts[0])
            return [base + i for i in range(max(1, runs))], True
        if len(parts) > 1:
            return [int(p) for p in parts], False
    return [int(seed_base) + i for i in range(max(1, runs))], True


def parse_arm_metrics(summary_path: str) -> Dict[str, float]:
    records: List[dict] = []
    if os.path.isfile(summary_path):
        with open(summary_path, "r", encoding="utf-8", errors="replace") as fh:
            for line in fh:
                line = line.strip()
                if not line:
                    continue
                try:
                    records.append(json.loads(line))
                except Exception:
                    continue
    n = len(records)
    if n == 0:
        return {
            "runs": 0,
            "wins": 0,
            "win_rate": 0.0,
            "stalls": 0,
            "act2_rate": 0.0,
            "avg_floor": 0.0,
            "avg_hp_loss": 0.0,
        }
    wins = sum(1 for r in records if r.get("result") == hcr.WIN)
    stalls = sum(1 for r in records if r.get("result") == hcr.STALL)
    act2_cnt = sum(1 for r in records if int(r.get("act", 0) or 0) >= 1)
    avg_floor = sum(int(r.get("floor", 0) or 0) for r in records) / float(n)
    avg_hp_loss = sum(float(r.get("avg_hp_loss", 0.0) or 0.0) for r in records) / float(n)
    return {
        "runs": n,
        "wins": wins,
        "win_rate": 100.0 * wins / float(n),
        "stalls": stalls,
        "act2_rate": 100.0 * act2_cnt / float(n),
        "avg_floor": avg_floor,
        "avg_hp_loss": avg_hp_loss,
    }


def extract_log_diagnostics(log_paths: List[str]) -> Dict[str, float]:
    total_calls = 0
    total_changed = 0
    weighted_ca_ms_sum = 0.0
    beam_ms_sum = 0.0
    beam_ms_cnt = 0

    for lp in log_paths:
        if not lp or not os.path.isfile(lp):
            continue
        last_stats = None
        try:
            with open(lp, "r", encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    m = _STATS_RE.search(line)
                    if m:
                        last_stats = m
                    mb = _PERF_BEAM_RE.search(line)
                    if mb:
                        beam_ms_sum += float(mb.group(1))
                        beam_ms_cnt += 1
        except OSError:
            continue
        if last_stats:
            c = int(last_stats.group(1))
            ch = int(last_stats.group(2))
            avg_ms = float(last_stats.group(5))
            total_calls += c
            total_changed += ch
            weighted_ca_ms_sum += c * avg_ms

    flip_rate = (100.0 * total_changed / total_calls) if total_calls > 0 else 0.0
    ca_avg_ms = (weighted_ca_ms_sum / total_calls) if total_calls > 0 else 0.0
    beam_avg_ms = (beam_ms_sum / beam_ms_cnt) if beam_ms_cnt > 0 else ca_avg_ms
    return {
        "calls": total_calls,
        "changed": total_changed,
        "flip_rate": flip_rate,
        "ca_avg_ms": ca_avg_ms,
        "decision_avg_ms": beam_avg_ms,
        "decision_samples": beam_ms_cnt,
    }


def build_arm_env(ca_path: Optional[str], nnue_path: Optional[str]) -> Dict[str, Optional[str]]:
    return {
        "AITEAMMATE_HIGH_PERF_AI": "1",
        "AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH": os.path.abspath(ca_path) if ca_path else None,
        "AITEAMMATE_NNUE_WEIGHTS_PATH": os.path.abspath(nnue_path) if nnue_path else None,
    }


def apply_env_overrides(overrides: Dict[str, Optional[str]]) -> Dict[str, Optional[str]]:
    prev: Dict[str, Optional[str]] = {}
    for k, v in overrides.items():
        prev[k] = os.environ.get(k)
        if v is None:
            os.environ.pop(k, None)
        else:
            os.environ[k] = v
    return prev


def restore_env(prev: Dict[str, Optional[str]]) -> None:
    for k, v in prev.items():
        if v is None:
            os.environ.pop(k, None)
        else:
            os.environ[k] = v


def describe_arm_commands(
    arm_label: str,
    arm_env: Dict[str, Optional[str]],
    seeds: List[int],
    contiguous: bool,
    args: argparse.Namespace,
) -> List[str]:
    cmds: List[str] = []
    py_exe = sys.executable or "python"
    runner_path = os.path.join(SCRIPT_DIR, "headless_climb_runner.py")
    if contiguous:
        cmds.append(
            f'{py_exe} "{runner_path}" --runs {len(seeds)} --party-size {args.party_size} '
            f'--timescale {args.timescale} --seed-base {seeds[0]}'
        )
    else:
        for s in seeds:
            cmds.append(
                f'{py_exe} "{runner_path}" --runs 1 --party-size {args.party_size} '
                f'--timescale {args.timescale} --seed-base {s}'
            )
    print(f"\n[v1.3 A/B] {arm_label}")
    for k, v in arm_env.items():
        print(f"  ENV {k} = {v if v is not None else '<default>'}")
    print(f"  SEEDS ({len(seeds)}): {seeds}")
    for c in cmds:
        print(f"  CMD {c}")
    return cmds


def run_arm(
    arm_label: str,
    arm_env: Dict[str, Optional[str]],
    seeds: List[int],
    contiguous: bool,
    args: argparse.Namespace,
    arm_dir: str,
) -> Tuple[Dict[str, float], Dict[str, float]]:
    os.makedirs(arm_dir, exist_ok=True)
    summary_path = os.path.join(arm_dir, "headless_runs.jsonl")
    prev_env = apply_env_overrides(arm_env)
    try:
        batches = [(seeds[0], len(seeds))] if contiguous else [(s, 1) for s in seeds]
        for idx, (s_base, s_runs) in enumerate(batches):
            print(f"\n[v1.3 A/B] Executing {arm_label} batch={idx + 1}/{len(batches)} seed_base={s_base} runs={s_runs}")
            arm_args = types.SimpleNamespace(
                runs=s_runs,
                workers=1,
                timescale=args.timescale,
                p1=args.p1,
                p2=args.p2,
                party_size=args.party_size,
                stall_timeout=args.stall_timeout,
                max_wall_sec=args.max_wall_sec,
                max_floors=args.max_floors,
                summary_path=summary_path,
                sts2_root=args.sts2_root,
                auto_train=False,
                act2_curriculum=False,
                act1_boss_curriculum=False,
                act2_boss_curriculum=False,
                act3_curriculum=False,
                snapshot_dir=None,
                act1_boss_snapshot_dir=None,
                act2_boss_snapshot_dir=None,
                act3_snapshot_dir=None,
                seed_base=s_base,
                draft_mode="neural",
                macro_backend="alphadefect",
                fail_fast=True,
            )
            hcr.run_batch(arm_args)
    finally:
        restore_env(prev_env)

    metrics = parse_arm_metrics(summary_path)
    attempt_logs = sorted(glob.glob(os.path.join(arm_dir, "headless_batch_attempt*.log")))
    if not attempt_logs:
        appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
        glog = os.path.join(appdata, "SlayTheSpire2", "logs", "godot.log")
        if os.path.isfile(glog):
            attempt_logs = [glog]
    diag = extract_log_diagnostics(attempt_logs)
    return metrics, diag


def evaluate_release_gate(
    m_a: Dict[str, float],
    d_a: Dict[str, float],
    m_b: Dict[str, float],
    d_b: Dict[str, float],
) -> str:
    if m_a["runs"] == 0 or m_b["runs"] == 0:
        return "HOLD (dry-run or insufficient completed runs for gate decision)"
    win_up = m_b["win_rate"] > m_a["win_rate"] + 1e-6 or (
        abs(m_b["win_rate"] - m_a["win_rate"]) <= 1e-6 and m_b["act2_rate"] > m_a["act2_rate"]
    )
    dmg_down = m_b["avg_hp_loss"] <= m_a["avg_hp_loss"] + 0.5
    lat_ok = (d_a["decision_avg_ms"] <= 0.0) or (d_b["decision_avg_ms"] <= d_a["decision_avg_ms"] * 1.15 + 5.0)
    if m_b["stalls"] > m_a["stalls"]:
        return "REJECT (stalls increased)"
    if win_up and dmg_down and lat_ok:
        return "APPROVE (win/progression improved, HP loss non-regressing, latency within budget)"
    if not lat_ok:
        return "REJECT (decision latency regressed)"
    return "OBSERVE (mixed delta; collect more paired seeds)"


def print_ab_report(
    m_a: Dict[str, float],
    d_a: Dict[str, float],
    m_b: Dict[str, float],
    d_b: Dict[str, float],
) -> None:
    verdict = evaluate_release_gate(m_a, d_a, m_b, d_b)
    print("\n" + "=" * 84)
    print("A/B COMPARISON REPORT (AiTeammate v1.3 Route A)")
    print("-" * 84)
    print(f"{'Metric':<28} | {'Arm A (Baseline)':<24} | {'Arm B (Candidate)':<24}")
    print("-" * 84)
    print(f"{'Completed Runs':<28} | {int(m_a['runs']):<24} | {int(m_b['runs']):<24}")
    print(f"{'Win Rate':<28} | {m_a['win_rate']:<23.1f}% | {m_b['win_rate']:<23.1f}%")
    print(f"{'Act 2 Reach Rate':<28} | {m_a['act2_rate']:<23.1f}% | {m_b['act2_rate']:<23.1f}%")
    print(f"{'Avg Floor Reached':<28} | {m_a['avg_floor']:<24.2f} | {m_b['avg_floor']:<24.2f}")
    print(f"{'Avg HP Loss / Battle':<28} | {m_a['avg_hp_loss']:<24.2f} | {m_b['avg_hp_loss']:<24.2f}")
    print(f"{'Reranker Flip Rate':<28} | {d_a['flip_rate']:<23.2f}% | {d_b['flip_rate']:<23.2f}%")
    print(f"{'Avg Decision Latency (ms)':<28} | {d_a['decision_avg_ms']:<24.2f} | {d_b['decision_avg_ms']:<24.2f}")
    print(f"{'Stalls':<28} | {int(m_a['stalls']):<24} | {int(m_b['stalls']):<24}")
    print("-" * 84)
    print(f"Release Verdict: {verdict}")
    print("=" * 84)


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="AiTeammate v1.3 same-seed A/B evaluation for NNUE & CrossAttn weights.")
    ap.add_argument("--seeds", default=None, help="comma-separated seeds (e.g. 101,102) or single starting seed")
    ap.add_argument("--seed-base", type=int, default=1000, help="default starting seed when --seeds is omitted (default 1000)")
    ap.add_argument("--runs", type=int, default=10, help="runs per arm when using a starting seed (default 10)")
    ap.add_argument("--party-size", type=int, choices=[2, 3, 4], default=2, help="local squad size: 2, 3, or 4 (default 2)")
    ap.add_argument("--baseline-ca", default=None, help="Arm A CrossAttn weights JSON path (optional)")
    ap.add_argument("--cand-ca", default=None, help="Arm B CrossAttn weights JSON path (optional)")
    ap.add_argument("--baseline-nnue", default=None, help="Arm A NNUE weights JSON path (optional)")
    ap.add_argument("--cand-nnue", default=None, help="Arm B NNUE weights JSON path (optional)")
    ap.add_argument("--p1", default="RANDOM", help="P1 character id or RANDOM")
    ap.add_argument("--p2", default="RANDOM", help="P2 character id or RANDOM")
    ap.add_argument("--timescale", type=float, default=10.0, help="Engine.TimeScale (default 10)")
    ap.add_argument("--max-floors", type=int, default=0, help="optional floor cap")
    ap.add_argument("--stall-timeout", type=float, default=90.0)
    ap.add_argument("--max-wall-sec", type=float, default=None)
    ap.add_argument("--sts2-root", default=None)
    ap.add_argument("--dry-run", action="store_true", help="print dual-arm commands and env vars without launching the game")
    args = ap.parse_args(argv)

    seeds, contiguous = parse_seeds(args.seeds, args.seed_base, args.runs)
    env_a = build_arm_env(args.baseline_ca, args.baseline_nnue)
    env_b = build_arm_env(args.cand_ca, args.cand_nnue)

    if args.dry_run:
        print("=== AiTeammate v1.3 Same-Seed A/B Dry-Run ===")
        describe_arm_commands("Arm A (Baseline)", env_a, seeds, contiguous, args)
        describe_arm_commands("Arm B (Candidate)", env_b, seeds, contiguous, args)
        zero_m = parse_arm_metrics("")
        zero_d = extract_log_diagnostics([])
        print_ab_report(zero_m, zero_d, zero_m, zero_d)
        return 0

    with tempfile.TemporaryDirectory(prefix="ab_weights_v13_") as tmp:
        m_a, d_a = run_arm("Arm A (Baseline)", env_a, seeds, contiguous, args, os.path.join(tmp, "arm_a"))
        m_b, d_b = run_arm("Arm B (Candidate)", env_b, seeds, contiguous, args, os.path.join(tmp, "arm_b"))
        print_ab_report(m_a, d_a, m_b, d_b)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
