#!/usr/bin/env python3
"""
v1.6.0 Stage 0 PR-2: Hard seed-isolation and schema/quality verifier for 4P combat value samples.

Checks:
1. Dynamically loads Lockbox60 seeds (60) from v14_diagnosis.md section 4.2 (matching
   compare_v15_vs_v14_lockbox60.py) plus Clean60 (30001..30060) -> FORBIDDEN_SEEDS (assert len == 120).
2. Scans all *.jsonl files under --dir:
   - Fails immediately (non-zero exit) if any sample seed is missing, unparseable, or in FORBIDDEN_SEEDS.
   - Validates schema_ver == 1, len(nnue56) == 56, no NaN/Inf in any numeric value recursively,
     party_size >= 2, fight_won in (0, 1), remaining_turns >= 0, allies is non-empty list.
3. Prints summary statistics (files, battles, samples, phase split, win/lose, act dist, mean labels).
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
from collections import Counter
from pathlib import Path
from typing import Dict, List, Set, Tuple

DEFAULT_DIAGNOSIS_MD = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\exp_v14\baseline_4p\v14_diagnosis.md"
CLEAN60_SEEDS = list(range(30001, 30061))


def load_lockbox60_seeds(diagnosis_md: str = DEFAULT_DIAGNOSIS_MD) -> List[int]:
    if not os.path.isfile(diagnosis_md):
        raise FileNotFoundError(f"Diagnosis markdown not found: {diagnosis_md}")
    with open(diagnosis_md, encoding="utf-8", errors="replace") as fh:
        text = fh.read()
    m_sec = re.search(r"###\s+4\.2\b(.*?)(?:\r?\n---\r?\n|\r?\n##\s+5\.)", text, re.S)
    if not m_sec:
        raise ValueError(f"Could not locate section 4.2 in {diagnosis_md}")
    sec = m_sec.group(1)
    m_lb = re.search(r"Lockbox60\s*种子[^:\r\n：]*[:：]\s*`?\[([^\]]+)\]`?", sec)
    if not m_lb:
        raise ValueError(f"Could not extract Lockbox60 seeds from section 4.2 of {diagnosis_md}")
    lb60 = [int(x.strip()) for x in m_lb.group(1).split(",") if x.strip()]
    if len(lb60) != 60 or len(set(lb60)) != 60:
        raise ValueError(f"Expected 60 unique Lockbox60 seeds, got {len(lb60)} ({len(set(lb60))} unique)")
    return lb60


def build_forbidden_seeds(diagnosis_md: str = DEFAULT_DIAGNOSIS_MD) -> Set[int]:
    lb60 = load_lockbox60_seeds(diagnosis_md)
    forbidden = set(lb60) | set(CLEAN60_SEEDS)
    assert len(forbidden) == 120, f"Expected FORBIDDEN_SEEDS size 120, got {len(forbidden)}"
    return forbidden


def _has_non_finite(obj) -> str | None:
    if isinstance(obj, bool):
        return None
    if isinstance(obj, float):
        if math.isnan(obj) or math.isinf(obj):
            return repr(obj)
        return None
    if isinstance(obj, list):
        for idx, item in enumerate(obj):
            bad = _has_non_finite(item)
            if bad is not None:
                return f"[{idx}]={bad}"
        return None
    if isinstance(obj, dict):
        for k, v in obj.items():
            bad = _has_non_finite(v)
            if bad is not None:
                return f".{k}{bad}" if bad.startswith("[") or bad.startswith(".") else f".{k}={bad}"
        return None
    return None


def _parse_int_seed(raw_seed) -> int | None:
    if raw_seed is None or isinstance(raw_seed, bool):
        return None
    if isinstance(raw_seed, int):
        return raw_seed
    if isinstance(raw_seed, str):
        s = raw_seed.strip()
        if not s:
            return None
        try:
            return int(s)
        except ValueError:
            return None
    return None


def verify_sample_dir(sample_dir: str, diagnosis_md: str = DEFAULT_DIAGNOSIS_MD, allow_empty: bool = False) -> Tuple[int, Dict]:
    forbidden = build_forbidden_seeds(diagnosis_md)
    root = Path(sample_dir)
    if not root.is_dir():
        print(f"[FAIL] Sample directory does not exist: {sample_dir}", file=sys.stderr)
        return 2, {}

    files = sorted(root.rglob("samples_*.jsonl"))
    if not files:
        print(f"[FAIL] No samples_*.jsonl files found under: {sample_dir}", file=sys.stderr)
        return 2, {}

    total_samples = 0
    battles: Dict[str, int] = {}
    phase_counts: Counter = Counter()
    act_counts: Counter = Counter()
    seed_counts: Counter = Counter()
    room_counts: Counter = Counter()
    sum_rem_turns = 0.0
    sum_hp_loss_rem = 0.0
    violations: List[str] = []
    schema_errors: List[str] = []

    for fp in files:
        with fp.open("r", encoding="utf-8", errors="strict") as fh:
            for lineno, line in enumerate(fh, start=1):
                line = line.strip()
                if not line:
                    continue
                try:
                    rec = json.loads(line)
                except Exception as exc:
                    schema_errors.append(f"{fp.name}:{lineno}: invalid JSON: {exc}")
                    continue

                if not isinstance(rec, dict):
                    schema_errors.append(f"{fp.name}:{lineno}: record is not a JSON object")
                    continue

                # 1. Seed isolation hard assert
                seed_int = _parse_int_seed(rec.get("seed"))
                if seed_int is None:
                    violations.append(f"{fp.name}:{lineno}: missing/unparseable seed={rec.get('seed')!r}")
                    continue
                if seed_int in forbidden:
                    pool = "Clean60" if seed_int in CLEAN60_SEEDS else "Lockbox60"
                    violations.append(f"{fp.name}:{lineno}: FORBIDDEN seed={seed_int} ({pool})")
                    continue

                # 2. Schema & numerical validity checks
                if rec.get("schema_ver") != 1:
                    schema_errors.append(f"{fp.name}:{lineno}: schema_ver={rec.get('schema_ver')!r} != 1")
                nnue = rec.get("nnue56")
                if not isinstance(nnue, list) or len(nnue) != 56:
                    nlen = len(nnue) if isinstance(nnue, list) else type(nnue).__name__
                    schema_errors.append(f"{fp.name}:{lineno}: nnue56 invalid len={nlen}")
                non_fin = _has_non_finite(rec)
                if non_fin is not None:
                    schema_errors.append(f"{fp.name}:{lineno}: non-finite value {non_fin}")
                party_size = rec.get("party_size")
                if not isinstance(party_size, int) or isinstance(party_size, bool) or party_size < 2:
                    schema_errors.append(f"{fp.name}:{lineno}: party_size={party_size!r} < 2")
                fight_won = rec.get("fight_won")
                if fight_won not in (0, 1) or isinstance(fight_won, bool):
                    schema_errors.append(f"{fp.name}:{lineno}: fight_won={fight_won!r} not in (0, 1)")
                rem_turns = rec.get("remaining_turns")
                if not isinstance(rem_turns, (int, float)) or isinstance(rem_turns, bool) or rem_turns < 0:
                    schema_errors.append(f"{fp.name}:{lineno}: remaining_turns={rem_turns!r} < 0")
                allies = rec.get("allies")
                if not isinstance(allies, list) or len(allies) == 0:
                    schema_errors.append(f"{fp.name}:{lineno}: allies is empty or not a list")
                hp_loss_rem = rec.get("team_hp_loss_remaining", 0)
                if not isinstance(hp_loss_rem, (int, float)) or isinstance(hp_loss_rem, bool):
                    schema_errors.append(f"{fp.name}:{lineno}: team_hp_loss_remaining={hp_loss_rem!r} not numeric")
                    hp_loss_rem = 0

                if len(schema_errors) > 50:
                    break

                total_samples += 1
                bid = f"{seed_int}:{rec.get('battle_id', '')}"
                if bid not in battles and fight_won in (0, 1):
                    battles[bid] = int(fight_won)
                phase_counts[str(rec.get("phase", "?"))] += 1
                act_counts[int(rec.get("act", 0) or 0)] += 1
                seed_counts[seed_int] += 1
                room_counts[str(rec.get("room_type", "?"))] += 1
                if isinstance(rem_turns, (int, float)) and not isinstance(rem_turns, bool):
                    sum_rem_turns += float(rem_turns)
                sum_hp_loss_rem += float(hp_loss_rem)

    summary = {
        "files": len(files),
        "battles": len(battles),
        "samples": total_samples,
        "phase_counts": dict(phase_counts),
        "win_battles": sum(1 for v in battles.values() if v == 1),
        "lose_battles": sum(1 for v in battles.values() if v == 0),
        "act_counts": dict(sorted(act_counts.items())),
        "room_counts": dict(room_counts),
        "seeds": dict(sorted(seed_counts.items())),
        "mean_remaining_turns": (sum_rem_turns / total_samples) if total_samples > 0 else 0.0,
        "mean_team_hp_loss_remaining": (sum_hp_loss_rem / total_samples) if total_samples > 0 else 0.0,
        "forbidden_size": len(forbidden),
        "violations": violations,
        "schema_errors": schema_errors,
    }

    if violations:
        print(f"[FAIL] SEED ISOLATION VIOLATION ({len(violations)} hits; FORBIDDEN_SEEDS={len(forbidden)}):", file=sys.stderr)
        for v in violations[:25]:
            print(f"  - {v}", file=sys.stderr)
        return 1, summary

    if schema_errors:
        print(f"[FAIL] SCHEMA/QUALITY ERRORS ({len(schema_errors)} hits):", file=sys.stderr)
        for e in schema_errors[:25]:
            print(f"  - {e}", file=sys.stderr)
        return 1, summary

    if total_samples == 0 and not allow_empty:
        print(f"[FAIL] Zero valid samples found under: {sample_dir}", file=sys.stderr)
        return 1, summary

    n_b = summary["battles"]
    win_b = summary["win_battles"]
    lose_b = summary["lose_battles"]
    win_pct = (100.0 * win_b / n_b) if n_b > 0 else 0.0
    lose_pct = (100.0 * lose_b / n_b) if n_b > 0 else 0.0

    print(f"[PASS] Seed isolation verified (FORBIDDEN_SEEDS={len(forbidden)}, 0 leaks, 0 schema errors)")
    print(f"  files:                  {summary['files']}")
    print(f"  battles:                {n_b} (win={win_b} [{win_pct:.1f}%], lose={lose_b} [{lose_pct:.1f}%])")
    print(f"  samples:                {total_samples}")
    print(f"  phase actor_turn_end:   {phase_counts.get('actor_turn_end', 0)}")
    print(f"  phase round_end:        {phase_counts.get('round_end', 0)}")
    print(f"  act distribution:       {dict(sorted(act_counts.items()))}")
    print(f"  room_type distribution: {dict(room_counts)}")
    print(f"  seeds ({len(seed_counts)}):            {dict(sorted(seed_counts.items()))}")
    print(f"  mean remaining_turns:   {summary['mean_remaining_turns']:.3f}")
    print(f"  mean team_hp_loss_rem:  {summary['mean_team_hp_loss_remaining']:.3f}")
    return 0, summary


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="Verify v1.6.0 4P combat sample seed isolation and schema quality.")
    ap.add_argument("--dir", required=True, help="Directory containing samples_*.jsonl files")
    ap.add_argument("--diagnosis-md", default=DEFAULT_DIAGNOSIS_MD, help="Path to v14_diagnosis.md for Lockbox60 extraction")
    ap.add_argument("--allow-empty", action="store_true", help="Allow 0 samples without failing")
    args = ap.parse_args(argv)
    rc, _ = verify_sample_dir(args.dir, diagnosis_md=args.diagnosis_md, allow_empty=args.allow_empty)
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
