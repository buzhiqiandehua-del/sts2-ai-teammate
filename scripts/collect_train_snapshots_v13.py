#!/usr/bin/env python3
"""
AiTeammate v1.3.0 Phase 1 Step 1: Independent 4P Act 2 Training Snapshot Collector.

Features:
  - Collects N (default 100) independent 4P Act 2 snapshots into:
      F:\\dev\\AiTeammate\\scratch\\exp_v13\\train_snapshots_act2
  - Enforces seed >= 5000 (default --seed-start 5000) with RANDOM 4P lineups for diversity.
  - Reuses scripts/headless_climb_runner.py (4-worker isolated AppData, timeout & cleanup).
  - Isolates AITEAMMATE_SNAPSHOT_DIR and auxiliary trace/boss snapshot dirs so
    %APPDATA%\\SlayTheSpire2\\logs\\Act2Snapshots (74 holdout snapshots) is never touched.
  - Supports resume (skips existing valid snapshots and collects only the remainder).
  - Enforces strict SHA-256 anti-leakage verification against the holdout Act2Snapshots
    directory (asserts 0 overlap across save hashes and all snapshot file hashes).
"""

from __future__ import annotations

import argparse
import collections
import hashlib
import json
import math
import os
import shutil
import sys
import time
import types
from pathlib import Path
from typing import Any, Dict, List, Optional, Set, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import headless_climb_runner as hcr  # noqa: E402
import run_ab_weights_v13 as ab  # noqa: E402

DEFAULT_TARGET_DIR = r"F:\dev\AiTeammate\scratch\exp_v13\train_snapshots_act2"
DEFAULT_AUX_DIR = r"F:\dev\AiTeammate\scratch\exp_v13\step1_logs"
MIN_SEED_START = 5000


def sha256_file(path: Path) -> str:
    """Compute lowercase hex SHA-256 of a file."""
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        while True:
            chunk = fh.read(65536)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def inspect_snapshot(snap_dir: Path, expected_party_size: int = 4) -> Optional[Dict[str, Any]]:
    """Validate a snap-* directory and extract metadata, or return None if invalid."""
    if not snap_dir.is_dir() or not snap_dir.name.startswith("snap-"):
        return None
    mp = snap_dir / "current_run_mp.save"
    if not mp.is_file() or mp.stat().st_size <= 0:
        return None
    try:
        data = json.loads(mp.read_text(encoding="utf-8", errors="replace"))
    except Exception:
        return None
    if not isinstance(data, dict):
        return None

    act_idx = int(data.get("current_act_index", -1))
    if act_idx < 1:
        return None

    players = data.get("players")
    party_size = len(players) if isinstance(players, list) else int(data.get("party_size", 0) or 0)
    if expected_party_size > 0 and party_size != expected_party_size:
        return None

    lineup: List[str] = []
    if isinstance(players, list):
        for p in players:
            if isinstance(p, dict):
                lineup.append(ab.normalize_char_token(p.get("character_id")))

    seed_raw = data.get("seed")
    seed_int: Optional[int] = None
    if seed_raw is not None:
        try:
            seed_int = int(str(seed_raw).strip())
        except (TypeError, ValueError):
            seed_int = None

    return {
        "snapshot_id": snap_dir.name,
        "snapshot_dir": str(snap_dir),
        "save_path": str(mp),
        "save_sha256": sha256_file(mp),
        "party_size": party_size,
        "current_act_index": act_idx,
        "total_floor": int(data.get("total_floor", 0) or 0),
        "seed_raw": str(seed_raw) if seed_raw is not None else "",
        "seed_int": seed_int,
        "lineup": lineup,
    }


def scan_valid_snapshots(target_dir: Path, party_size: int = 4) -> Tuple[List[Dict[str, Any]], List[Path]]:
    """Scan target_dir for valid snapshots and return (valid_infos, invalid_dirs)."""
    valid: List[Dict[str, Any]] = []
    invalid: List[Path] = []
    if not target_dir.is_dir():
        return valid, invalid
    for entry in sorted(target_dir.iterdir(), key=lambda p: p.name):
        if not entry.is_dir() or not entry.name.startswith("snap-"):
            continue
        info = inspect_snapshot(entry, expected_party_size=party_size)
        if info is not None:
            valid.append(info)
        else:
            invalid.append(entry)
    return valid, invalid


def collect_snapshot_hashes(root_dir: Path) -> Dict[str, Any]:
    """Collect SHA-256 hashes of current_run_mp.save and all files across snapshots in root_dir."""
    save_hashes: Dict[str, List[str]] = collections.defaultdict(list)
    all_file_hashes: Dict[str, List[str]] = collections.defaultdict(list)
    snap_names: Set[str] = set()
    snap_count = 0

    if not root_dir.is_dir():
        return {
            "root_dir": str(root_dir),
            "snap_count": 0,
            "snap_names": snap_names,
            "save_hashes": {},
            "all_file_hashes": {},
        }

    for entry in sorted(root_dir.iterdir(), key=lambda p: p.name):
        if entry.is_dir() and entry.name.startswith("snap-"):
            snap_count += 1
            snap_names.add(entry.name)
            for fpath in sorted(entry.rglob("*")):
                if not fpath.is_file():
                    continue
                digest = sha256_file(fpath)
                rel = f"{entry.name}/{fpath.relative_to(entry).as_posix()}"
                all_file_hashes[digest].append(rel)
                if fpath.name == "current_run_mp.save":
                    save_hashes[digest].append(rel)
        elif entry.is_file():
            digest = sha256_file(entry)
            all_file_hashes[digest].append(entry.name)
            if entry.name.endswith(".save"):
                save_hashes[digest].append(entry.name)

    return {
        "root_dir": str(root_dir),
        "snap_count": snap_count,
        "snap_names": snap_names,
        "save_hashes": dict(save_hashes),
        "all_file_hashes": dict(all_file_hashes),
    }


def verify_no_leakage(
    train_dir: Path,
    holdout_dir: Path,
    allow_missing_holdout: bool = False,
) -> Dict[str, Any]:
    """Assert 0 SHA-256 overlap between train_dir snapshots and holdout_dir snapshots."""
    train_info = collect_snapshot_hashes(train_dir)
    if not holdout_dir.is_dir():
        if allow_missing_holdout:
            return {
                "passed": True,
                "skipped_holdout_missing": True,
                "holdout_dir": str(holdout_dir),
                "train_snap_count": train_info["snap_count"],
                "holdout_snap_count": 0,
                "save_hash_overlap_count": 0,
                "all_file_hash_overlap_count": 0,
                "snap_name_overlap_count": 0,
            }
        raise FileNotFoundError(
            f"Holdout snapshot directory does not exist for anti-leakage check: {holdout_dir}"
        )

    hold_info = collect_snapshot_hashes(holdout_dir)
    if hold_info["snap_count"] == 0 and not hold_info["all_file_hashes"]:
        if not allow_missing_holdout:
            raise AssertionError(f"Holdout snapshot directory is empty: {holdout_dir}")

    save_overlap = sorted(set(train_info["save_hashes"].keys()) & set(hold_info["save_hashes"].keys()))
    all_overlap = sorted(set(train_info["all_file_hashes"].keys()) & set(hold_info["all_file_hashes"].keys()))
    name_overlap = sorted(train_info["snap_names"] & hold_info["snap_names"])

    if save_overlap or all_overlap or name_overlap:
        details = []
        if save_overlap:
            sample = [(h[:12], train_info["save_hashes"][h], hold_info["save_hashes"][h]) for h in save_overlap[:5]]
            details.append(f"save_sha256_overlap={len(save_overlap)} sample={sample}")
        if all_overlap:
            sample = [(h[:12], train_info["all_file_hashes"][h], hold_info["all_file_hashes"][h]) for h in all_overlap[:5]]
            details.append(f"all_file_sha256_overlap={len(all_overlap)} sample={sample}")
        if name_overlap:
            details.append(f"snap_name_overlap={len(name_overlap)} sample={name_overlap[:5]}")
        raise AssertionError("ANTI-LEAKAGE CHECK FAILED: " + "; ".join(details))

    return {
        "passed": True,
        "skipped_holdout_missing": False,
        "holdout_dir": str(holdout_dir),
        "train_snap_count": train_info["snap_count"],
        "train_save_hashes": len(train_info["save_hashes"]),
        "holdout_snap_count": hold_info["snap_count"],
        "holdout_save_hashes": len(hold_info["save_hashes"]),
        "save_hash_overlap_count": 0,
        "all_file_hash_overlap_count": 0,
        "snap_name_overlap_count": 0,
    }


def compute_next_seed(existing_snaps: List[Dict[str, Any]], state_path: Path, seed_start: int) -> int:
    """Resolve the next unused seed >= max(MIN_SEED_START, seed_start) for resume safety."""
    next_seed = max(MIN_SEED_START, int(seed_start))
    if state_path.is_file():
        try:
            st = json.loads(state_path.read_text(encoding="utf-8", errors="replace"))
            if isinstance(st, dict) and st.get("next_seed") is not None:
                next_seed = max(next_seed, int(st["next_seed"]))
        except Exception:
            pass
    for snap in existing_snaps:
        s_int = snap.get("seed_int")
        if s_int is not None and s_int >= MIN_SEED_START:
            next_seed = max(next_seed, int(s_int) + 1)
    return next_seed


def _save_state(state_path: Path, payload: Dict[str, Any]) -> None:
    state_path.parent.mkdir(parents=True, exist_ok=True)
    state_path.write_text(json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8")


def build_wave_tasks(seed_base: int, wave_runs: int, party_size: int) -> List[Dict[str, Any]]:
    """Build per-seed 1-run tasks so worker restarts never repeat an earlier seed."""
    tasks: List[Dict[str, Any]] = []
    for i in range(int(wave_runs)):
        seed = int(seed_base) + i
        lineup = ab.resolve_lineup(seed, int(party_size))
        tasks.append({
            "pair_idx": i,
            "snapshot_dir": None,
            "snapshot_id": None,
            "seed": seed,
            "lineup": lineup,
        })
    return tasks


def build_wave_runner_args(
    wave_runs: int,
    workers: int,
    timescale: float,
    party_size: int,
    seed_base: int,
    max_floors: int,
    max_wall_sec: float,
    stall_timeout: float,
    summary_path: Path,
    sts2_root: Optional[str],
) -> types.SimpleNamespace:
    tasks = build_wave_tasks(seed_base, wave_runs, party_size)
    first_lu = tasks[0]["lineup"] if tasks else ["RANDOM"] * int(party_size)
    return types.SimpleNamespace(
        runs=int(wave_runs),
        workers=hcr.clamp_workers(workers),
        timescale=float(timescale),
        p1=first_lu[0] if len(first_lu) >= 1 else "RANDOM",
        p2=first_lu[1] if len(first_lu) >= 2 else "RANDOM",
        p3=first_lu[2] if len(first_lu) >= 3 else "RANDOM",
        p4=first_lu[3] if len(first_lu) >= 4 else "RANDOM",
        party_size=int(party_size),
        stall_timeout=float(stall_timeout),
        max_wall_sec=float(max_wall_sec),
        max_floors=int(max_floors),
        max_battles=0,
        summary_path=str(summary_path),
        sts2_root=sts2_root,
        auto_train=False,
        act2_curriculum=False,
        act1_boss_curriculum=False,
        act2_boss_curriculum=False,
        act3_curriculum=False,
        snapshot_dir=None,
        act1_boss_snapshot_dir=None,
        act2_boss_snapshot_dir=None,
        act3_snapshot_dir=None,
        snapshot_tasks=tasks,
        seed_base=int(seed_base),
        draft_mode="neural",
        macro_backend="alphadefect",
        fail_fast=False,
    )


def estimate_wave_runs(remaining: int, workers: int, wave_runs_cap: int) -> int:
    """Estimate runs needed for the next wave (accounting for ~55% 4P Act 2 reach rate)."""
    w = hcr.clamp_workers(workers)
    raw = max(w, int(math.ceil(max(1, remaining) * 1.8)))
    aligned = ((raw + w - 1) // w) * w
    cap_aligned = max(w, ((int(wave_runs_cap) + w - 1) // w) * w)
    return min(aligned, cap_aligned)


def run_collection(args: argparse.Namespace) -> int:
    if int(args.seed_start) < MIN_SEED_START:
        print(f"[step1] ERROR: --seed-start must be >= {MIN_SEED_START}, got {args.seed_start}")
        return 2

    target_dir = Path(args.target_dir).resolve()
    aux_dir = Path(args.aux_dir).resolve()
    holdout_dir = Path(args.holdout_dir).resolve() if args.holdout_dir else Path(hcr.resolve_snapshot_dir(None)).resolve()

    if target_dir == holdout_dir:
        print(f"[step1] ERROR: target_dir cannot equal holdout_dir ({target_dir})")
        return 2

    target_dir.mkdir(parents=True, exist_ok=True)
    aux_dir.mkdir(parents=True, exist_ok=True)
    state_path = aux_dir / "step1_collect_state.json"

    valid_snaps, invalid_dirs = scan_valid_snapshots(target_dir, party_size=args.party_size)
    for bad in invalid_dirs:
        print(f"[step1] WARN: removing invalid/non-{args.party_size}P snapshot dir: {bad}")
        shutil.rmtree(bad, ignore_errors=True)

    next_seed = compute_next_seed(valid_snaps, state_path, args.seed_start)
    print(f"[step1] target_dir   : {target_dir}")
    print(f"[step1] holdout_dir  : {holdout_dir}")
    print(f"[step1] existing     : {len(valid_snaps)}/{args.target_count} valid {args.party_size}P Act 2 snapshots")
    print(f"[step1] next_seed    : {next_seed} (min={MIN_SEED_START})")

    if args.dry_run:
        need = max(0, int(args.target_count) - len(valid_snaps))
        est = estimate_wave_runs(need, args.workers, args.wave_runs) if need > 0 else 0
        print(f"[step1] DRY-RUN: need={need} wave1_runs={est} workers={args.workers} timescale={args.timescale} max_floors={args.max_floors}")
        if holdout_dir.is_dir() or not args.allow_missing_holdout:
            try:
                leak = verify_no_leakage(target_dir, holdout_dir, allow_missing_holdout=args.allow_missing_holdout)
                print(f"[step1] DRY-RUN anti-leakage: {leak}")
            except Exception as exc:
                print(f"[step1] DRY-RUN anti-leakage check error: {exc}")
                return 1
        return 0

    if not args.verify_only and len(valid_snaps) < int(args.target_count):
        exe = os.path.join(hcr.resolve_sts2_root(args.sts2_root), "SlayTheSpire2.exe")
        if not os.path.isfile(exe):
            print(f"[step1] ERROR: SlayTheSpire2.exe not found at {exe}")
            return 2

        env_overrides = {
            "AITEAMMATE_HIGH_PERF_AI": "1",
            "AITEAMMATE_SNAPSHOT_DIR": str(target_dir),
            "AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR": str(aux_dir / "act1_boss_snaps"),
            "AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR": str(aux_dir / "act2_boss_snaps"),
            "AITEAMMATE_ACT3_SNAPSHOT_DIR": str(aux_dir / "act3_snaps"),
            "AITEAMMATE_BATTLE_TRACE_DIR": str(aux_dir / "step1_battle_traces"),
            "AITEAMMATE_MACRO_TRACE_DIR": str(aux_dir / "step1_macro_traces"),
        }
        prev_env = ab.apply_env_overrides(env_overrides)
        try:
            with ab.AntiSleepGuard(enabled=True):
                wave_idx = 0
                while len(valid_snaps) < int(args.target_count) and wave_idx < int(args.max_waves):
                    wave_idx += 1
                    remaining = int(args.target_count) - len(valid_snaps)
                    wave_runs = estimate_wave_runs(remaining, args.workers, args.wave_runs)
                    summary_path = aux_dir / f"step1_wave{wave_idx}_summary.jsonl"
                    print(
                        f"\n[step1] Wave {wave_idx}/{args.max_waves}: "
                        f"have={len(valid_snaps)}/{args.target_count} remaining={remaining} "
                        f"launching runs={wave_runs} seed_base={next_seed} workers={args.workers}"
                    )
                    wave_args = build_wave_runner_args(
                        wave_runs=wave_runs,
                        workers=args.workers,
                        timescale=args.timescale,
                        party_size=args.party_size,
                        seed_base=next_seed,
                        max_floors=args.max_floors,
                        max_wall_sec=args.max_wall_sec,
                        stall_timeout=args.stall_timeout,
                        summary_path=summary_path,
                        sts2_root=args.sts2_root,
                    )
                    rc = hcr.run_batch(wave_args)
                    next_seed += wave_runs
                    _save_state(state_path, {
                        "ts": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                        "wave": wave_idx,
                        "next_seed": next_seed,
                        "last_rc": rc,
                    })

                    valid_snaps, invalid_dirs = scan_valid_snapshots(target_dir, party_size=args.party_size)
                    for bad in invalid_dirs:
                        print(f"[step1] WARN: removing invalid/non-{args.party_size}P snapshot dir: {bad}")
                        shutil.rmtree(bad, ignore_errors=True)
                    print(f"[step1] After Wave {wave_idx}: valid_snapshots={len(valid_snaps)}/{args.target_count}")
                    # Run anti-leakage check after each wave so contamination fails fast
                    verify_no_leakage(target_dir, holdout_dir, allow_missing_holdout=args.allow_missing_holdout)
        finally:
            ab.restore_env(prev_env)

    # Final validation + strict anti-leakage SHA-256 check
    valid_snaps, invalid_dirs = scan_valid_snapshots(target_dir, party_size=args.party_size)
    leak_report = verify_no_leakage(target_dir, holdout_dir, allow_missing_holdout=args.allow_missing_holdout)

    lineup_counts = collections.Counter()
    for s in valid_snaps:
        for ch in s.get("lineup") or []:
            lineup_counts[ch] += 1

    manifest = {
        "ts": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "target_dir": str(target_dir),
        "target_count": int(args.target_count),
        "collected_count": len(valid_snaps),
        "party_size": int(args.party_size),
        "seed_start": int(args.seed_start),
        "next_seed": int(next_seed),
        "character_slot_counts": dict(sorted(lineup_counts.items())),
        "anti_leakage": leak_report,
        "snapshots": [
            {
                "snapshot_id": s["snapshot_id"],
                "seed_raw": s["seed_raw"],
                "act": s["current_act_index"],
                "floor": s["total_floor"],
                "lineup": s["lineup"],
                "save_sha256": s["save_sha256"],
            }
            for s in valid_snaps
        ],
    }
    manifest_path = aux_dir / "step1_manifest.json"
    manifest_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")

    print("\n" + "=" * 72)
    print("STEP 1 SNAPSHOT COLLECTION & ANTI-LEAKAGE SUMMARY")
    print("-" * 72)
    print(f"  Valid 4P Act 2 snapshots : {len(valid_snaps)} / {args.target_count}")
    print(f"  Holdout snapshots checked: {leak_report['holdout_snap_count']} ({leak_report['holdout_dir']})")
    print(f"  Save SHA-256 overlap     : {leak_report['save_hash_overlap_count']} (ASSERT == 0: PASS)")
    print(f"  All-file SHA-256 overlap : {leak_report['all_file_hash_overlap_count']} (ASSERT == 0: PASS)")
    print(f"  Character counts         : {dict(sorted(lineup_counts.items()))}")
    print(f"  Manifest written         : {manifest_path}")
    print("=" * 72)

    if len(valid_snaps) < int(args.target_count):
        print(f"[step1] INCOMPLETE: collected {len(valid_snaps)} < target {args.target_count}")
        return 1
    return 0


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    ap = argparse.ArgumentParser(description="AiTeammate v1.3.0 Step 1: Collect independent 4P Act 2 training snapshots.")
    ap.add_argument("--target-dir", default=DEFAULT_TARGET_DIR, help="destination directory for training snapshots")
    ap.add_argument("--aux-dir", default=DEFAULT_AUX_DIR, help="auxiliary logs/state directory (outside target-dir)")
    ap.add_argument("--holdout-dir", default=None, help="holdout Act2Snapshots dir for SHA-256 anti-leakage check")
    ap.add_argument("--target-count", type=int, default=100, help="target snapshot count (default 100)")
    ap.add_argument("--seed-start", type=int, default=5000, help="starting seed >= 5000 (default 5000)")
    ap.add_argument("--party-size", type=int, choices=[2, 3, 4], default=4, help="party size (default 4)")
    ap.add_argument("--workers", type=int, default=4, help="parallel headless workers (default 4)")
    ap.add_argument("--timescale", type=float, default=15.0, help="Engine.TimeScale (default 15.0)")
    ap.add_argument("--max-floors", type=int, default=18, help="early-stop floor cap after Act 2 entry capture (default 18)")
    ap.add_argument("--max-wall-sec", type=float, default=900.0, help="per-run wall timeout in seconds (default 900)")
    ap.add_argument("--stall-timeout", type=float, default=90.0, help="in-process stall timeout seconds (default 90)")
    ap.add_argument("--wave-runs", type=int, default=40, help="max runs per wave (default 40)")
    ap.add_argument("--max-waves", type=int, default=20, help="max collection waves before giving up (default 20)")
    ap.add_argument("--sts2-root", default=None, help="Slay the Spire 2 install directory")
    ap.add_argument("--verify-only", action="store_true", help="skip launching game; validate existing snapshots & anti-leakage")
    ap.add_argument("--allow-missing-holdout", action="store_true", help="allow missing holdout dir (offline tests only)")
    ap.add_argument("--dry-run", action="store_true", help="print plan and run checks without launching STS2")
    return ap.parse_args(argv)


def main(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)
    return run_collection(args)


if __name__ == "__main__":
    raise SystemExit(main())
