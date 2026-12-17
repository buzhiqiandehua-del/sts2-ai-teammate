#!/usr/bin/env python3
"""
AiTeammate v1.3: High-SNR Paired A/B Weight Evaluation Gate Runner.

Compares Arm A (baseline) vs Arm B (candidate) across identical seed/snapshot pairs via:
  - AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH
  - AITEAMMATE_NNUE_WEIGHTS_PATH

Features:
  - Deterministic 2P/3P/4P lineup locking (--lineup-mode {seed_deterministic,fixed}, --lineup)
  - Battle-level same-snapshot paired evaluation (--act2-curriculum, --workers 4)
  - Paired differential stats (2x2 table, all & both_win HP-loss/turns deltas, 2000x Bootstrap 95% CI)
  - Automated release gate (--gate-mode {curriculum,climb}) returning PASS / FAIL with reasons
  - Windows anti-sleep guard & wall-clock contamination tagging

Supports --dry-run for offline syntax & configuration verification without launching STS2.
"""

from __future__ import annotations

import argparse
import ctypes
import glob
import json
import math
import os
import random
import re
import shutil
import statistics
import sys
import tempfile
import time
import types
from typing import Any, Dict, List, Optional, Sequence, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import headless_climb_runner as hcr  # noqa: E402

OFFICIAL_CHARACTERS: Tuple[str, ...] = (
    "IRONCLAD",
    "SILENT",
    "DEFECT",
    "NECROBINDER",
    "REGENT",
    "FOOL",
)

ES_CONTINUOUS = 0x80000000
ES_SYSTEM_REQUIRED = 0x00000001
DEFAULT_BOOTSTRAP_SAMPLES = 2000
DEFAULT_BOOTSTRAP_SEED = 20261215

_STATS_RE = re.compile(
    r"\[AiTeammate\]\[CombatCrossAttn\]\[Stats\]\s+"
    r"calls=(\d+)\s+changed=(\d+)\s+rate=([\d.]+)%\s+"
    r"last_ms=([\d.]+)\s+avg_ms=([\d.]+)"
)
_PAIRWISE_STATS_RE = re.compile(
    r"\[AiTeammate\]\[PairwiseReranker\]\[Summary\]\s+"
    r"pairwise_enabled=(\d+)\s+decisions=(\d+)\s+flips=(\d+)\s+"
    r"flip_rate=([\d.]+)%\s+guard_blocks=(\d+)\s+avg_ms=([\d.]+)"
)
_PERF_BEAM_RE = re.compile(r"\[AiTeammate\]\[PerfDiag\]\s+kind=BeamSearch\s+ms=([\d.]+)")


class AntiSleepGuard:
    """Prevent Windows idle sleep during live A/B batches and restore state in __exit__."""

    def __init__(self, enabled: bool = True):
        self.enabled = bool(enabled) and (sys.platform == "win32")
        self._armed = False

    def __enter__(self) -> "AntiSleepGuard":
        if self.enabled:
            try:
                ctypes.windll.kernel32.SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)
                self._armed = True
            except Exception:
                self._armed = False
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> None:
        if self._armed:
            try:
                ctypes.windll.kernel32.SetThreadExecutionState(ES_CONTINUOUS)
            except Exception:
                pass
            self._armed = False


def normalize_char_token(raw: Optional[str]) -> str:
    if not raw:
        return "RANDOM"
    s = str(raw).strip().upper()
    if s.startswith("CHARACTER."):
        s = s[len("CHARACTER."):]
    return s or "RANDOM"


def resolve_lineup(
    seed: int,
    party_size: int,
    lineup_mode: str = "seed_deterministic",
    explicit_lineup: Optional[str] = None,
    slot_pins: Optional[Sequence[Optional[str]]] = None,
) -> List[str]:
    """Deterministically resolve all 2P/3P/4P character slots for a given (seed, party_size)."""
    ps = int(party_size)
    if ps not in (2, 3, 4):
        raise ValueError(f"Unsupported party_size={ps}; expected 2, 3, or 4")

    if explicit_lineup is not None and str(explicit_lineup).strip():
        tokens = [normalize_char_token(t) for t in str(explicit_lineup).split(",") if t.strip()]
        if lineup_mode == "fixed" and len(tokens) != ps:
            raise ValueError(f"--lineup in fixed mode requires exactly {ps} characters, got {len(tokens)}: {tokens}")
        if len(tokens) > ps:
            raise ValueError(f"--lineup has {len(tokens)} entries > party_size={ps}: {tokens}")
        while len(tokens) < ps:
            tokens.append("RANDOM")
    else:
        pins = list(slot_pins) if slot_pins else []
        tokens = [normalize_char_token(pins[i] if i < len(pins) else "RANDOM") for i in range(ps)]

    if lineup_mode == "fixed":
        if any(t == "RANDOM" for t in tokens):
            raise ValueError(f"--lineup-mode fixed does not allow RANDOM slots: {tokens}")
        return tokens

    # seed_deterministic: keep pinned non-RANDOM slots, draw remaining without replacement
    used = {t for t in tokens if t != "RANDOM"}
    pool = [c for c in OFFICIAL_CHARACTERS if c not in used]
    det_seed = (((int(seed) & 0xFFFFFFFF) * 1000003) ^ (ps * 2654435761)) & 0xFFFFFFFFFFFFFFFF
    rng = random.Random(det_seed)
    rng.shuffle(pool)
    pool_idx = 0
    resolved: List[str] = []
    for t in tokens:
        if t != "RANDOM":
            resolved.append(t)
        elif pool_idx < len(pool):
            resolved.append(pool[pool_idx])
            pool_idx += 1
        else:
            resolved.append(OFFICIAL_CHARACTERS[len(resolved) % len(OFFICIAL_CHARACTERS)])
    return resolved


def extract_snapshot_lineup(snap_dir: str, party_size: Optional[int] = None) -> Optional[List[str]]:
    """Read players[*].character_id from an Act 2 snapshot save if present."""
    if not snap_dir:
        return None
    mp = os.path.join(snap_dir, "current_run_mp.save")
    if not os.path.isfile(mp):
        return None
    try:
        with open(mp, "r", encoding="utf-8", errors="replace") as fh:
            data = json.load(fh)
        players = data.get("players")
        if not isinstance(players, list) or not players:
            return None
        chars = [normalize_char_token(p.get("character_id")) for p in players if isinstance(p, dict)]
        if party_size and len(chars) > int(party_size):
            chars = chars[: int(party_size)]
        return chars if chars else None
    except Exception:
        return None


def parse_seeds(seeds_str: Optional[str], seed_base: int, runs: int) -> Tuple[List[int], bool]:
    """Return (seed_list, is_contiguous_range)."""
    if seeds_str:
        parts = [p.strip() for p in seeds_str.split(",") if p.strip()]
        if len(parts) == 1:
            base = int(parts[0])
            return [base + i for i in range(max(1, runs))], True
        if len(parts) > 1:
            parsed = [int(p) for p in parts]
            is_contig = all(parsed[i] == parsed[0] + i for i in range(len(parsed)))
            return parsed, is_contig
    return [int(seed_base) + i for i in range(max(1, runs))], True


def resolve_max_wall_sec(
    party_size: int,
    runs: int = 1,
    workers: int = 1,
    explicit_max_wall_sec: Optional[float] = None,
) -> float:
    """Resolve a non-None per-run/batch wall-clock limit compatible with headless_climb_runner.py."""
    if explicit_max_wall_sec is not None:
        return float(explicit_max_wall_sec)
    clamped_w = max(1, hcr.clamp_workers(workers) if hasattr(hcr, "clamp_workers") else int(workers))
    per_worker_runs = math.ceil(max(1, int(runs)) / float(clamped_w))
    if int(party_size) == 4:
        return float(max(1200.0, per_worker_runs * 600.0))
    return float(max(900.0, per_worker_runs * 420.0))


def select_curriculum_snapshots(
    snapshot_dir: Optional[str],
    party_size: int,
    limit: int = 40,
    order: str = "sorted",
    seed_base: int = 1000,
) -> Tuple[str, List[str]]:
    """Discover and deterministically order Act 2 snapshots for paired A/B evaluation."""
    resolved_dir = hcr.resolve_snapshot_dir(snapshot_dir)
    snaps = hcr.list_act2_snapshots(resolved_dir, party_size=party_size)
    if order == "seeded_shuffle":
        snaps = list(snaps)
        rng = random.Random(int(seed_base))
        rng.shuffle(snaps)
    if limit is not None and int(limit) > 0:
        snaps = snaps[: int(limit)]
    return resolved_dir, snaps


def build_paired_tasks(
    args: argparse.Namespace,
    seeds: List[int],
    snapshots: Optional[List[str]] = None,
) -> List[Dict[str, Any]]:
    """Build the identical ordered task list executed by both Arm A and Arm B."""
    slot_pins = (
        getattr(args, "p1", "RANDOM"),
        getattr(args, "p2", "RANDOM"),
        getattr(args, "p3", "RANDOM"),
        getattr(args, "p4", "RANDOM"),
    )
    lineup_mode = getattr(args, "lineup_mode", "seed_deterministic")
    explicit_lineup = getattr(args, "lineup", None)
    party_size = int(getattr(args, "party_size", 2))
    tasks: List[Dict[str, Any]] = []

    if getattr(args, "act2_curriculum", False):
        snap_list = list(snapshots or [])
        for idx, snap_path in enumerate(snap_list):
            pair_seed = int(seeds[idx]) if idx < len(seeds) else int(args.seed_base) + idx
            snap_lineup = extract_snapshot_lineup(snap_path, party_size=party_size)
            lineup = snap_lineup or resolve_lineup(
                pair_seed, party_size, lineup_mode=lineup_mode, explicit_lineup=explicit_lineup, slot_pins=slot_pins
            )
            tasks.append({
                "pair_idx": idx,
                "snapshot_dir": snap_path,
                "snapshot_id": os.path.basename(snap_path.rstrip("/\\")),
                "seed": pair_seed,
                "lineup": lineup,
            })
        return tasks

    for idx, s in enumerate(seeds):
        lineup = resolve_lineup(
            int(s), party_size, lineup_mode=lineup_mode, explicit_lineup=explicit_lineup, slot_pins=slot_pins
        )
        tasks.append({
            "pair_idx": idx,
            "snapshot_dir": None,
            "snapshot_id": None,
            "seed": int(s),
            "lineup": lineup,
        })
    return tasks


def _read_jsonl_records(path: str) -> List[dict]:
    records: List[dict] = []
    if not path or not os.path.isfile(path):
        return records
    with open(path, "r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            try:
                records.append(json.loads(line))
            except Exception:
                continue
    return records


def _record_lineup(rec: dict, fallback_lineup: Optional[List[str]] = None) -> List[str]:
    if isinstance(rec.get("lineup"), list) and rec["lineup"]:
        return [normalize_char_token(x) for x in rec["lineup"]]
    out: List[str] = []
    for k in ("p1_char", "p2_char", "p3_char", "p4_char"):
        v = rec.get(k)
        if v and str(v) != "?":
            out.append(normalize_char_token(v))
    if out:
        return out
    return list(fallback_lineup or [])


def _annotate_contamination(rec: dict, max_wall_sec: Optional[float]) -> dict:
    r = dict(rec)
    reasons: List[str] = []
    if r.get("contaminated"):
        reasons.append(str(r.get("contamination_reason") or "flagged"))
    wall_sec = r.get("wall_sec")
    dur_sec = float(r.get("duration_sec", 0.0) or 0.0)
    if r.get("reason") == "launcher_wall_clock":
        reasons.append("launcher_wall_clock")
    elif max_wall_sec is not None and wall_sec is not None and float(wall_sec) >= float(max_wall_sec):
        reasons.append("wall_sec_exceeded")
    elif wall_sec is not None and dur_sec > 0.0 and float(wall_sec) > max(dur_sec * 3.0 + 180.0, 300.0):
        reasons.append("wall_clock_anomaly")
    if reasons:
        r["contaminated"] = True
        r["contamination_reason"] = ",".join(dict.fromkeys(reasons))
    else:
        r["contaminated"] = False
    r["lineup"] = _record_lineup(r)
    return r


def collect_arm_records(
    summary_path: str,
    arm_dir: Optional[str] = None,
    tasks: Optional[List[Dict[str, Any]]] = None,
    max_wall_sec: Optional[float] = None,
) -> List[dict]:
    """Load summary records from headless_runs.jsonl and any remaining worker headless_runs*.jsonl files."""
    records = _read_jsonl_records(summary_path)
    if arm_dir and os.path.isdir(arm_dir):
        seen = {
            (r.get("ts"), r.get("worker_id"), r.get("seed"), r.get("run_idx"), r.get("floor"), r.get("result"))
            for r in records
        }
        summary_abs = os.path.abspath(summary_path) if summary_path else ""
        for extra_path in sorted(glob.glob(os.path.join(arm_dir, "headless_runs*.jsonl"))):
            if os.path.abspath(extra_path) == summary_abs:
                continue
            for rec in _read_jsonl_records(extra_path):
                key = (rec.get("ts"), rec.get("worker_id"), rec.get("seed"), rec.get("run_idx"), rec.get("floor"), rec.get("result"))
                if key not in seen:
                    seen.add(key)
                    records.append(rec)

    task_by_idx = {t["pair_idx"]: t for t in (tasks or []) if "pair_idx" in t}
    task_by_snap = {t["snapshot_id"]: t for t in (tasks or []) if t.get("snapshot_id")}
    task_by_seed = {int(t["seed"]): t for t in (tasks or []) if t.get("seed") is not None}

    enriched: List[dict] = []
    for i, rec in enumerate(records):
        r = _annotate_contamination(rec, max_wall_sec=max_wall_sec)
        matched = None
        if "pair_idx" in r and r["pair_idx"] in task_by_idx:
            matched = task_by_idx[r["pair_idx"]]
        elif r.get("snapshot_id") and r["snapshot_id"] in task_by_snap:
            matched = task_by_snap[r["snapshot_id"]]
        elif r.get("seed") is not None and int(r["seed"]) in task_by_seed:
            matched = task_by_seed[int(r["seed"])]
        elif tasks and i < len(tasks):
            matched = tasks[i]
        if matched:
            r.setdefault("pair_idx", matched["pair_idx"])
            if matched.get("snapshot_id") and not r.get("snapshot_id"):
                r["snapshot_id"] = matched["snapshot_id"]
            if matched.get("seed") is not None and r.get("seed") is None:
                r["seed"] = int(matched["seed"])
            if not r.get("lineup") or all(x == "?" for x in r["lineup"]):
                r["lineup"] = list(matched.get("lineup") or [])
        enriched.append(r)
    return enriched


def parse_arm_metrics(
    summary_path: str,
    arm_dir: Optional[str] = None,
    tasks: Optional[List[Dict[str, Any]]] = None,
    max_wall_sec: Optional[float] = None,
) -> Dict[str, Any]:
    records = collect_arm_records(summary_path, arm_dir=arm_dir, tasks=tasks, max_wall_sec=max_wall_sec)
    n = len(records)
    if n == 0:
        return {
            "runs": 0,
            "wins": 0,
            "win_rate": 0.0,
            "stalls": 0,
            "contaminated": 0,
            "act2_rate": 0.0,
            "avg_floor": 0.0,
            "avg_hp_loss": 0.0,
            "avg_turns": 0.0,
            "records": [],
        }
    wins = sum(1 for r in records if r.get("result") == hcr.WIN)
    stalls = sum(1 for r in records if r.get("result") == hcr.STALL)
    contam = sum(1 for r in records if r.get("contaminated"))
    act2_cnt = sum(1 for r in records if int(r.get("act", 0) or 0) >= 1)
    avg_floor = sum(int(r.get("floor", 0) or 0) for r in records) / float(n)
    avg_hp_loss = sum(float(r.get("avg_hp_loss", 0.0) or 0.0) for r in records) / float(n)
    turn_vals = [int(r.get("turns", 0) or 0) for r in records if int(r.get("turns", 0) or 0) > 0]
    avg_turns = (sum(turn_vals) / float(len(turn_vals))) if turn_vals else 0.0
    return {
        "runs": n,
        "wins": wins,
        "win_rate": 100.0 * wins / float(n),
        "stalls": stalls,
        "contaminated": contam,
        "act2_rate": 100.0 * act2_cnt / float(n),
        "avg_floor": avg_floor,
        "avg_hp_loss": avg_hp_loss,
        "avg_turns": avg_turns,
        "records": records,
    }


def extract_log_diagnostics(log_paths: List[str]) -> Dict[str, float]:
    total_calls = 0
    total_changed = 0
    weighted_ca_ms_sum = 0.0
    pw_decisions = 0
    pw_flips = 0
    pw_guard_blocks = 0
    weighted_pw_ms_sum = 0.0
    beam_ms_sum = 0.0
    beam_ms_cnt = 0

    for lp in log_paths:
        if not lp or not os.path.isfile(lp):
            continue
        last_stats = None
        last_pw_stats = None
        try:
            with open(lp, "r", encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    m = _STATS_RE.search(line)
                    if m:
                        last_stats = m
                    mp = _PAIRWISE_STATS_RE.search(line)
                    if mp:
                        last_pw_stats = mp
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
        if last_pw_stats:
            dec = int(last_pw_stats.group(2))
            flp = int(last_pw_stats.group(3))
            gb = int(last_pw_stats.group(5))
            p_avg_ms = float(last_pw_stats.group(6))
            pw_decisions += dec
            pw_flips += flp
            pw_guard_blocks += gb
            weighted_pw_ms_sum += dec * p_avg_ms

    if pw_decisions > 0:
        eff_calls = pw_decisions
        eff_changed = pw_flips
        eff_avg_ms = weighted_pw_ms_sum / pw_decisions
    else:
        eff_calls = total_calls
        eff_changed = total_changed
        eff_avg_ms = (weighted_ca_ms_sum / total_calls) if total_calls > 0 else 0.0

    flip_rate = (100.0 * eff_changed / eff_calls) if eff_calls > 0 else 0.0
    beam_avg_ms = (beam_ms_sum / beam_ms_cnt) if beam_ms_cnt > 0 else eff_avg_ms
    return {
        "calls": eff_calls,
        "changed": eff_changed,
        "flip_rate": flip_rate,
        "ca_avg_ms": eff_avg_ms,
        "decision_avg_ms": beam_avg_ms,
        "decision_samples": beam_ms_cnt,
        "pairwise_decisions": pw_decisions,
        "pairwise_flips": pw_flips,
        "pairwise_guard_blocks": pw_guard_blocks,
    }


def _pair_key(rec: dict, fallback_idx: int) -> Tuple[int, Any]:
    if rec.get("pair_idx") is not None:
        return (0, int(rec["pair_idx"]))
    if rec.get("snapshot_id"):
        return (1, (str(rec["snapshot_id"]), rec.get("seed")))
    if rec.get("seed") is not None:
        return (2, int(rec["seed"]))
    return (3, fallback_idx)


def align_paired_records(records_a: List[dict], records_b: List[dict]) -> List[Tuple[dict, dict]]:
    """Align Arm A and Arm B records by pair_idx / snapshot_id / seed."""
    map_a = {_pair_key(r, i): r for i, r in enumerate(records_a)}
    map_b = {_pair_key(r, i): r for i, r in enumerate(records_b)}
    common_keys = sorted(set(map_a.keys()) & set(map_b.keys()))
    return [(map_a[k], map_b[k]) for k in common_keys]


def _percentile_sorted(sorted_vals: List[float], q: float) -> float:
    if not sorted_vals:
        return 0.0
    if len(sorted_vals) == 1:
        return float(sorted_vals[0])
    pos = q * (len(sorted_vals) - 1)
    lo = int(math.floor(pos))
    hi = min(len(sorted_vals) - 1, lo + 1)
    frac = pos - lo
    return float(sorted_vals[lo] * (1.0 - frac) + sorted_vals[hi] * frac)


def bootstrap_ci_mean(
    values: Sequence[float],
    n_boot: int = DEFAULT_BOOTSTRAP_SAMPLES,
    seed: int = DEFAULT_BOOTSTRAP_SEED,
) -> Tuple[float, float]:
    """Fixed-seed percentile bootstrap 95% CI for the sample mean."""
    vals = [float(v) for v in values]
    n = len(vals)
    if n == 0:
        return 0.0, 0.0
    if n == 1:
        return vals[0], vals[0]
    rng = random.Random(int(seed))
    boot_means: List[float] = []
    for _ in range(max(1, int(n_boot))):
        s = 0.0
        for _j in range(n):
            s += vals[rng.randrange(n)]
        boot_means.append(s / float(n))
    boot_means.sort()
    return _percentile_sorted(boot_means, 0.025), _percentile_sorted(boot_means, 0.975)


def _summarize_delta_series(
    deltas: Sequence[float],
    n_boot: int = DEFAULT_BOOTSTRAP_SAMPLES,
    boot_seed: int = DEFAULT_BOOTSTRAP_SEED,
) -> Dict[str, Any]:
    vals = [float(x) for x in deltas]
    if not vals:
        return {"count": 0, "mean": 0.0, "median": 0.0, "ci95_low": 0.0, "ci95_high": 0.0}
    ci_lo, ci_hi = bootstrap_ci_mean(vals, n_boot=n_boot, seed=boot_seed)
    return {
        "count": len(vals),
        "mean": sum(vals) / float(len(vals)),
        "median": float(statistics.median(vals)),
        "ci95_low": ci_lo,
        "ci95_high": ci_hi,
    }


def compute_paired_stats(
    records_a: List[dict],
    records_b: List[dict],
    d_a: Optional[Dict[str, float]] = None,
    d_b: Optional[Dict[str, float]] = None,
    n_boot: int = DEFAULT_BOOTSTRAP_SAMPLES,
    boot_seed: int = DEFAULT_BOOTSTRAP_SEED,
) -> Dict[str, Any]:
    """Compute B - A paired differential statistics across aligned snapshot/seed pairs."""
    pairs = align_paired_records(records_a, records_b)
    contaminated_pairs = []
    clean_pairs: List[Tuple[dict, dict]] = []
    for idx, (ra, rb) in enumerate(pairs):
        if ra.get("contaminated") or rb.get("contaminated"):
            contaminated_pairs.append({
                "pair_idx": ra.get("pair_idx", idx),
                "snapshot_id": ra.get("snapshot_id") or rb.get("snapshot_id"),
                "seed": ra.get("seed") if ra.get("seed") is not None else rb.get("seed"),
                "a_reason": ra.get("contamination_reason"),
                "b_reason": rb.get("contamination_reason"),
            })
        else:
            clean_pairs.append((ra, rb))

    eval_pairs = clean_pairs if clean_pairs else pairs
    both_win = 0
    b_only_win = 0
    a_only_win = 0
    both_lose = 0
    hp_deltas_all: List[float] = []
    hp_deltas_both_win: List[float] = []
    turns_deltas_all: List[float] = []
    turns_deltas_both_win: List[float] = []

    for ra, rb in eval_pairs:
        a_win = ra.get("result") == hcr.WIN
        b_win = rb.get("result") == hcr.WIN
        if a_win and b_win:
            both_win += 1
        elif b_win and not a_win:
            b_only_win += 1
        elif a_win and not b_win:
            a_only_win += 1
        else:
            both_lose += 1

        hp_d = float(rb.get("avg_hp_loss", 0.0) or 0.0) - float(ra.get("avg_hp_loss", 0.0) or 0.0)
        hp_deltas_all.append(hp_d)
        if a_win and b_win:
            hp_deltas_both_win.append(hp_d)

        ta = int(ra.get("turns", 0) or 0)
        tb = int(rb.get("turns", 0) or 0)
        if ta > 0 and tb > 0:
            td = float(tb - ta)
            turns_deltas_all.append(td)
            if a_win and b_win:
                turns_deltas_both_win.append(td)

    n_eval = len(eval_pairs)
    win_rate_a = (100.0 * (both_win + a_only_win) / float(n_eval)) if n_eval > 0 else 0.0
    win_rate_b = (100.0 * (both_win + b_only_win) / float(n_eval)) if n_eval > 0 else 0.0
    da = d_a or {"flip_rate": 0.0, "decision_avg_ms": 0.0}
    db = d_b or {"flip_rate": 0.0, "decision_avg_ms": 0.0}
    stalls_a = sum(1 for r in records_a if r.get("result") == hcr.STALL)
    stalls_b = sum(1 for r in records_b if r.get("result") == hcr.STALL)

    return {
        "n_paired_total": len(pairs),
        "n_paired_clean": len(clean_pairs),
        "n_paired_eval": n_eval,
        "contaminated_pairs": contaminated_pairs,
        "contingency": {
            "both_win": both_win,
            "B_only_win": b_only_win,
            "A_only_win": a_only_win,
            "both_lose": both_lose,
        },
        "win_rate_a": win_rate_a,
        "win_rate_b": win_rate_b,
        "win_rate_delta": win_rate_b - win_rate_a,
        "paired_hp_loss_delta": {
            "all": _summarize_delta_series(hp_deltas_all, n_boot=n_boot, boot_seed=boot_seed),
            "both_win": _summarize_delta_series(hp_deltas_both_win, n_boot=n_boot, boot_seed=boot_seed + 1),
        },
        "paired_turns_delta": {
            "all": _summarize_delta_series(turns_deltas_all, n_boot=n_boot, boot_seed=boot_seed + 2),
            "both_win": _summarize_delta_series(turns_deltas_both_win, n_boot=n_boot, boot_seed=boot_seed + 3),
        },
        "decision_flip_rate_a": float(da.get("flip_rate", 0.0) or 0.0),
        "decision_flip_rate_b": float(db.get("flip_rate", 0.0) or 0.0),
        "decision_flip_rate_delta": float(db.get("flip_rate", 0.0) or 0.0) - float(da.get("flip_rate", 0.0) or 0.0),
        "avg_latency_ms_a": float(da.get("decision_avg_ms", 0.0) or 0.0),
        "avg_latency_ms_b": float(db.get("decision_avg_ms", 0.0) or 0.0),
        "avg_latency_ms_delta": float(db.get("decision_avg_ms", 0.0) or 0.0) - float(da.get("decision_avg_ms", 0.0) or 0.0),
        "stalls_a": stalls_a,
        "stalls_b": stalls_b,
        "stalls_delta": stalls_b - stalls_a,
    }


def _format_mult_env(mult: float) -> Optional[str]:
    v = float(mult)
    if abs(v - 1.0) <= 1e-12:
        return None
    s = f"{v:.6f}".rstrip("0").rstrip(".")
    return s if s else "0"


def _format_optional_float_env(val: Optional[float]) -> Optional[str]:
    if val is None:
        return None
    v = float(val)
    s = f"{v:.6f}".rstrip("0").rstrip(".")
    return s if s else "0"


def build_arm_env(
    ca_path: Optional[str],
    nnue_path: Optional[str],
    ca_alpha_mult: float = 1.0,
    nnue_mult: float = 1.0,
    pairwise_path: Optional[str] = None,
    pairwise_alpha: Optional[float] = None,
) -> Dict[str, Optional[str]]:
    return {
        "AITEAMMATE_HIGH_PERF_AI": "1",
        "AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH": os.path.abspath(ca_path) if ca_path else None,
        "AITEAMMATE_NNUE_WEIGHTS_PATH": os.path.abspath(nnue_path) if nnue_path else None,
        "AITEAMMATE_CA_ALPHA_MULT": _format_mult_env(ca_alpha_mult),
        "AITEAMMATE_NNUE_RESIDUAL_MULT": _format_mult_env(nnue_mult),
        "AITEAMMATE_PAIRWISE_WEIGHTS_PATH": os.path.abspath(pairwise_path) if pairwise_path else None,
        "AITEAMMATE_PAIRWISE_ALPHA": _format_optional_float_env(pairwise_alpha) if pairwise_path else None,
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


def _all_tasks_share_lineup(tasks: List[Dict[str, Any]]) -> bool:
    if not tasks:
        return True
    first = tuple(tasks[0].get("lineup") or ())
    return all(tuple(t.get("lineup") or ()) == first for t in tasks)


def describe_arm_commands(
    arm_label: str,
    arm_env: Dict[str, Optional[str]],
    seeds: List[int],
    contiguous: bool,
    args: argparse.Namespace,
    tasks: Optional[List[Dict[str, Any]]] = None,
) -> List[str]:
    cmds: List[str] = []
    py_exe = sys.executable or "python"
    runner_path = os.path.join(SCRIPT_DIR, "headless_climb_runner.py")
    requested_workers = hcr.clamp_workers(getattr(args, "workers", 4))
    task_list = tasks if tasks is not None else build_paired_tasks(args, seeds)
    use_task_pool = bool(getattr(args, "act2_curriculum", False)) or not _all_tasks_share_lineup(task_list) or not contiguous
    effective_workers = requested_workers if (contiguous or use_task_pool) else 1
    max_wall_sec = resolve_max_wall_sec(
        args.party_size,
        len(task_list) if (contiguous and not use_task_pool) else 1,
        effective_workers,
        getattr(args, "max_wall_sec", None),
    )
    max_battles = int(getattr(args, "max_battles", 0) or 0)
    battle_flag = f" --max-battles {max_battles}" if max_battles > 0 else ""

    if getattr(args, "act2_curriculum", False):
        snap_dir = hcr.resolve_snapshot_dir(getattr(args, "snapshot_dir", None))
        for t in task_list:
            lu = t["lineup"]
            p_flags = " ".join(f"--p{i + 1} {lu[i]}" for i in range(len(lu)))
            snap_arg = f' --snapshot-dir "{snap_dir}"' if snap_dir else ""
            cmds.append(
                f'{py_exe} "{runner_path}" --runs 1 --workers {effective_workers} '
                f'--party-size {args.party_size} --timescale {args.timescale} '
                f'--max-wall-sec {max_wall_sec:.1f} --seed-base {t["seed"]} {p_flags} '
                f'--act2-curriculum{snap_arg}{battle_flag}  # snap={t["snapshot_id"]}'
            )
    elif use_task_pool:
        for t in task_list:
            lu = t["lineup"]
            p_flags = " ".join(f"--p{i + 1} {lu[i]}" for i in range(len(lu)))
            cmds.append(
                f'{py_exe} "{runner_path}" --runs 1 --workers {effective_workers} '
                f'--party-size {args.party_size} --timescale {args.timescale} '
                f'--max-wall-sec {max_wall_sec:.1f} --seed-base {t["seed"]} {p_flags}{battle_flag}'
            )
    else:
        lu = task_list[0]["lineup"] if task_list else resolve_lineup(seeds[0], args.party_size)
        p_flags = " ".join(f"--p{i + 1} {lu[i]}" for i in range(len(lu)))
        cmds.append(
            f'{py_exe} "{runner_path}" --runs {len(seeds)} --workers {effective_workers} '
            f'--party-size {args.party_size} --timescale {args.timescale} '
            f'--max-wall-sec {max_wall_sec:.1f} --seed-base {seeds[0]} {p_flags}{battle_flag}'
        )

    print(f"\n[v1.3 A/B] {arm_label}")
    for k, v in arm_env.items():
        print(f"  ENV {k} = {v if v is not None else '<default>'}")
    print(
        f"  CONFIG workers={effective_workers} max_wall_sec={max_wall_sec:.1f} "
        f"lineup_mode={getattr(args, 'lineup_mode', 'seed_deterministic')} "
        f"gate_mode={getattr(args, 'gate_mode', 'climb')} max_battles={max_battles}"
    )
    print(f"  SEEDS ({len(seeds)}): {seeds}")
    if task_list:
        preview = task_list[:4]
        for t in preview:
            print(f"  PAIR[{t['pair_idx']}] seed={t['seed']} lineup={','.join(t['lineup'])} snap={t.get('snapshot_id') or '<climb>'}")
        if len(task_list) > len(preview):
            print(f"  ... ({len(task_list) - len(preview)} more pairs)")
    for c in cmds[:6]:
        print(f"  CMD {c}")
    if len(cmds) > 6:
        print(f"  ... ({len(cmds) - 6} more commands)")
    return cmds


def run_arm(
    arm_label: str,
    arm_env: Dict[str, Optional[str]],
    seeds: List[int],
    contiguous: bool,
    args: argparse.Namespace,
    arm_dir: str,
    tasks: Optional[List[Dict[str, Any]]] = None,
) -> Tuple[Dict[str, Any], Dict[str, float]]:
    os.makedirs(arm_dir, exist_ok=True)
    summary_path = os.path.join(arm_dir, "headless_runs.jsonl")
    requested_workers = hcr.clamp_workers(getattr(args, "workers", 4))
    task_list = tasks if tasks is not None else build_paired_tasks(args, seeds)
    is_curriculum = bool(getattr(args, "act2_curriculum", False))
    max_battles = int(getattr(args, "max_battles", 0) or 0)
    use_task_pool = is_curriculum or not _all_tasks_share_lineup(task_list) or not contiguous
    effective_workers = requested_workers if (contiguous or use_task_pool) else 1

    prev_env = apply_env_overrides(arm_env)
    effective_max_wall_sec = resolve_max_wall_sec(
        args.party_size,
        1 if use_task_pool else len(seeds),
        effective_workers,
        getattr(args, "max_wall_sec", None),
    )
    try:
        if use_task_pool:
            print(
                f"\n[v1.3 A/B] Executing {arm_label} paired_tasks={len(task_list)} "
                f"curriculum={is_curriculum} max_battles={max_battles} workers={effective_workers} "
                f"max_wall_sec={effective_max_wall_sec:.1f}"
            )
            first_lu = task_list[0]["lineup"] if task_list else ["RANDOM"] * args.party_size
            arm_args = types.SimpleNamespace(
                runs=len(task_list),
                workers=effective_workers,
                timescale=args.timescale,
                p1=first_lu[0] if len(first_lu) >= 1 else "RANDOM",
                p2=first_lu[1] if len(first_lu) >= 2 else "RANDOM",
                p3=first_lu[2] if len(first_lu) >= 3 else "RANDOM",
                p4=first_lu[3] if len(first_lu) >= 4 else "RANDOM",
                party_size=args.party_size,
                stall_timeout=args.stall_timeout,
                max_wall_sec=effective_max_wall_sec,
                max_floors=args.max_floors,
                max_battles=max_battles,
                summary_path=summary_path,
                sts2_root=args.sts2_root,
                auto_train=False,
                act2_curriculum=is_curriculum,
                act1_boss_curriculum=False,
                act2_boss_curriculum=False,
                act3_curriculum=False,
                snapshot_dir=getattr(args, "snapshot_dir", None),
                act1_boss_snapshot_dir=None,
                act2_boss_snapshot_dir=None,
                act3_snapshot_dir=None,
                snapshot_tasks=task_list,
                seed_base=task_list[0]["seed"] if task_list else args.seed_base,
                draft_mode="neural",
                macro_backend="alphadefect",
                fail_fast=True,
            )
            hcr.run_batch(arm_args)
        else:
            lu = task_list[0]["lineup"] if task_list else ["RANDOM"] * args.party_size
            print(
                f"\n[v1.3 A/B] Executing {arm_label} seed_base={seeds[0]} runs={len(seeds)} "
                f"lineup={','.join(lu)} workers={effective_workers} max_wall_sec={effective_max_wall_sec:.1f}"
            )
            arm_args = types.SimpleNamespace(
                runs=len(seeds),
                workers=effective_workers,
                timescale=args.timescale,
                p1=lu[0] if len(lu) >= 1 else "RANDOM",
                p2=lu[1] if len(lu) >= 2 else "RANDOM",
                p3=lu[2] if len(lu) >= 3 else "RANDOM",
                p4=lu[3] if len(lu) >= 4 else "RANDOM",
                party_size=args.party_size,
                stall_timeout=args.stall_timeout,
                max_wall_sec=effective_max_wall_sec,
                max_floors=args.max_floors,
                max_battles=max_battles,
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
                seed_base=seeds[0],
                draft_mode="neural",
                macro_backend="alphadefect",
                fail_fast=True,
            )
            hcr.run_batch(arm_args)
    finally:
        restore_env(prev_env)

    metrics = parse_arm_metrics(summary_path, arm_dir=arm_dir, tasks=task_list, max_wall_sec=effective_max_wall_sec)
    attempt_logs = sorted(glob.glob(os.path.join(arm_dir, "headless_batch*attempt*.log")))
    if not attempt_logs:
        appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
        glog = os.path.join(appdata, "SlayTheSpire2", "logs", "godot.log")
        if os.path.isfile(glog):
            attempt_logs = [glog]
    diag = extract_log_diagnostics(attempt_logs)
    return metrics, diag


def evaluate_release_gate(
    m_a: Dict[str, Any],
    d_a: Dict[str, float],
    m_b: Dict[str, Any],
    d_b: Dict[str, float],
    paired_stats: Optional[Dict[str, Any]] = None,
    gate_mode: str = "climb",
    hp_loss_ci_upper_max: float = 0.0,
    min_win_rate_delta: float = -2.0,
) -> Tuple[str, bool, List[str]]:
    """Evaluate PASS / FAIL release gate with explicit reasons."""
    if m_a.get("runs", 0) == 0 or m_b.get("runs", 0) == 0:
        return "HOLD (dry-run or insufficient completed runs for gate decision)", False, ["insufficient_runs"]

    ps = paired_stats if paired_stats is not None else compute_paired_stats(
        m_a.get("records") or [], m_b.get("records") or [], d_a=d_a, d_b=d_b
    )
    reasons: List[str] = []
    passed = True

    n_eval = ps.get("n_paired_eval", 0)
    if n_eval <= 0:
        return "FAIL (no aligned pairs)", False, ["no_aligned_pairs"]

    if int(m_b.get("stalls", 0)) > 0:
        passed = False
        reasons.append(f"stalls_b={int(m_b['stalls'])} > 0")
    elif int(m_b.get("stalls", 0)) > int(m_a.get("stalls", 0)):
        passed = False
        reasons.append(f"stalls increased ({int(m_a['stalls'])} -> {int(m_b['stalls'])})")
    else:
        reasons.append(f"stalls_b=0")

    lat_a = float(d_a.get("decision_avg_ms", 0.0) or 0.0)
    lat_b = float(d_b.get("decision_avg_ms", 0.0) or 0.0)
    lat_ok = (lat_a <= 0.0) or (lat_b <= lat_a * 1.15 + 5.0)
    if not lat_ok:
        passed = False
        reasons.append(f"latency regressed ({lat_a:.2f}ms -> {lat_b:.2f}ms)")

    win_delta = float(ps.get("win_rate_delta", 0.0))
    if win_delta < float(min_win_rate_delta) - 1e-6:
        passed = False
        reasons.append(f"win_rate_delta={win_delta:+.2f}pp < {min_win_rate_delta:+.2f}pp")
    else:
        reasons.append(f"win_rate_delta={win_delta:+.2f}pp")

    hp_bw = ps["paired_hp_loss_delta"]["both_win"]
    hp_all = ps["paired_hp_loss_delta"]["all"]
    hp_ref = hp_bw if hp_bw["count"] >= 5 else hp_all
    hp_tag = "both_win" if hp_bw["count"] >= 5 else "all"

    if gate_mode == "curriculum":
        ci_hi = float(hp_ref["ci95_high"])
        if ci_hi > float(hp_loss_ci_upper_max) + 1e-6:
            passed = False
            reasons.append(
                f"{hp_tag}_hp_loss_delta CI95=[{hp_ref['ci95_low']:+.2f}, {ci_hi:+.2f}] > {hp_loss_ci_upper_max:+.2f}"
            )
        else:
            reasons.append(
                f"{hp_tag}_hp_loss_delta={hp_ref['mean']:+.2f} CI95=[{hp_ref['ci95_low']:+.2f}, {ci_hi:+.2f}] <= {hp_loss_ci_upper_max:+.2f}"
            )
    else:
        act2_delta = float(m_b.get("act2_rate", 0.0)) - float(m_a.get("act2_rate", 0.0))
        ci_hi = float(hp_ref["ci95_high"])
        improved_or_matched = (win_delta >= 0.0 and act2_delta >= -1e-6 and ci_hi <= float(hp_loss_ci_upper_max) + 0.5)
        if not improved_or_matched:
            passed = False
            reasons.append(f"climb progression/HP did not pass (act2_delta={act2_delta:+.1f}pp, hp_ci_hi={ci_hi:+.2f})")
        else:
            reasons.append(f"act2_delta={act2_delta:+.1f}pp, {hp_tag}_hp_ci_hi={ci_hi:+.2f}")

    if ps.get("contaminated_pairs"):
        reasons.append(f"contaminated_pairs={len(ps['contaminated_pairs'])}")

    verdict_word = "PASS" if passed else "FAIL"
    return f"{verdict_word} ({'; '.join(reasons)})", passed, reasons


def print_ab_report(
    m_a: Dict[str, Any],
    d_a: Dict[str, float],
    m_b: Dict[str, Any],
    d_b: Dict[str, float],
    paired_stats: Optional[Dict[str, Any]] = None,
    gate_mode: str = "climb",
    hp_loss_ci_upper_max: float = 0.0,
    min_win_rate_delta: float = -2.0,
) -> Tuple[str, bool, List[str]]:
    ps = paired_stats if paired_stats is not None else compute_paired_stats(
        m_a.get("records") or [], m_b.get("records") or [], d_a=d_a, d_b=d_b
    )
    verdict, passed, reasons = evaluate_release_gate(
        m_a, d_a, m_b, d_b,
        paired_stats=ps,
        gate_mode=gate_mode,
        hp_loss_ci_upper_max=hp_loss_ci_upper_max,
        min_win_rate_delta=min_win_rate_delta,
    )
    print("\n" + "=" * 88)
    print(f"A/B COMPARISON REPORT (AiTeammate v1.3 | gate_mode={gate_mode})")
    print("-" * 88)
    print(f"{'Metric':<30} | {'Arm A (Baseline)':<25} | {'Arm B (Candidate)':<25}")
    print("-" * 88)
    print(f"{'Completed Runs':<30} | {int(m_a['runs']):<25} | {int(m_b['runs']):<25}")
    print(f"{'Win Rate':<30} | {m_a['win_rate']:<24.1f}% | {m_b['win_rate']:<24.1f}%")
    print(f"{'Act 2 Reach Rate':<30} | {m_a['act2_rate']:<24.1f}% | {m_b['act2_rate']:<24.1f}%")
    print(f"{'Avg Floor Reached':<30} | {m_a['avg_floor']:<25.2f} | {m_b['avg_floor']:<25.2f}")
    print(f"{'Avg HP Loss / Battle':<30} | {m_a['avg_hp_loss']:<25.2f} | {m_b['avg_hp_loss']:<25.2f}")
    print(f"{'Avg Turns / Run':<30} | {m_a.get('avg_turns', 0.0):<25.2f} | {m_b.get('avg_turns', 0.0):<25.2f}")
    print(f"{'Reranker Flip Rate':<30} | {d_a['flip_rate']:<24.2f}% | {d_b['flip_rate']:<24.2f}%")
    print(f"{'Avg Decision Latency (ms)':<30} | {d_a['decision_avg_ms']:<25.2f} | {d_b['decision_avg_ms']:<25.2f}")
    print(f"{'Stalls / Contaminated':<30} | {int(m_a['stalls'])} / {int(m_a.get('contaminated', 0)):<21} | {int(m_b['stalls'])} / {int(m_b.get('contaminated', 0)):<21}")
    print("-" * 88)
    cont = ps["contingency"]
    hp_all = ps["paired_hp_loss_delta"]["all"]
    hp_bw = ps["paired_hp_loss_delta"]["both_win"]
    tn_all = ps["paired_turns_delta"]["all"]
    tn_bw = ps["paired_turns_delta"]["both_win"]
    print(
        f"Paired Alignment : total={ps['n_paired_total']} clean={ps['n_paired_clean']} "
        f"contaminated_pairs={len(ps['contaminated_pairs'])}"
    )
    print(
        f"Win Contingency  : both_win={cont['both_win']}  B_only_win={cont['B_only_win']}  "
        f"A_only_win={cont['A_only_win']}  both_lose={cont['both_lose']}  "
        f"| win_rate_delta={ps['win_rate_delta']:+.2f}pp"
    )
    print(
        f"HP Loss Delta(B-A) [all, n={hp_all['count']}]: mean={hp_all['mean']:+.2f}  "
        f"median={hp_all['median']:+.2f}  CI95=[{hp_all['ci95_low']:+.2f}, {hp_all['ci95_high']:+.2f}]"
    )
    print(
        f"HP Loss Delta(B-A) [both_win, n={hp_bw['count']}]: mean={hp_bw['mean']:+.2f}  "
        f"median={hp_bw['median']:+.2f}  CI95=[{hp_bw['ci95_low']:+.2f}, {hp_bw['ci95_high']:+.2f}]"
    )
    print(
        f"Turns Delta(B-A)   [all, n={tn_all['count']}]: mean={tn_all['mean']:+.2f}  "
        f"median={tn_all['median']:+.2f}  CI95=[{tn_all['ci95_low']:+.2f}, {tn_all['ci95_high']:+.2f}]"
    )
    print(
        f"Turns Delta(B-A)   [both_win, n={tn_bw['count']}]: mean={tn_bw['mean']:+.2f}  "
        f"median={tn_bw['median']:+.2f}  CI95=[{tn_bw['ci95_low']:+.2f}, {tn_bw['ci95_high']:+.2f}]"
    )
    if ps["contaminated_pairs"]:
        print(f"Contaminated Pairs: {ps['contaminated_pairs']}")
    print("-" * 88)
    print(f"Gate Verdict: {verdict}")
    print("=" * 88)
    return verdict, passed, reasons


def write_report_json(
    out_path: Optional[str],
    args: argparse.Namespace,
    tasks: List[Dict[str, Any]],
    m_a: Dict[str, Any],
    d_a: Dict[str, float],
    m_b: Dict[str, Any],
    d_b: Dict[str, float],
    paired_stats: Dict[str, Any],
    verdict: str,
    passed: bool,
    reasons: List[str],
) -> None:
    if not out_path:
        return
    parent = os.path.dirname(os.path.abspath(out_path))
    if parent:
        os.makedirs(parent, exist_ok=True)
    payload = {
        "ts": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "config": {
            "party_size": int(args.party_size),
            "lineup_mode": args.lineup_mode,
            "lineup": args.lineup,
            "act2_curriculum": bool(args.act2_curriculum),
            "snapshot_dir": args.snapshot_dir,
            "snapshot_limit": int(args.snapshot_limit),
            "snapshot_order": args.snapshot_order,
            "max_battles": int(args.max_battles or 0),
            "workers": int(args.workers),
            "gate_mode": args.gate_mode,
            "baseline_ca": args.baseline_ca,
            "cand_ca": args.cand_ca,
            "baseline_nnue": args.baseline_nnue,
            "cand_nnue": args.cand_nnue,
            "baseline_ca_alpha_mult": float(getattr(args, "baseline_ca_alpha_mult", 1.0)),
            "cand_ca_alpha_mult": float(getattr(args, "cand_ca_alpha_mult", 1.0)),
            "baseline_nnue_mult": float(getattr(args, "baseline_nnue_mult", 1.0)),
            "cand_nnue_mult": float(getattr(args, "cand_nnue_mult", 1.0)),
            "arm_b_pairwise_weights": getattr(args, "arm_b_pairwise_weights", None),
            "arm_b_pairwise_alpha": getattr(args, "arm_b_pairwise_alpha", None),
            "tasks": tasks,
        },
        "arm_a": {"metrics": {k: v for k, v in m_a.items() if k != "records"}, "diag": d_a, "records": m_a.get("records", [])},
        "arm_b": {"metrics": {k: v for k, v in m_b.items() if k != "records"}, "diag": d_b, "records": m_b.get("records", [])},
        "paired": paired_stats,
        "gate": {
            "mode": args.gate_mode,
            "verdict": verdict,
            "passed": passed,
            "reasons": reasons,
        },
    }
    with open(out_path, "w", encoding="utf-8") as fh:
        json.dump(payload, fh, ensure_ascii=False, indent=2)
    print(f"[v1.3 A/B] Wrote JSON report: {out_path}")


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="AiTeammate v1.3 same-seed/snapshot paired A/B gate runner.")
    ap.add_argument("--seeds", default=None, help="comma-separated seeds (e.g. 101,102) or single starting seed")
    ap.add_argument("--seed-base", type=int, default=1000, help="default starting seed when --seeds is omitted (default 1000)")
    ap.add_argument("--runs", type=int, default=10, help="runs per arm when using a starting seed (default 10)")
    ap.add_argument("--workers", type=int, default=4, help="parallel headless worker processes per arm (default 4, clamped [1, 8])")
    ap.add_argument("--party-size", type=int, choices=[2, 3, 4], default=2, help="local squad size: 2, 3, or 4 (default 2)")
    ap.add_argument("--baseline-ca", default=None, help="Arm A CrossAttn weights JSON path (optional)")
    ap.add_argument("--cand-ca", default=None, help="Arm B CrossAttn weights JSON path (optional)")
    ap.add_argument("--baseline-nnue", default=None, help="Arm A NNUE weights JSON path (optional)")
    ap.add_argument("--cand-nnue", default=None, help="Arm B NNUE weights JSON path (optional)")
    ap.add_argument("--baseline-ca-alpha-mult", type=float, default=1.0, help="Arm A CrossAttn alpha multiplier (default 1.0)")
    ap.add_argument("--cand-ca-alpha-mult", type=float, default=1.0, help="Arm B CrossAttn alpha multiplier (default 1.0)")
    ap.add_argument("--baseline-nnue-mult", type=float, default=1.0, help="Arm A NNUE residual multiplier (default 1.0)")
    ap.add_argument("--cand-nnue-mult", type=float, default=1.0, help="Arm B NNUE residual multiplier (default 1.0)")
    ap.add_argument("--arm-b-pairwise-weights", default=None, help="Arm B PairwiseReranker5_315 weights JSON path (Arm A always keeps pairwise disabled)")
    ap.add_argument("--arm-b-pairwise-alpha", type=float, default=None, help="Optional Arm B AITEAMMATE_PAIRWISE_ALPHA override (defaults to JSON alpha)")
    ap.add_argument("--lineup-mode", choices=["seed_deterministic", "fixed"], default="seed_deterministic", help="lineup resolution mode (default seed_deterministic)")
    ap.add_argument("--lineup", default=None, help="comma-separated character lineup (e.g. IRONCLAD,SILENT,DEFECT,NECROBINDER)")
    ap.add_argument("--p1", default="RANDOM", help="P1 character id or RANDOM")
    ap.add_argument("--p2", default="RANDOM", help="P2 character id or RANDOM")
    ap.add_argument("--p3", default="RANDOM", help="P3 character id or RANDOM")
    ap.add_argument("--p4", default="RANDOM", help="P4 character id or RANDOM")
    ap.add_argument("--act2-curriculum", action="store_true", help="run battle-level paired A/B from Act 2 snapshots")
    ap.add_argument("--snapshot-dir", default=None, help="Act 2 snapshot root (default auto-resolves Act2Snapshots)")
    ap.add_argument("--snapshot-limit", type=int, default=40, help="max Act 2 snapshots to evaluate (default 40)")
    ap.add_argument("--snapshot-order", choices=["sorted", "seeded_shuffle"], default="sorted", help="snapshot selection order")
    ap.add_argument("--max-battles", type=int, default=None, help="max battles per run (defaults to 1 in --act2-curriculum, 0 otherwise)")
    ap.add_argument("--gate-mode", choices=["curriculum", "climb"], default=None, help="release gate criteria (defaults to curriculum if --act2-curriculum else climb)")
    ap.add_argument("--hp-loss-ci-upper-max", type=float, default=0.0, help="max allowed 95%% CI upper bound on paired HP loss delta (default 0.0)")
    ap.add_argument("--min-win-rate-delta", type=float, default=-2.0, help="min allowed win rate delta in percentage points (default -2.0)")
    ap.add_argument("--report-json", default=None, help="optional path to write full paired JSON report")
    ap.add_argument("--keep-logs-dir", default=None, help="optional directory to preserve raw arm_a/arm_b worker logs instead of deleting temp dir")
    ap.add_argument("--timescale", type=float, default=10.0, help="Engine.TimeScale (default 10)")
    ap.add_argument("--max-floors", type=int, default=0, help="optional floor cap")
    ap.add_argument("--stall-timeout", type=float, default=90.0)
    ap.add_argument("--max-wall-sec", type=float, default=None)
    ap.add_argument("--sts2-root", default=None)
    ap.add_argument("--dry-run", action="store_true", help="print dual-arm commands and env vars without launching the game")
    args = ap.parse_args(argv)

    args.workers = hcr.clamp_workers(args.workers)
    if args.gate_mode is None:
        args.gate_mode = "curriculum" if args.act2_curriculum else "climb"
    if args.max_battles is None:
        args.max_battles = 1 if args.act2_curriculum else 0

    snapshots: List[str] = []
    if args.act2_curriculum:
        resolved_snap_dir, snapshots = select_curriculum_snapshots(
            args.snapshot_dir,
            party_size=args.party_size,
            limit=args.snapshot_limit,
            order=args.snapshot_order,
            seed_base=args.seed_base,
        )
        args.snapshot_dir = resolved_snap_dir
        if not snapshots and not args.dry_run:
            print(f"[v1.3 A/B] ERROR: --act2-curriculum found 0 matching snapshots in {resolved_snap_dir}")
            return 2
        pair_count = len(snapshots) if snapshots else max(1, args.snapshot_limit)
        seeds, contiguous = parse_seeds(args.seeds, args.seed_base, pair_count)
        if not snapshots and args.dry_run:
            snapshots = [os.path.join(resolved_snap_dir, f"snap-dryrun-{i + 1:03d}") for i in range(pair_count)]
    else:
        seeds, contiguous = parse_seeds(args.seeds, args.seed_base, args.runs)

    tasks = build_paired_tasks(args, seeds, snapshots=snapshots if args.act2_curriculum else None)
    args.max_wall_sec = resolve_max_wall_sec(
        args.party_size,
        len(tasks) if (contiguous and not args.act2_curriculum and _all_tasks_share_lineup(tasks)) else 1,
        args.workers if (contiguous or args.act2_curriculum or not _all_tasks_share_lineup(tasks)) else 1,
        args.max_wall_sec,
    )
    env_a = build_arm_env(
        args.baseline_ca,
        args.baseline_nnue,
        ca_alpha_mult=args.baseline_ca_alpha_mult,
        nnue_mult=args.baseline_nnue_mult,
        pairwise_path=None,
        pairwise_alpha=None,
    )
    env_b = build_arm_env(
        args.cand_ca,
        args.cand_nnue,
        ca_alpha_mult=args.cand_ca_alpha_mult,
        nnue_mult=args.cand_nnue_mult,
        pairwise_path=args.arm_b_pairwise_weights,
        pairwise_alpha=args.arm_b_pairwise_alpha,
    )

    if args.dry_run:
        print("=== AiTeammate v1.3 Paired A/B Dry-Run ===")
        describe_arm_commands("Arm A (Baseline)", env_a, seeds, contiguous, args, tasks=tasks)
        describe_arm_commands("Arm B (Candidate)", env_b, seeds, contiguous, args, tasks=tasks)
        zero_m = parse_arm_metrics("")
        zero_d = extract_log_diagnostics([])
        print_ab_report(
            zero_m, zero_d, zero_m, zero_d,
            gate_mode=args.gate_mode,
            hp_loss_ci_upper_max=args.hp_loss_ci_upper_max,
            min_win_rate_delta=args.min_win_rate_delta,
        )
        return 0

    keep_logs_dir = getattr(args, "keep_logs_dir", None)
    tmp = None if keep_logs_dir else tempfile.mkdtemp(prefix="ab_weights_v13_")
    work_root = os.path.abspath(keep_logs_dir) if keep_logs_dir else tmp
    if keep_logs_dir:
        os.makedirs(work_root, exist_ok=True)
    try:
        with AntiSleepGuard(enabled=True):
            m_a, d_a = run_arm("Arm A (Baseline)", env_a, seeds, contiguous, args, os.path.join(work_root, "arm_a"), tasks=tasks)
            m_b, d_b = run_arm("Arm B (Candidate)", env_b, seeds, contiguous, args, os.path.join(work_root, "arm_b"), tasks=tasks)
        paired = compute_paired_stats(m_a.get("records") or [], m_b.get("records") or [], d_a=d_a, d_b=d_b)
        verdict, passed, reasons = print_ab_report(
            m_a, d_a, m_b, d_b,
            paired_stats=paired,
            gate_mode=args.gate_mode,
            hp_loss_ci_upper_max=args.hp_loss_ci_upper_max,
            min_win_rate_delta=args.min_win_rate_delta,
        )
        write_report_json(args.report_json, args, tasks, m_a, d_a, m_b, d_b, paired, verdict, passed, reasons)
        if keep_logs_dir:
            print(f"[v1.3 A/B] Preserved raw arm logs under: {work_root}")
    finally:
        if tmp is not None:
            try:
                shutil.rmtree(tmp, ignore_errors=True)
            except Exception as exc:
                print(f"[v1.3 A/B] warning: failed to remove temp dir {tmp}: {exc}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
