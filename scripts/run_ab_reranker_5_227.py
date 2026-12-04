#!/usr/bin/env python3
"""
Directive #5.227 Task 3: One-click A/B Evaluation for Combat Cross-Attention Reranker v2.

Runs two headless batches back-to-back:
  - Arm A: AITEAMMATE_HIGH_PERF_AI=0 (Pure NNUE baseline)
  - Arm B: AITEAMMATE_HIGH_PERF_AI=1 (NNUE + CombatCrossAttnReranker5_226 v2)

Aggregates completed runs, stalls, Act 2 reach rate (act >= 1 in 0-based JSONL),
average floor reached, average HP loss per battle, and Arm B reranker stats
(calls, changed, rate%, avg_ms) from attempt logs + godot.log.
"""

import argparse
import glob
import os
import re
import sys
import tempfile
import types

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import headless_climb_runner as hcr  # noqa: E402

_STATS_RE = re.compile(
    r"\[AiTeammate\]\[CombatCrossAttn\]\[Stats\]\s+"
    r"calls=(\d+)\s+changed=(\d+)\s+rate=([\d.]+)%\s+"
    r"last_ms=([\d.]+)\s+avg_ms=([\d.]+)"
)


def parse_arm_metrics(summary_path: str):
    records = []
    if os.path.isfile(summary_path):
        with open(summary_path, "r", encoding="utf-8", errors="replace") as fh:
            for line in fh:
                line = line.strip()
                if not line:
                    continue
                try:
                    records.append(hcr.json.loads(line))
                except Exception:
                    continue
    n = len(records)
    if n == 0:
        return {
            "runs": 0, "stalls": 0, "act2_rate": 0.0, "avg_floor": 0.0, "avg_hp_loss": 0.0,
        }
    stalls = sum(1 for r in records if r.get("result") == hcr.STALL)
    # headless_runs.jsonl stores 0-based act index (0 = Act 1, >= 1 = Act 2+)
    act2_cnt = sum(1 for r in records if int(r.get("act", 0) or 0) >= 1)
    avg_floor = sum(int(r.get("floor", 0) or 0) for r in records) / float(n)
    avg_hp_loss = sum(float(r.get("avg_hp_loss", 0.0) or 0.0) for r in records) / float(n)
    return {
        "runs": n,
        "stalls": stalls,
        "act2_rate": 100.0 * act2_cnt / float(n),
        "avg_floor": avg_floor,
        "avg_hp_loss": avg_hp_loss,
    }


def extract_reranker_stats(log_paths):
    """Aggregate final CombatCrossAttn stats across process restarts in Arm B."""
    total_calls = 0
    total_changed = 0
    weighted_ms_sum = 0.0
    for lp in log_paths:
        if not lp or not os.path.isfile(lp):
            continue
        last_match = None
        try:
            with open(lp, "r", encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    m = _STATS_RE.search(line)
                    if m:
                        last_match = m
        except OSError:
            continue
        if last_match:
            c = int(last_match.group(1))
            ch = int(last_match.group(2))
            avg_ms = float(last_match.group(5))
            total_calls += c
            total_changed += ch
            weighted_ms_sum += c * avg_ms
    rate = (100.0 * total_changed / total_calls) if total_calls > 0 else 0.0
    avg_ms_all = (weighted_ms_sum / total_calls) if total_calls > 0 else 0.0
    return {
        "calls": total_calls,
        "changed": total_changed,
        "rate": rate,
        "avg_ms": avg_ms_all,
    }


def run_arm(name: str, high_perf: bool, args, arm_dir: str):
    summary_path = os.path.join(arm_dir, "headless_runs.jsonl")
    os.makedirs(arm_dir, exist_ok=True)
    prev_env = os.environ.get("AITEAMMATE_HIGH_PERF_AI")
    prev_alpha = os.environ.get("AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA")
    try:
        os.environ["AITEAMMATE_HIGH_PERF_AI"] = "1" if high_perf else "0"
        if args.alpha and args.alpha > 0:
            os.environ["AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA"] = str(args.alpha)
        print("\n" + "=" * 72)
        print(f"[AB #5.227] Running {name} (AITEAMMATE_HIGH_PERF_AI={os.environ['AITEAMMATE_HIGH_PERF_AI']})")
        print("=" * 72)
        arm_args = types.SimpleNamespace(
            runs=args.runs_per_arm,
            timescale=args.timescale,
            p1="RANDOM",
            p2="RANDOM",
            party_size=args.party_size,
            stall_timeout=args.stall_timeout,
            max_wall_sec=args.max_wall_sec,
            max_floors=args.max_floors,
            summary_path=summary_path,
            sts2_root=args.sts2_root,
            auto_train=False,
            act2_curriculum=False,
            snapshot_dir=None,
            fail_fast=True,
        )
        hcr.run_batch(arm_args)
    finally:
        if prev_env is None:
            os.environ.pop("AITEAMMATE_HIGH_PERF_AI", None)
        else:
            os.environ["AITEAMMATE_HIGH_PERF_AI"] = prev_env
        if prev_alpha is None:
            os.environ.pop("AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA", None)
        else:
            os.environ["AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA"] = prev_alpha

    metrics = parse_arm_metrics(summary_path)
    attempt_logs = sorted(glob.glob(os.path.join(arm_dir, "headless_batch_attempt*.log")))
    if not attempt_logs:
        appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
        glog = os.path.join(appdata, "SlayTheSpire2", "logs", "godot.log")
        if os.path.isfile(glog):
            attempt_logs = [glog]
    stats = extract_reranker_stats(attempt_logs) if high_perf else {"calls": 0, "changed": 0, "rate": 0.0, "avg_ms": 0.0}
    return metrics, stats


def print_ab_table(arm_a, arm_b, stats_b):
    print("\n" + "=" * 78)
    print("A/B COMPARISON SUMMARY (Directive #5.227)")
    print("-" * 78)
    print(f"{'Metric':<24} | {'Arm A (Pure NNUE)':<22} | {'Arm B (NNUE+CrossAttn v2)':<25}")
    print("-" * 78)
    print(f"{'Completed Runs':<24} | {arm_a['runs']:<22} | {arm_b['runs']:<25}")
    print(f"{'Stalls':<24} | {arm_a['stalls']:<22} | {arm_b['stalls']:<25}")
    print(f"{'Act 2 Reach Rate':<24} | {arm_a['act2_rate']:<21.1f}% | {arm_b['act2_rate']:<24.1f}%")
    print(f"{'Avg Floor Reached':<24} | {arm_a['avg_floor']:<22.2f} | {arm_b['avg_floor']:<25.2f}")
    print(f"{'Avg HP Loss / Battle':<24} | {arm_a['avg_hp_loss']:<22.2f} | {arm_b['avg_hp_loss']:<25.2f}")
    print("-" * 78)
    print(
        f"Arm B Reranker Stats: calls={stats_b['calls']}  changed={stats_b['changed']}  "
        f"rate={stats_b['rate']:.2f}%  avg_ms={stats_b['avg_ms']:.3f}ms"
    )
    print("=" * 78)


def main(argv=None):
    ap = argparse.ArgumentParser(description="Directive #5.227 A/B comparison for CombatCrossAttnReranker v2.")
    ap.add_argument("--runs-per-arm", type=int, default=20, help="runs per arm (default 20)")
    ap.add_argument("--party-size", type=int, choices=[2, 3, 4], default=4, help="party size (default 4)")
    ap.add_argument("--timescale", type=float, default=10.0, help="Engine.TimeScale (default 10)")
    ap.add_argument("--alpha", type=float, default=0.0, help="optional AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA override")
    ap.add_argument("--max-floors", type=int, default=0)
    ap.add_argument("--stall-timeout", type=float, default=90.0)
    ap.add_argument("--max-wall-sec", type=float, default=600.0)
    ap.add_argument("--sts2-root", default=None)
    args = ap.parse_args(argv)

    with tempfile.TemporaryDirectory(prefix="ab_reranker_5_227_") as tmp:
        arm_a, _ = run_arm("Arm A (Pure NNUE Baseline)", False, args, os.path.join(tmp, "arm_a"))
        arm_b, stats_b = run_arm("Arm B (NNUE + CombatCrossAttn v2)", True, args, os.path.join(tmp, "arm_b"))
        print_ab_table(arm_a, arm_b, stats_b)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
