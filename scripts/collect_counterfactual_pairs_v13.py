#!/usr/bin/env python3
"""
AiTeammate v1.3.0 Phase 2: Counterfactual Pairwise Rollout Dataset Generator.

Two-stage decoupled, resumable pipeline reusing headless_climb_runner.py & run_ab_weights_v13.py:
  - Stage A (Baseline Scan):
      Runs 1 headless 4P Act 2 combat per snapshot without AITEAMMATE_FORCE_BRANCH,
      flushing results to scratch/exp_v13/phase2/baseline_cache.jsonl.
      Applies stomp throttling (team_hp_loss == 0 and turns <= 2 and win) <= 15%.
  - Stage B (Parallel Counterfactual Expansion):
      Selects dynamic per-snapshot expansion budgets (1/2/4/6 by baseline HP loss,
      deaths, or defeat) using real (turn, actor_net_id, decision_seq) from baseline
      trace, tightening rank1 margin_top1_top2 <= 15.0 and rank2 real score gap
      (base_score_a - base_score_b) <= 15.0 via AITEAMMATE_FORCE_BRANCH=turn:actor:seq:rank
      across 4 isolated workers. Idempotently deduplicates on
      (snapshot_id, decision_id, cand_rank_b), flushes every completed rollout
      immediately to raw_rollouts.jsonl, and writes filtered pairs (abs(delta_cost) > 1)
      to clean_pairs_v13.jsonl and pairs_v13.jsonl.
"""

from __future__ import annotations

import argparse
import collections
import glob
import json
import math
import os
import re
import shutil
import subprocess
import sys
import time
import types
import zlib
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Set, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

import headless_climb_runner as hcr  # noqa: E402
import run_ab_weights_v13 as ab  # noqa: E402
import collect_train_snapshots_v13 as step1  # noqa: E402
import verify_v16_sample_isolation as iso  # noqa: E402

DEFAULT_SNAPSHOT_DIR = r"F:\dev\AiTeammate\scratch\exp_v13\train_snapshots_act2"
DEFAULT_OUT_DIR = r"F:\dev\AiTeammate\scratch\exp_v13\phase2"
DEFAULT_FULL_OUT_DIR = r"F:\dev\AiTeammate\scratch\exp_v13\phase2_full"
DEFAULT_EXPECTED_CAND_DIM = 47
DEFAULT_EXPECTED_SCHEMA = "postsim_v2"

COST_DEAD_ALLY_WEIGHT = 40.0
COST_DEFEAT_PENALTY = 150.0
CLEAN_DELTA_COST_MIN = 1.0
STOMP_MAX_RATIO = 0.15
DEFAULT_MARGIN_MAX = 15.0
RANK2_BASE_SCORE_GAP_MAX = 15.0

# PostSimCandidateFeatures5_313.cs exact feature indices (39-dim cf)
CF_IDX_POST_BLOCK = 0
CF_IDX_SELF_NET_LOSS = 4
CF_IDX_STR_DELTA = 7
CF_IDX_DEX_DELTA = 8
CF_IDX_FOC_DELTA = 9
CF_IDX_POWER_INVEST = 14
CF_IDX_NEXT_TURN_BLOCK = 15
CF_IDX_POTIONS_USED = 18
CF_IDX_OVERBLOCK = 20
CF_IDX_BOARD_CLEARED = 21
CF_IDX_REM_ENEMIES_ALIVE = 22
CF_IDX_REM_TOTAL_HP = 23
CF_IDX_REM_MIN_HP = 24
CF_IDX_ENEMY_DMG_TOTAL = 26
CF_IDX_KILLS = 27
CF_IDX_ADDED_VULN = 28
CF_IDX_ADDED_WEAK = 29
CF_IDX_ADDED_POISON = 30
CF_IDX_ADDED_DOOM = 31
CF_IDX_STUNNED_CNT = 32
CF_IDX_REM_INCOMING_RAW = 33
CF_IDX_ALLY_MAX_NET_LOSS = 34
CF_IDX_ALLY_LETHAL_ANY = 35
CF_IDX_ALLY_MEAN_BLOCK = 36
CF_IDX_TEAM_BLOCK_GAINED = 37
CF_IDX_SHARED_DEBUFF_BURST = 38

_TACTICAL_CF_WEIGHTS: Tuple[Tuple[int, float], ...] = (
    # Block / survival / coop protection
    (CF_IDX_POST_BLOCK, 1.8),
    (CF_IDX_SELF_NET_LOSS, 2.4),
    (CF_IDX_NEXT_TURN_BLOCK, 1.0),
    (CF_IDX_OVERBLOCK, 0.5),
    (CF_IDX_REM_INCOMING_RAW, 1.8),
    (CF_IDX_ALLY_MAX_NET_LOSS, 2.0),
    (CF_IDX_ALLY_LETHAL_ANY, 3.0),
    (CF_IDX_ALLY_MEAN_BLOCK, 1.2),
    (CF_IDX_TEAM_BLOCK_GAINED, 1.6),
    # Kills / damage / target focus
    (CF_IDX_BOARD_CLEARED, 2.5),
    (CF_IDX_REM_ENEMIES_ALIVE, 2.0),
    (CF_IDX_REM_TOTAL_HP, 0.8),
    (CF_IDX_REM_MIN_HP, 1.2),
    (CF_IDX_ENEMY_DMG_TOTAL, 1.4),
    (CF_IDX_KILLS, 2.5),
    # Debuffs / stun / scaling / potions
    (CF_IDX_ADDED_VULN, 1.5),
    (CF_IDX_ADDED_WEAK, 1.5),
    (CF_IDX_ADDED_POISON, 1.2),
    (CF_IDX_ADDED_DOOM, 1.2),
    (CF_IDX_STUNNED_CNT, 2.0),
    (CF_IDX_POWER_INVEST, 1.2),
    (CF_IDX_STR_DELTA, 1.0),
    (CF_IDX_DEX_DELTA, 1.0),
    (CF_IDX_FOC_DELTA, 1.0),
    (CF_IDX_POTIONS_USED, 1.4),
    (CF_IDX_SHARED_DEBUFF_BURST, 1.2),
)

_CF_FORCED_RE = re.compile(
    r"\[AiTeammate\]\[Counterfactual\]\s+forced branch\s+"
    r"turn=(\d+)\s+actor=(\d+)\s+rank=(\d+)\s+chosen_steps=.*?seq=(\d+)"
)


def resolve_snapshot_dirs(snapshot_dir: str, snapshot_dirs: Optional[Sequence[str]] = None) -> List[Path]:
    """Parse --snapshot-dirs (supports multiple args and comma-separated entries) or fallback to --snapshot-dir."""
    raw_items: List[str] = []
    if snapshot_dirs:
        for item in snapshot_dirs:
            for part in str(item).split(","):
                p = part.strip()
                if p:
                    raw_items.append(p)
    if not raw_items and snapshot_dir:
        for part in str(snapshot_dir).split(","):
            p = part.strip()
            if p:
                raw_items.append(p)
    out: List[Path] = []
    seen: Set[str] = set()
    for p in raw_items:
        rp = Path(p).resolve()
        key = str(rp).lower()
        if key not in seen:
            seen.add(key)
            out.append(rp)
    return out


def _extract_snapshot_seed(snap_info: Dict[str, Any]) -> Optional[int]:
    """Extract integer seed from snapshot metadata, save file, or snap-<seed>-* folder name."""
    raw_seed = snap_info.get("seed")
    if isinstance(raw_seed, int) and not isinstance(raw_seed, bool):
        return raw_seed
    if isinstance(raw_seed, str) and raw_seed.strip().isdigit():
        return int(raw_seed.strip())
    snap_path = Path(str(snap_info.get("snapshot_dir", "")))
    mp = snap_path / "current_run_mp.save"
    if mp.is_file():
        try:
            data = json.loads(mp.read_text(encoding="utf-8", errors="replace"))
            for k in ("seed", "rng_seed", "run_seed"):
                v = data.get(k)
                if isinstance(v, int) and not isinstance(v, bool):
                    return v
                if isinstance(v, str) and v.strip().isdigit():
                    return int(v.strip())
        except Exception:
            pass
    m = re.search(r"(?:^|[_-])seed[_-]?(\d+)", snap_path.name, re.IGNORECASE)
    if m:
        return int(m.group(1))
    m2 = re.match(r"snap-(\d+)", snap_path.name, re.IGNORECASE)
    if m2:
        return int(m2.group(1))
    return None


def collect_and_validate_snapshots(
    dirs: Sequence[Path],
    party_size: int = 4,
    forbidden_seeds: Optional[Set[int]] = None,
) -> List[Dict[str, Any]]:
    """Merge snapshots across multiple directories, deduplicate, and hard-block FORBIDDEN_SEEDS."""
    if forbidden_seeds is None:
        forbidden_seeds = iso.build_forbidden_seeds()
    merged: List[Dict[str, Any]] = []
    seen_ids: Set[str] = set()
    seen_hashes: Set[str] = set()
    leaks: List[str] = []

    for d in dirs:
        if not d.is_dir():
            raise FileNotFoundError(f"Snapshot directory does not exist: {d}")
        valid_snaps, _ = step1.scan_valid_snapshots(d, party_size=party_size)
        for s in valid_snaps:
            sid = str(s.get("snapshot_id") or "")
            if not sid:
                continue
            seed_val = _extract_snapshot_seed(s)
            if seed_val is not None and seed_val in forbidden_seeds:
                leaks.append(f"{sid} (seed={seed_val}, dir={d})")
                continue
            save_hash = str(s.get("save_sha256") or "")
            if not save_hash:
                mp = Path(str(s.get("snapshot_dir", ""))) / "current_run_mp.save"
                if mp.is_file():
                    save_hash = step1.sha256_file(mp)
            if sid in seen_ids or (save_hash and save_hash in seen_hashes):
                continue
            seen_ids.add(sid)
            if save_hash:
                seen_hashes.add(save_hash)
            merged.append(s)

    if leaks:
        raise ValueError(
            f"FORBIDDEN_SEEDS leak detected ({len(leaks)} snapshot(s)): " + "; ".join(leaks[:10])
        )
    return merged


def validate_baseline_cache_schema(
    cache_path: Path,
    expected_schema: str = DEFAULT_EXPECTED_SCHEMA,
    expected_cand_dim: int = DEFAULT_EXPECTED_CAND_DIM,
) -> None:
    """Refuse to mix an existing postsim_v1/mismatched baseline_cache.jsonl with a new schema."""
    if not cache_path.is_file():
        return
    for idx, rec in enumerate(read_jsonl_records(cache_path)):
        rec_schema = rec.get("schema_ver")
        if rec_schema is not None and str(rec_schema) != expected_schema:
            raise ValueError(
                f"Incompatible baseline_cache.jsonl at {cache_path} (row {idx}: schema_ver={rec_schema!r}, "
                f"expected={expected_schema!r}). Please use a fresh --out-dir to avoid mixing postsim_v1 and postsim_v2."
            )
        branches = rec.get("selected_branches") or []
        for b in branches:
            cf_a = b.get("cf_a")
            if isinstance(cf_a, list) and len(cf_a) != expected_cand_dim:
                raise ValueError(
                    f"Incompatible baseline_cache.jsonl at {cache_path} (row {idx}: len(cf_a)={len(cf_a)}, "
                    f"expected={expected_cand_dim}). Please use a fresh --out-dir to avoid mixing postsim_v1 and postsim_v2."
                )
            for exp in b.get("expansions") or []:
                cf_b = exp.get("cf_b")
                if isinstance(cf_b, list) and len(cf_b) != expected_cand_dim:
                    raise ValueError(
                        f"Incompatible baseline_cache.jsonl at {cache_path} (row {idx}: len(cf_b)={len(cf_b)}, "
                        f"expected={expected_cand_dim}). Please use a fresh --out-dir to avoid mixing postsim_v1 and postsim_v2."
                    )


def deterministic_snapshot_seed(snapshot_id: str, base: int = 10000) -> int:
    """Derive a stable deterministic seed from snapshot_id."""
    return int(base) + (zlib.crc32(snapshot_id.encode("utf-8")) % 900000)


def compute_team_cost(team_hp_loss: float, dead_allies: int, defeat: bool) -> float:
    """Unified 4P terminal cost: team_hp_loss + 40 * dead_allies + 150 * (1 if defeat else 0)."""
    return float(team_hp_loss) + COST_DEAD_ALLY_WEIGHT * int(dead_allies) + (COST_DEFEAT_PENALTY if defeat else 0.0)


def filter_clean_pair(rec: Dict[str, Any], min_abs_delta_cost: float = CLEAN_DELTA_COST_MIN) -> bool:
    """Return True if rollout record satisfies forced_hit_count==1 and abs(delta_cost) > min_abs_delta_cost."""
    if int(rec.get("forced_hit_count", 0)) != 1:
        return False
    return abs(float(rec.get("delta_cost", 0.0))) > float(min_abs_delta_cost)


def append_jsonl_flush(path: Path, rec: Dict[str, Any]) -> None:
    """Append a single UTF-8 JSONL record and immediately flush + fsync to disk."""
    path.parent.mkdir(parents=True, exist_ok=True)
    line = json.dumps(rec, ensure_ascii=False, separators=(",", ":"))
    with open(path, "a", encoding="utf-8") as fh:
        fh.write(line + "\n")
        fh.flush()
        try:
            os.fsync(fh.fileno())
        except OSError:
            pass


def read_jsonl_records(path: Path) -> List[Dict[str, Any]]:
    records: List[Dict[str, Any]] = []
    if not path.is_file():
        return records
    with open(path, "r", encoding="utf-8", errors="replace") as fh:
        for raw in fh:
            line = raw.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
                if isinstance(obj, dict):
                    records.append(obj)
            except ValueError:
                continue
    return records


def load_completed_pair_keys(paths: Sequence[Path]) -> Set[Tuple[str, str, int]]:
    """Load unique primary keys (snapshot_id, decision_id, cand_rank_b) for idempotent resume."""
    keys: Set[Tuple[str, str, int]] = set()
    for p in paths:
        for rec in read_jsonl_records(p):
            sid = rec.get("snapshot_id")
            did = rec.get("decision_id")
            rank_b = rec.get("cand_rank_b")
            if sid and did and rank_b is not None:
                try:
                    keys.add((str(sid), str(did), int(rank_b)))
                except (TypeError, ValueError):
                    continue
    return keys


def _strip_step_target(step_tok: str) -> str:
    return step_tok.split("@", 1)[0] if "@" in step_tok else step_tok


def _is_basic_filler_card(step_tok: str) -> bool:
    base = _strip_step_target(step_tok).upper()
    return base.startswith("STRIKE_") or base.startswith("DEFEND_")


def _has_target_switch(steps_a: Sequence[str], steps_b: Sequence[str]) -> bool:
    """Detect whether two candidate sequences differ in @tgt target assignment."""
    if not steps_a or not steps_b:
        return False
    s0_a, s0_b = steps_a[0], steps_b[0]
    if "@" in s0_a and "@" in s0_b and _strip_step_target(s0_a) == _strip_step_target(s0_b) and s0_a != s0_b:
        return True
    tgts_a = sorted((_strip_step_target(s), s.split("@", 1)[1]) for s in steps_a if "@" in s)
    tgts_b = sorted((_strip_step_target(s), s.split("@", 1)[1]) for s in steps_b if "@" in s)
    bases_a = sorted(_strip_step_target(s) for s in steps_a)
    bases_b = sorted(_strip_step_target(s) for s in steps_b)
    return bases_a == bases_b and tgts_a != tgts_b


def compute_cf_l1_diff(cf_a: Sequence[float], cf_b: Sequence[float]) -> float:
    return float(sum(abs(float(a) - float(b)) for a, b in zip(cf_a, cf_b)))


def compute_tactical_cf_diff(cf_a: Sequence[float], cf_b: Sequence[float]) -> float:
    score = 0.0
    n = min(len(cf_a), len(cf_b))
    for idx, w in _TACTICAL_CF_WEIGHTS:
        if idx < n:
            score += w * abs(float(cf_a[idx]) - float(cf_b[idx]))
    return score


def compute_branch_priority_score(
    turn: int,
    margin: float,
    steps_a: Sequence[str],
    steps_b: Sequence[str],
    cf_a: Sequence[float],
    cf_b: Sequence[float],
    actor_net_incoming: float = 0.0,
    max_ally_net_incoming: float = 0.0,
) -> Dict[str, float]:
    """Score a candidate branch point for high-leverage counterfactual expansion."""
    # 1. Early-turn weight (turns 1..3 prioritized)
    if turn == 1:
        turn_w = 3.0
    elif turn == 2:
        turn_w = 2.2
    elif turn == 3:
        turn_w = 1.5
    else:
        turn_w = max(0.2, 1.0 - 0.15 * float(turn - 3))

    # 2. High unblocked incoming damage context
    self_net_cf = max(float(cf_a[CF_IDX_SELF_NET_LOSS]), float(cf_b[CF_IDX_SELF_NET_LOSS])) if len(cf_a) > CF_IDX_SELF_NET_LOSS else 0.0
    ally_net_cf = max(float(cf_a[CF_IDX_ALLY_MAX_NET_LOSS]), float(cf_b[CF_IDX_ALLY_MAX_NET_LOSS])) if len(cf_a) > CF_IDX_ALLY_MAX_NET_LOSS else 0.0
    lethal_cf = max(float(cf_a[CF_IDX_ALLY_LETHAL_ANY]), float(cf_b[CF_IDX_ALLY_LETHAL_ANY])) if len(cf_a) > CF_IDX_ALLY_LETHAL_ANY else 0.0
    dmg_w = min(
        5.0,
        (max(0.0, float(actor_net_incoming)) / 18.0)
        + (max(0.0, float(max_ally_net_incoming)) / 24.0)
        + 1.5 * self_net_cf
        + 1.2 * ally_net_cf
        + 2.0 * lethal_cf,
    )

    # 3. Tactical cf divergence + target switching
    tactical_diff = compute_tactical_cf_diff(cf_a, cf_b)
    target_switch_bonus = 1.5 if _has_target_switch(steps_a, steps_b) else 0.0

    # Down-weight pure reordering or homogeneous filler swaps
    bases_a = sorted(_strip_step_target(s) for s in steps_a)
    bases_b = sorted(_strip_step_target(s) for s in steps_b)
    swap_penalty = 0.0
    if bases_a == bases_b and not _has_target_switch(steps_a, steps_b) and tactical_diff < 0.25:
        swap_penalty = 3.0
    elif (
        steps_a
        and steps_b
        and _is_basic_filler_card(steps_a[0])
        and _is_basic_filler_card(steps_b[0])
        and tactical_diff < 0.15
    ):
        swap_penalty = 2.0

    # 4. Narrow margin bonus (closer to 0 = higher priority)
    narrow_w = 1.5 * max(0.0, 1.0 - min(max(0.0, float(margin)), DEFAULT_MARGIN_MAX) / DEFAULT_MARGIN_MAX)

    total = turn_w + dmg_w + tactical_diff + target_switch_bonus + narrow_w - swap_penalty
    return {
        "total": round(total, 4),
        "turn_w": round(turn_w, 4),
        "dmg_w": round(dmg_w, 4),
        "tactical_diff": round(tactical_diff, 4),
        "target_switch_bonus": round(target_switch_bonus, 4),
        "narrow_w": round(narrow_w, 4),
        "swap_penalty": round(swap_penalty, 4),
    }


def _resolve_pre_score_candidates(cands: List[Dict[str, Any]]) -> List[Dict[str, Any]]:
    """Order candidates identically to SelectTopKDiverseCandidates (by pre_total_score desc)."""
    if all("pre_total_score" in c for c in cands):
        return sorted(cands, key=lambda c: float(c["pre_total_score"]), reverse=True)
    return sorted(cands, key=lambda c: int(c.get("rank", 999)))


def parse_trace_summary(trace_path: Path) -> Dict[str, Any]:
    """Parse battle_start, battle_end, and turn incoming damage context from a battle-*.jsonl trace."""
    start_players: List[Dict[str, Any]] = []
    battle_end: Optional[Dict[str, Any]] = None
    beam_events: List[Tuple[Dict[str, Any], float, float]] = []
    last_turn_ctx: Dict[Tuple[int, int], Tuple[float, float]] = {}

    with open(trace_path, "r", encoding="utf-8", errors="replace") as fh:
        for raw in fh:
            line = raw.strip()
            if not line:
                continue
            try:
                ev = json.loads(line)
            except ValueError:
                continue
            if not isinstance(ev, dict):
                continue
            kind = ev.get("ev")
            if kind == "battle_start":
                start_players = list(ev.get("players") or [])
            elif kind == "turn_start":
                turn = int(ev.get("turn", 0) or 0)
                actor_label = str(ev.get("actor") or "")
                players_st = ev.get("players") or []
                actor_net_inc = 0.0
                max_ally_inc = 0.0
                target_nid = 0
                for idx_p, p in enumerate(players_st):
                    if not isinstance(p, dict):
                        continue
                    inc = float(p.get("net_incoming_dmg", 0.0) or 0.0)
                    p_label = str(p.get("actor") or "")
                    if p_label == actor_label:
                        actor_net_inc = inc
                        if idx_p < len(start_players) and isinstance(start_players[idx_p], dict):
                            target_nid = int(start_players[idx_p].get("net_id", idx_p + 1) or (idx_p + 1))
                        else:
                            target_nid = idx_p + 1
                    else:
                        max_ally_inc = max(max_ally_inc, inc)
                if turn > 0 and target_nid > 0:
                    last_turn_ctx[(turn, target_nid)] = (actor_net_inc, max_ally_inc)
            elif kind == "beam_candidates":
                t = int(ev.get("turn", 0) or 0)
                aid = int(ev.get("actor_net_id", 0) or 0)
                a_inc, ally_inc = last_turn_ctx.get((t, aid), (0.0, 0.0))
                beam_events.append((ev, a_inc, ally_inc))
            elif kind == "battle_end":
                battle_end = ev

    if not start_players or battle_end is None:
        return {
            "valid": False,
            "error": "missing_battle_start_or_end",
            "beam_events": beam_events,
        }

    # Map actor label ("P1".."P4") <-> net_id & start HP
    start_by_actor: Dict[str, Dict[str, Any]] = {}
    net_id_to_actor: Dict[int, str] = {}
    start_total_hp = 0
    for idx_p, p in enumerate(start_players):
        if not isinstance(p, dict):
            continue
        label = str(p.get("actor") or f"P{idx_p + 1}")
        nid = int(p.get("net_id", idx_p + 1) or (idx_p + 1))
        hp = int(p.get("hp", 0) or 0)
        start_by_actor[label] = {"net_id": nid, "hp": hp, "max_hp": int(p.get("max_hp", 0) or 0)}
        net_id_to_actor[nid] = label
        start_total_hp += max(0, hp)

    final_players = list(battle_end.get("final_players") or [])
    final_total_hp = 0
    dead_allies = 0
    per_actor_hp_loss: Dict[str, int] = {}
    for fp in final_players:
        if not isinstance(fp, dict):
            continue
        label = str(fp.get("actor") or "")
        f_hp = max(0, int(fp.get("hp", 0) or 0))
        final_total_hp += f_hp
        if f_hp <= 0:
            dead_allies += 1
        s_hp = int(start_by_actor.get(label, {}).get("hp", f_hp))
        loss = max(0, s_hp - f_hp)
        per_actor_hp_loss[label] = loss
        if label in start_by_actor:
            nid = start_by_actor[label]["net_id"]
            per_actor_hp_loss[str(nid)] = loss

    team_hp_loss = max(0, start_total_hp - final_total_hp)
    res_str = str(battle_end.get("result") or "").lower()
    if res_str not in ("win", "lose"):
        return {
            "valid": False,
            "error": f"non_terminal_battle_result:{res_str}",
            "beam_events": beam_events,
        }
    win = res_str == "win"
    turns = int(battle_end.get("turns", 0) or 0)

    return {
        "valid": True,
        "battle_id": battle_end.get("battle_id"),
        "win": win,
        "result": res_str,
        "turns": turns,
        "team_hp_loss": team_hp_loss,
        "dead_allies": dead_allies,
        "per_actor_hp_loss": per_actor_hp_loss,
        "net_id_to_actor": net_id_to_actor,
        "beam_events": beam_events,
        "is_stomp": (team_hp_loss == 0 and turns <= 2 and win),
    }


def compute_snapshot_branch_budget(trace_info: Dict[str, Any]) -> Tuple[int, bool]:
    """Allocate per-snapshot expansion budget and rank2 eligibility by baseline combat pressure.

    Returns (max_expansions, allow_rank2_fallback):
      - team_hp_loss >= 25 or dead_allies > 0 or defeat -> (6, True)
      - team_hp_loss == 0 and turns <= 2               -> (1, False)
      - team_hp_loss <= 10                             -> (2, False)
      - 10 < team_hp_loss < 25                         -> (4, True)
    """
    if "team_hp_loss" not in trace_info:
        return (4, True)

    hp_loss = int(trace_info.get("team_hp_loss", 0) or 0)
    turns = int(trace_info.get("turns", 0) or 0)
    dead_allies = int(trace_info.get("dead_allies", 0) or 0)
    win = bool(trace_info.get("win", True))

    if dead_allies > 0 or (not win) or hp_loss >= 25:
        return (6, True)
    if hp_loss == 0 and turns <= 2:
        return (1, False)
    if hp_loss <= 10:
        return (2, False)
    return (4, True)


def select_branch_candidates_from_trace(
    trace_info: Dict[str, Any],
    max_branches: Optional[int] = None,
    margin_max: float = DEFAULT_MARGIN_MAX,
    require_first_step_diff: bool = True,
    expected_cand_dim: int = DEFAULT_EXPECTED_CAND_DIM,
    expected_schema: str = DEFAULT_EXPECTED_SCHEMA,
) -> List[Dict[str, Any]]:
    """Filter & prioritize high-leverage branch decisions from a parsed baseline trace."""
    dyn_budget, allow_rank2 = compute_snapshot_branch_budget(trace_info)
    budget = dyn_budget if max_branches is None else int(max_branches)
    if budget <= 0:
        return []

    beam_events = trace_info.get("beam_events") or []
    scored_points: List[Dict[str, Any]] = []

    for ev, a_inc, ally_inc in beam_events:
        turn = ev.get("turn")
        actor_net_id = ev.get("actor_net_id")
        decision_seq = ev.get("decision_seq")
        decision_id = ev.get("decision_id")
        if (
            not isinstance(turn, int)
            or turn < 1
            or not isinstance(actor_net_id, int)
            or actor_net_id < 1
            or not isinstance(decision_seq, int)
            or decision_seq < 0
            or not isinstance(decision_id, str)
            or not decision_id
        ):
            continue

        margin = float(ev.get("margin_top1_top2", 0.0) or 0.0)
        if not (0.0 < margin <= float(margin_max)):
            continue

        ctx_f = ev.get("ctx_f")
        if not isinstance(ctx_f, list) or len(ctx_f) != 12:
            continue

        cands = ev.get("candidates")
        if not isinstance(cands, list) or len(cands) < 2:
            continue

        # Baseline chosen candidate & pre_total_score ordering matching C# TryMatchAndSelectCounterfactualBranch
        chosen_rank = int(ev.get("chosen_rank", 0) or 0)
        rank0 = next((c for c in cands if c.get("rank") == chosen_rank), cands[0])
        by_pre = _resolve_pre_score_candidates(cands)
        if len(by_pre) < 2:
            continue
        rank1 = by_pre[1]

        ev_schema = ev.get("schema_ver")
        if expected_schema and ev_schema is not None and str(ev_schema) != expected_schema:
            continue

        cf0 = rank0.get("cf")
        cf1 = rank1.get("cf")
        if (
            not isinstance(cf0, list)
            or len(cf0) != expected_cand_dim
            or not isinstance(cf1, list)
            or len(cf1) != expected_cand_dim
        ):
            continue

        # Exclude already-lethal boardCleared rank0 decisions
        if float(cf0[CF_IDX_BOARD_CLEARED]) >= 0.5:
            continue

        steps0 = list(rank0.get("steps") or [])
        steps1 = list(rank1.get("steps") or [])
        if not steps0 or not steps1 or steps0 == steps1:
            continue
        if require_first_step_diff and steps0[0] == steps1[0]:
            continue

        prio = compute_branch_priority_score(
            turn=turn,
            margin=margin,
            steps_a=steps0,
            steps_b=steps1,
            cf_a=cf0,
            cf_b=cf1,
            actor_net_incoming=a_inc,
            max_ally_net_incoming=ally_inc,
        )

        base_score_a = float(rank0.get("base_score", 0.0) or 0.0)
        base_score_b1 = float(rank1.get("base_score", 0.0) or 0.0)
        expansions: List[Dict[str, Any]] = [
            {
                "cand_rank_b": 1,
                "steps_b": steps1,
                "base_score_b": base_score_b1,
                "pair_score_gap": round(base_score_a - base_score_b1, 4),
                "cf_b": [float(x) for x in cf1],
                "cf_l1_diff": round(compute_cf_l1_diff(cf0, cf1), 6),
            }
        ]

        # Prepare optional candRank=2 fallback (used only when distinct rank1 decision points < budget)
        rank2_candidate: Optional[Dict[str, Any]] = None
        if allow_rank2 and len(by_pre) >= 3:
            rank2 = by_pre[2]
            cf2 = rank2.get("cf")
            steps2 = list(rank2.get("steps") or [])
            if isinstance(cf2, list) and len(cf2) == expected_cand_dim and steps2 and steps2 != steps0:
                margin_02 = float(rank0.get("final_score", 0.0) or 0.0) - float(rank2.get("final_score", 0.0) or 0.0)
                base_score_b2 = float(rank2.get("base_score", 0.0) or 0.0)
                score_gap_02 = base_score_a - base_score_b2
                first_diff_ok = (not require_first_step_diff) or (steps2[0] != steps0[0])
                distinct_from_r1 = (
                    steps2 != steps1
                    and steps2[0] != steps1[0]
                    and (compute_tactical_cf_diff(cf1, cf2) >= 0.10 or compute_cf_l1_diff(cf1, cf2) >= 0.15)
                )
                if (
                    0.0 < margin_02 <= float(margin_max)
                    and score_gap_02 <= RANK2_BASE_SCORE_GAP_MAX
                    and first_diff_ok
                    and distinct_from_r1
                ):
                    rank2_candidate = {
                        "cand_rank_b": 2,
                        "steps_b": steps2,
                        "base_score_b": base_score_b2,
                        "pair_score_gap": round(score_gap_02, 4),
                        "cf_b": [float(x) for x in cf2],
                        "cf_l1_diff": round(compute_cf_l1_diff(cf0, cf2), 6),
                    }

        scored_points.append(
            {
                "decision_id": decision_id,
                "turn": turn,
                "actor_net_id": actor_net_id,
                "decision_seq": decision_seq,
                "actor_char": ev.get("actor_char") or "UNKNOWN",
                "margin": round(margin, 4),
                "ctx_f": [float(x) for x in ctx_f],
                "steps_a": steps0,
                "base_score_a": base_score_a,
                "cf_a": [float(x) for x in cf0],
                "priority_score": prio["total"],
                "priority_breakdown": prio,
                "expansions": expansions,
                "_rank2_candidate": rank2_candidate,
            }
        )

    if not scored_points:
        return []

    # Greedy diversity-aware selection spreading across turns and actors (rank1 first)
    remaining = list(scored_points)
    selected: List[Dict[str, Any]] = []
    seen_turns: Set[int] = set()
    seen_actors: Set[int] = set()
    seen_pairs: Set[Tuple[int, int]] = set()

    while remaining and len(selected) < budget:
        best_idx = 0
        best_val = -1e18
        for idx, pt in enumerate(remaining):
            t = int(pt["turn"])
            a = int(pt["actor_net_id"])
            div = 0.0
            if t not in seen_turns:
                div += 1.5
            if a not in seen_actors:
                div += 1.5
            if (t, a) in seen_pairs:
                div -= 2.0
            val = float(pt["priority_score"]) + div
            if val > best_val:
                best_val = val
                best_idx = idx
        chosen = remaining.pop(best_idx)
        selected.append(chosen)
        seen_turns.add(int(chosen["turn"]))
        seen_actors.add(int(chosen["actor_net_id"]))
        seen_pairs.add((int(chosen["turn"]), int(chosen["actor_net_id"])))

    # Fallback: supplement rank2 only if distinct rank1 decision points < budget and allow_rank2 is True
    total_expansions = sum(len(pt["expansions"]) for pt in selected)
    if allow_rank2 and total_expansions < budget:
        for pt in selected:
            if total_expansions >= budget:
                break
            r2 = pt.get("_rank2_candidate")
            if r2 is not None:
                pt["expansions"].append(r2)
                total_expansions += 1

    for pt in selected:
        pt.pop("_rank2_candidate", None)

    return selected


def apply_stomp_throttle(
    baselines: List[Dict[str, Any]],
    max_stomp_ratio: float = STOMP_MAX_RATIO,
) -> Tuple[List[Dict[str, Any]], Dict[str, Any]]:
    """Keep all non-stomp baselines and cap stomp baselines at <= max_stomp_ratio of kept set."""
    non_stomp = [b for b in baselines if not b.get("is_stomp")]
    stomp = [b for b in baselines if b.get("is_stomp")]
    if not non_stomp:
        kept_stomp = stomp[:1] if stomp else []
    else:
        max_stomp = int(math.floor((float(max_stomp_ratio) / max(1e-9, 1.0 - float(max_stomp_ratio))) * len(non_stomp)))
        kept_stomp = stomp[: max(0, max_stomp)]

    kept_ids = {b["snapshot_id"] for b in non_stomp} | {b["snapshot_id"] for b in kept_stomp}
    kept_ordered = [b for b in baselines if b["snapshot_id"] in kept_ids]
    total_kept = len(kept_ordered)
    ratio = (len(kept_stomp) / float(total_kept)) if total_kept > 0 else 0.0
    stats = {
        "total_eligible": len(baselines),
        "non_stomp_count": len(non_stomp),
        "stomp_count": len(stomp),
        "kept_stomp_count": len(kept_stomp),
        "kept_total": total_kept,
        "kept_stomp_ratio": round(ratio, 4),
    }
    return kept_ordered, stats


def count_forced_branch_hits(log_path: Path, turn: int, actor_net_id: int, decision_seq: int, cand_rank: int) -> int:
    """Count exact [AiTeammate][Counterfactual] forced branch hits matching target decision."""
    if not log_path.is_file():
        return 0
    hits = 0
    with open(log_path, "r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            m = _CF_FORCED_RE.search(line)
            if not m:
                continue
            t, a, r, s = int(m.group(1)), int(m.group(2)), int(m.group(3)), int(m.group(4))
            if t == int(turn) and a == int(actor_net_id) and r == int(cand_rank) and s == int(decision_seq):
                hits += 1
    return hits


def build_pair_record(
    baseline: Dict[str, Any],
    branch: Dict[str, Any],
    exp: Dict[str, Any],
    cf_trace: Dict[str, Any],
    forced_hit_count: int,
    wall_sec: float,
) -> Dict[str, Any]:
    """Assemble the complete counterfactual pair record with required schema & derived costs."""
    assert forced_hit_count == 1, f"forced_hit_count must equal 1, got {forced_hit_count}"

    actor_net_id = int(branch["actor_net_id"])
    hp_loss_a = int(baseline["team_hp_loss"])
    hp_loss_b = int(cf_trace["team_hp_loss"])

    actor_hp_a = int((baseline.get("per_actor_hp_loss") or {}).get(str(actor_net_id), 0))
    actor_hp_b = int((cf_trace.get("per_actor_hp_loss") or {}).get(str(actor_net_id), 0))

    dead_a = int(baseline["dead_allies"])
    dead_b = int(cf_trace["dead_allies"])
    win_a = bool(baseline["win"])
    win_b = bool(cf_trace["win"])

    cost_a = compute_team_cost(hp_loss_a, dead_a, not win_a)
    cost_b = compute_team_cost(hp_loss_b, dead_b, not win_b)
    delta_cost = round(cost_b - cost_a, 4)

    base_score_a = float(branch["base_score_a"])
    base_score_b = float(exp["base_score_b"])

    return {
        "snapshot_id": baseline["snapshot_id"],
        "seed": int(baseline["seed"]),
        "decision_id": branch["decision_id"],
        "turn": int(branch["turn"]),
        "actor_net_id": actor_net_id,
        "decision_seq": int(branch["decision_seq"]),
        "actor_char": branch.get("actor_char") or "UNKNOWN",
        "cand_rank_a": 0,
        "cand_rank_b": int(exp["cand_rank_b"]),
        "steps_a": branch["steps_a"],
        "steps_b": exp["steps_b"],
        "base_score_a": base_score_a,
        "base_score_b": base_score_b,
        "pair_score_gap": round(base_score_a - base_score_b, 4),
        "margin": float(branch["margin"]),
        "ctx_f": branch["ctx_f"],
        "cf_a": branch["cf_a"],
        "cf_b": exp["cf_b"],
        "cf_l1_diff": float(exp["cf_l1_diff"]),
        "team_hp_loss_a": hp_loss_a,
        "team_hp_loss_b": hp_loss_b,
        "actor_hp_loss_a": actor_hp_a,
        "actor_hp_loss_b": actor_hp_b,
        "dead_allies_a": dead_a,
        "dead_allies_b": dead_b,
        "win_a": win_a,
        "win_b": win_b,
        "win_flip": (win_a != win_b),
        "delta_team_hp": hp_loss_b - hp_loss_a,
        "cost_a": round(cost_a, 4),
        "cost_b": round(cost_b, 4),
        "delta_cost": delta_cost,
        "forced_hit_count": int(forced_hit_count),
        "turns_a": int(baseline["turns"]),
        "turns_b": int(cf_trace["turns"]),
        "wall_sec": round(float(wall_sec), 2),
    }


def _kill_worker_tree(proc: Optional[subprocess.Popen], label: str) -> None:
    """Terminate worker process and kill any Windows descendant process tree."""
    if proc is None:
        return
    pid = getattr(proc, "pid", None)
    hcr.kill_process(proc, label)
    if sys.platform == "win32" and pid is not None and proc.poll() is None:
        try:
            subprocess.run(
                ["taskkill", "/F", "/T", "/PID", str(pid)],
                capture_output=True,
                timeout=10,
            )
        except Exception:
            pass


def _make_worker_slot(
    wid: str,
    workers_root: Path,
    real_appdata: str,
    real_saves_dir: Optional[str],
) -> Dict[str, Any]:
    w_dir = workers_root / wid
    w_dir.mkdir(parents=True, exist_ok=True)
    appdata_root = str(w_dir / "appdata")
    w_appdata, w_saves_dir = hcr.prepare_worker_appdata(real_appdata, appdata_root)
    trace_dir = w_dir / "traces"
    macro_dir = w_dir / "macro_traces"
    trace_dir.mkdir(parents=True, exist_ok=True)
    macro_dir.mkdir(parents=True, exist_ok=True)
    return {
        "worker_id": wid,
        "work_dir": w_dir,
        "summary_path": str(w_dir / "headless_runs.jsonl"),
        "trace_dir": trace_dir,
        "macro_dir": macro_dir,
        "log_path": w_dir / "attempt.log",
        "appdata": w_appdata,
        "saves_dir": w_saves_dir or real_saves_dir,
        "proc": None,
        "log_fh": None,
        "tailer": None,
        "out_tailer": None,
        "clock": None,
        "task": None,
        "start_mono": 0.0,
    }


def _close_slot_handles(slot: Dict[str, Any]) -> None:
    try:
        if slot.get("log_fh") is not None:
            slot["log_fh"].close()
    except Exception:
        pass
    slot["log_fh"] = None


def _clear_slot_task_artifacts(slot: Dict[str, Any]) -> None:
    for p in (Path(slot["summary_path"]), slot["log_path"]):
        if p.is_file():
            try:
                p.unlink()
            except OSError:
                pass
    for d in (slot["trace_dir"], slot["macro_dir"]):
        for f in d.glob("*.jsonl"):
            try:
                f.unlink()
            except OSError:
                pass


def _spawn_rollout_slot(
    slot: Dict[str, Any],
    task: Dict[str, Any],
    exe: str,
    sts2_root: str,
    args: argparse.Namespace,
    real_appdata: str,
) -> None:
    _close_slot_handles(slot)
    _clear_slot_task_artifacts(slot)

    wid = slot["worker_id"]
    lineup = list(task["lineup"])
    while len(lineup) < 4:
        lineup.append("RANDOM")

    eff_args = types.SimpleNamespace(
        runs=1,
        workers=1,
        timescale=float(args.timescale),
        p1=lineup[0],
        p2=lineup[1],
        p3=lineup[2],
        p4=lineup[3],
        party_size=4,
        stall_timeout=float(args.stall_timeout),
        max_wall_sec=float(args.max_wall_sec),
        max_floors=0,
        max_battles=1,
        summary_path=slot["summary_path"],
        sts2_root=sts2_root,
        auto_train=False,
        act2_curriculum=True,
        act1_boss_curriculum=False,
        act2_boss_curriculum=False,
        act3_curriculum=False,
        snapshot_dir=str(args.snapshot_dir),
        pinned_snapshot_dir=task["snapshot_dir"],
        snapshot_id=task["snapshot_id"],
        seed_base=int(task["seed"]),
        snapshot_salt=int(task["seed"]),
        snapshot_tasks=[task],
        draft_mode="neural",
        macro_backend="alphadefect",
    )

    if slot["saves_dir"]:
        hcr.inject_snapshot(task["snapshot_dir"], slot["saves_dir"], salt=int(task["seed"]), worker_id=wid)

    env = hcr.build_worker_env(
        eff_args,
        1,
        slot["summary_path"],
        worker_id=wid,
        real_appdata=real_appdata,
        worker_appdata=slot["appdata"],
        worker_saves_dir=slot["saves_dir"],
    )
    env["AITEAMMATE_HIGH_PERF_AI"] = "1"
    env["AITEAMMATE_BATTLE_TRACE_DIR"] = str(slot["trace_dir"])
    env["AITEAMMATE_MACRO_TRACE_DIR"] = str(slot["macro_dir"])
    force_branch = task.get("force_branch")
    if force_branch:
        env["AITEAMMATE_FORCE_BRANCH"] = str(force_branch)
    else:
        env.pop("AITEAMMATE_FORCE_BRANCH", None)

    log_fh = open(slot["log_path"], "wb")
    proc = subprocess.Popen(
        [exe] + hcr.HEADLESS_FLAGS,
        cwd=sts2_root,
        env=env,
        stdout=log_fh,
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
    )
    now = time.time()
    clock = hcr.RunClock(float(args.max_wall_sec), max(120.0, float(args.stall_timeout) + 60.0))
    clock.arm_idle(now)

    slot["proc"] = proc
    slot["log_fh"] = log_fh
    slot["tailer"] = hcr.JsonlTailer(slot["summary_path"], skip_lines=0)
    slot["out_tailer"] = hcr.TextTailer(str(slot["log_path"]))
    slot["clock"] = clock
    slot["task"] = task
    slot["start_mono"] = time.monotonic()


def _execute_parallel_rollouts(
    tasks: List[Dict[str, Any]],
    args: argparse.Namespace,
    on_complete,
    label: str,
) -> None:
    """Execute single-battle tasks across N isolated workers, calling on_complete(task, result) immediately."""
    if not tasks:
        return
    workers = hcr.clamp_workers(args.workers)
    sts2_root = hcr.resolve_sts2_root(args.sts2_root)
    exe = os.path.join(sts2_root, "SlayTheSpire2.exe")
    if not os.path.isfile(exe):
        raise FileNotFoundError(f"SlayTheSpire2.exe not found at {exe}")

    real_appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    real_saves_dir = hcr.find_active_saves_dir(real_appdata)
    workers_root = Path(args.out_dir).resolve() / "tmp_workers"
    workers_root.mkdir(parents=True, exist_ok=True)

    slots = [
        _make_worker_slot(f"w{k}", workers_root, real_appdata, real_saves_dir)
        for k in range(1, workers + 1)
    ]

    cursor = 0
    done = 0
    total = len(tasks)
    last_hb = time.time()

    def _finish_slot(slot: Dict[str, Any], summary_rec: Optional[Dict[str, Any]], timed_out: bool, reason: str) -> None:
        nonlocal done
        task = slot["task"]
        proc = slot["proc"]
        if proc is not None:
            if summary_rec is not None and not timed_out:
                try:
                    proc.wait(timeout=15)
                except Exception:
                    _kill_worker_tree(proc, f"{slot['worker_id']}-finish")
            else:
                _kill_worker_tree(proc, f"{slot['worker_id']}-{reason}")
            slot["proc"] = None
        _close_slot_handles(slot)

        wall_sec = max(0.0, time.monotonic() - float(slot["start_mono"]))
        trace_files = sorted(slot["trace_dir"].glob("battle-*.jsonl"))
        trace_path = trace_files[-1] if trace_files else None

        result = {
            "summary": summary_rec,
            "trace_path": trace_path,
            "log_path": slot["log_path"],
            "wall_sec": wall_sec,
            "timed_out": timed_out,
            "reason": reason,
        }
        on_complete(task, result)
        _clear_slot_task_artifacts(slot)
        slot["task"] = None
        done += 1

    try:
        for slot in slots:
            if cursor >= total:
                break
            _spawn_rollout_slot(slot, tasks[cursor], exe, sts2_root, args, real_appdata)
            cursor += 1

        while done < total:
            now = time.time()
            for slot in slots:
                proc = slot["proc"]
                if proc is None:
                    continue
                if slot["out_tailer"] is not None:
                    for line in slot["out_tailer"].poll():
                        if "[Headless]" in line and "run_start idx=" in line and slot["clock"] is not None:
                            slot["clock"].on_run_start(time.time())

                recs = slot["tailer"].poll() if slot["tailer"] is not None else []
                if recs:
                    _finish_slot(slot, recs[-1], timed_out=False, reason="ok")
                else:
                    code = proc.poll()
                    if code is not None:
                        _finish_slot(slot, None, timed_out=False, reason=f"exit_{code}")
                    elif slot["clock"] is not None and slot["clock"].idle_exceeded(now):
                        _finish_slot(slot, None, timed_out=True, reason="startup_timeout")
                    elif slot["clock"] is not None and slot["clock"].wall_exceeded(now):
                        _finish_slot(slot, None, timed_out=True, reason="wall_timeout")

                if slot["proc"] is None and cursor < total:
                    _spawn_rollout_slot(slot, tasks[cursor], exe, sts2_root, args, real_appdata)
                    cursor += 1

            if now - last_hb >= 15.0:
                last_hb = now
                active = sum(1 for s in slots if s["proc"] is not None)
                print(f"[{label}] progress: {done}/{total} active_workers={active}/{workers}")
            time.sleep(0.25)
    finally:
        for slot in slots:
            if slot.get("proc") is not None:
                _kill_worker_tree(slot["proc"], f"{slot['worker_id']}-cleanup")
                slot["proc"] = None
            _close_slot_handles(slot)
        hcr.cleanup_worker_saves(real_saves_dir, [s["worker_id"] for s in slots])
        shutil.rmtree(workers_root, ignore_errors=True)


def run_stage_a(
    snapshots: List[Dict[str, Any]],
    cache_path: Path,
    args: argparse.Namespace,
) -> Dict[str, Dict[str, Any]]:
    """Stage A: scan snapshots without AITEAMMATE_FORCE_BRANCH and flush baseline_cache.jsonl."""
    existing: Dict[str, Dict[str, Any]] = {}
    for rec in read_jsonl_records(cache_path):
        sid = rec.get("snapshot_id")
        if sid:
            existing[str(sid)] = rec

    pending: List[Dict[str, Any]] = []
    for s in snapshots:
        sid = s["snapshot_id"]
        if sid in existing and existing[sid].get("valid"):
            continue
        seed = deterministic_snapshot_seed(sid)
        lineup = s.get("lineup") or ab.resolve_lineup(seed, 4)
        pending.append({
            "snapshot_id": sid,
            "snapshot_dir": s["snapshot_dir"],
            "seed": seed,
            "lineup": lineup,
            "force_branch": None,
        })

    print(f"[stageA] snapshots={len(snapshots)} cached={len(existing)} pending={len(pending)}")
    if pending:
        def _on_base_done(task: Dict[str, Any], res: Dict[str, Any]) -> None:
            sid = task["snapshot_id"]
            tp = res.get("trace_path")
            if tp is None or not Path(tp).is_file():
                rec = {
                    "snapshot_id": sid,
                    "snapshot_dir": task["snapshot_dir"],
                    "seed": int(task["seed"]),
                    "lineup": task["lineup"],
                    "valid": False,
                    "error": f"missing_trace:{res.get('reason')}",
                    "wall_sec": round(float(res.get("wall_sec", 0.0)), 2),
                }
            else:
                parsed = parse_trace_summary(Path(tp))
                if not parsed.get("valid"):
                    rec = {
                        "snapshot_id": sid,
                        "snapshot_dir": task["snapshot_dir"],
                        "seed": int(task["seed"]),
                        "lineup": task["lineup"],
                        "valid": False,
                        "error": parsed.get("error", "invalid_trace"),
                        "wall_sec": round(float(res.get("wall_sec", 0.0)), 2),
                    }
                else:
                    branches = select_branch_candidates_from_trace(
                        parsed,
                        max_branches=args.max_branches_per_snap,
                        margin_max=args.margin_max,
                        expected_cand_dim=args.expected_cand_dim,
                        expected_schema=args.expected_schema,
                    )
                    rec = {
                        "schema_ver": args.expected_schema,
                        "cand_dim": int(args.expected_cand_dim),
                        "snapshot_id": sid,
                        "snapshot_dir": task["snapshot_dir"],
                        "seed": int(task["seed"]),
                        "lineup": task["lineup"],
                        "valid": True,
                        "win": bool(parsed["win"]),
                        "turns": int(parsed["turns"]),
                        "team_hp_loss": int(parsed["team_hp_loss"]),
                        "dead_allies": int(parsed["dead_allies"]),
                        "per_actor_hp_loss": parsed["per_actor_hp_loss"],
                        "is_stomp": bool(parsed["is_stomp"]),
                        "selected_branches": branches,
                        "wall_sec": round(float(res.get("wall_sec", 0.0)), 2),
                    }
            existing[sid] = rec
            append_jsonl_flush(cache_path, rec)
            print(
                f"  [stageA] {sid}: valid={rec['valid']} win={rec.get('win')} "
                f"hp_loss={rec.get('team_hp_loss')} turns={rec.get('turns')} "
                f"branches={len(rec.get('selected_branches') or [])} ({rec['wall_sec']:.1f}s)"
            )

        _execute_parallel_rollouts(pending, args, _on_base_done, label="stageA")

    return existing


def run_stage_b(
    kept_baselines: List[Dict[str, Any]],
    out_dir: Path,
    args: argparse.Namespace,
    cache_path: Optional[Path] = None,
) -> Dict[str, Any]:
    """Stage B: expand counterfactual branches in parallel and flush raw/clean/pairs JSONL."""
    raw_path = out_dir / "raw_rollouts.jsonl"
    clean_path = out_dir / "clean_pairs_v13.jsonl"
    pairs_path = out_dir / "pairs_v13.jsonl"
    failed_path = out_dir / "failed_rollouts.jsonl"

    completed_keys = load_completed_pair_keys([raw_path, pairs_path, clean_path])

    tasks: List[Dict[str, Any]] = []
    skipped_dup = 0
    for base in kept_baselines:
        sid = base["snapshot_id"]
        for br in base.get("selected_branches") or []:
            for exp in br.get("expansions") or []:
                rank_b = int(exp["cand_rank_b"])
                key = (sid, br["decision_id"], rank_b)
                if key in completed_keys:
                    skipped_dup += 1
                    continue
                force_str = f"{br['turn']}:{br['actor_net_id']}:{br['decision_seq']}:{rank_b}"
                tasks.append({
                    "snapshot_id": sid,
                    "snapshot_dir": base["snapshot_dir"],
                    "seed": int(base["seed"]),
                    "lineup": base["lineup"],
                    "force_branch": force_str,
                    "baseline": base,
                    "branch": br,
                    "exp": exp,
                    "key": key,
                })

    print(f"[stageB] expansion tasks={len(tasks)} skipped_existing={skipped_dup}")

    stats = {
        "new_rollouts": 0,
        "valid_rollouts": 0,
        "forced_hit_ok": 0,
        "clean_pairs_added": 0,
        "failed_rollouts": 0,
        "wall_secs": [],
    }

    if tasks:
        def _on_cf_done(task: Dict[str, Any], res: Dict[str, Any]) -> None:
            stats["new_rollouts"] += 1
            stats["wall_secs"].append(float(res.get("wall_sec", 0.0)))
            br = task["branch"]
            exp = task["exp"]
            base = task["baseline"]
            log_path = Path(res["log_path"])
            tp = res.get("trace_path")

            hit_cnt = count_forced_branch_hits(
                log_path,
                turn=int(br["turn"]),
                actor_net_id=int(br["actor_net_id"]),
                decision_seq=int(br["decision_seq"]),
                cand_rank=int(exp["cand_rank_b"]),
            )
            if hit_cnt == 1:
                stats["forced_hit_ok"] += 1

            cf_trace = parse_trace_summary(Path(tp)) if (tp is not None and Path(tp).is_file()) else {"valid": False, "error": "missing_trace"}

            if hit_cnt != 1 or not cf_trace.get("valid"):
                stats["failed_rollouts"] += 1
                fail_rec = {
                    "snapshot_id": base["snapshot_id"],
                    "decision_id": br["decision_id"],
                    "cand_rank_b": int(exp["cand_rank_b"]),
                    "force_branch": task["force_branch"],
                    "forced_hit_count": hit_cnt,
                    "trace_valid": bool(cf_trace.get("valid")),
                    "error": cf_trace.get("error") or res.get("reason"),
                    "wall_sec": round(float(res.get("wall_sec", 0.0)), 2),
                }
                append_jsonl_flush(failed_path, fail_rec)
                print(
                    f"  [stageB][FAIL] {base['snapshot_id']} {br['decision_id']} r{exp['cand_rank_b']} "
                    f"hits={hit_cnt} err={fail_rec['error']}"
                )
                return

            rec = build_pair_record(
                baseline=base,
                branch=br,
                exp=exp,
                cf_trace=cf_trace,
                forced_hit_count=hit_cnt,
                wall_sec=float(res.get("wall_sec", 0.0)),
            )
            stats["valid_rollouts"] += 1
            completed_keys.add(task["key"])
            append_jsonl_flush(raw_path, rec)

            is_clean = filter_clean_pair(rec)
            if is_clean:
                stats["clean_pairs_added"] += 1
                append_jsonl_flush(clean_path, rec)
                append_jsonl_flush(pairs_path, rec)

            print(
                f"  [stageB] {rec['snapshot_id']} {rec['decision_id']} r{rec['cand_rank_b']} "
                f"hp={rec['team_hp_loss_a']}->{rec['team_hp_loss_b']} dCost={rec['delta_cost']:+.1f} "
                f"clean={is_clean} ({rec['wall_sec']:.1f}s)"
            )

        _execute_parallel_rollouts(tasks, args, _on_cf_done, label="stageB")

    return summarize_phase2_outputs(
        raw_path,
        clean_path,
        failed_path,
        stats,
        cache_path=cache_path or (out_dir / "baseline_cache.jsonl"),
    )


def summarize_phase2_outputs(
    raw_path: Path,
    clean_path: Path,
    failed_path: Path,
    run_stats: Optional[Dict[str, Any]] = None,
    cache_path: Optional[Path] = None,
) -> Dict[str, Any]:
    raw_path_abs = Path(raw_path).resolve()
    clean_path_abs = Path(clean_path).resolve()
    failed_path_abs = Path(failed_path).resolve()
    cache_path_abs = (
        Path(cache_path).resolve()
        if cache_path is not None
        else (raw_path_abs.parent / "baseline_cache.jsonl").resolve()
    )

    raw_recs = read_jsonl_records(raw_path_abs)
    clean_recs = read_jsonl_records(clean_path_abs)
    failed_recs = read_jsonl_records(failed_path_abs)

    total_attempts = len(raw_recs) + len(failed_recs)
    hit_ok = sum(1 for r in raw_recs if int(r.get("forced_hit_count", 0)) == 1) + sum(
        1 for r in failed_recs if int(r.get("forced_hit_count", 0)) == 1
    )
    hit_rate = (100.0 * hit_ok / total_attempts) if total_attempts > 0 else 0.0

    neg_cnt = sum(1 for r in clean_recs if float(r.get("delta_cost", 0.0)) < -CLEAN_DELTA_COST_MIN)
    pos_cnt = sum(1 for r in clean_recs if float(r.get("delta_cost", 0.0)) > CLEAN_DELTA_COST_MIN)
    clean_total = len(clean_recs)
    unique_clean_snapshots = len({str(r["snapshot_id"]) for r in clean_recs if r.get("snapshot_id")})
    neg_pct = (100.0 * neg_cnt / clean_total) if clean_total > 0 else 0.0
    pos_pct = (100.0 * pos_cnt / clean_total) if clean_total > 0 else 0.0
    neg_pos_dist = f"neg={neg_cnt} ({neg_pct:.1f}%), pos={pos_cnt} ({pos_pct:.1f}%)"
    win_flips = sum(1 for r in clean_recs if bool(r.get("win_flip")))

    wall_vals = [float(r.get("wall_sec", 0.0)) for r in raw_recs if float(r.get("wall_sec", 0.0)) > 0]
    if run_stats and run_stats.get("wall_secs"):
        wall_vals = [float(x) for x in run_stats["wall_secs"] if float(x) > 0]
    avg_wall = (sum(wall_vals) / len(wall_vals)) if wall_vals else 0.0
    est_4w_per_hr = (4.0 * 3600.0 / avg_wall) if avg_wall > 0 else 0.0

    clean_ratio = (100.0 * clean_total / len(raw_recs)) if raw_recs else 0.0
    return {
        "baseline_cache_path": str(cache_path_abs),
        "raw_rollouts_path": str(raw_path_abs),
        "clean_pairs_path": str(clean_path_abs),
        "raw_total": len(raw_recs),
        "clean_total": clean_total,
        "unique_clean_snapshots": unique_clean_snapshots,
        "failed_total": len(failed_recs),
        "forced_hit_ok": hit_ok,
        "forced_hit_attempts": total_attempts,
        "forced_hit_rate_pct": round(hit_rate, 2),
        "clean_ratio_pct": round(clean_ratio, 2),
        "delta_cost_neg_rank_k_wins": neg_cnt,
        "delta_cost_pos_rank0_wins": pos_cnt,
        "clean_neg_pos_dist": neg_pos_dist,
        "win_flips": win_flips,
        "avg_rollout_sec": round(avg_wall, 2),
        "est_4worker_rollouts_per_hour": round(est_4w_per_hr, 1),
    }


def run_pipeline(args: argparse.Namespace) -> int:
    snap_dirs = resolve_snapshot_dirs(args.snapshot_dir, args.snapshot_dirs)
    out_dir = Path(args.out_dir).resolve()
    cache_path = out_dir / "baseline_cache.jsonl"

    validate_baseline_cache_schema(cache_path, expected_schema=args.expected_schema, expected_cand_dim=args.expected_cand_dim)
    valid_snaps = collect_and_validate_snapshots(snap_dirs, party_size=4)
    limit = int(args.limit_snapshots) if args.limit_snapshots is not None else (5 if args.pilot else 0)

    if args.dry_run:
        print(
            f"[phase2] DRY-RUN mode={'pilot' if args.pilot else 'full'} "
            f"schema={args.expected_schema} cand_dim={args.expected_cand_dim} "
            f"snapshot_dirs={len(snap_dirs)} snapshots_found={len(valid_snaps)} limit={limit or 'all'} "
            f"workers={args.workers} timescale={args.timescale} out_dir={out_dir}"
        )
        return 0

    out_dir.mkdir(parents=True, exist_ok=True)

    if not valid_snaps:
        print(f"[phase2] ERROR: no valid 4P Act 2 snapshots found in {[str(d) for d in snap_dirs]}")
        return 2

    # In pilot mode, only scan up to limit snapshots in Stage A unless cache already holds enough
    cached_map = {r["snapshot_id"]: r for r in read_jsonl_records(cache_path) if r.get("snapshot_id")}
    if limit > 0:
        # Prefer already-cached non-stomp eligible baselines first; fill remainder from uncached snapshots
        eligible_cached = [
            s for s in valid_snaps
            if s["snapshot_id"] in cached_map
            and cached_map[s["snapshot_id"]].get("valid")
            and not cached_map[s["snapshot_id"]].get("is_stomp")
            and cached_map[s["snapshot_id"]].get("selected_branches")
        ]
        uncached = [s for s in valid_snaps if s["snapshot_id"] not in cached_map]
        need_more = max(0, limit - len(eligible_cached))
        target_snaps = eligible_cached[:limit] + uncached[:need_more]
        if len(target_snaps) < limit:
            target_snaps = valid_snaps[:limit]
    else:
        target_snaps = valid_snaps

    with ab.AntiSleepGuard(enabled=True):
        base_map = run_stage_a(target_snaps, cache_path, args)
        eligible = [
            base_map[s["snapshot_id"]]
            for s in target_snaps
            if s["snapshot_id"] in base_map
            and base_map[s["snapshot_id"]].get("valid")
            and base_map[s["snapshot_id"]].get("selected_branches")
        ]
        kept_baselines, stomp_stats = apply_stomp_throttle(eligible, max_stomp_ratio=STOMP_MAX_RATIO)
        if limit > 0:
            kept_baselines = kept_baselines[:limit]
        print(f"[phase2] Stomp throttle: {stomp_stats}")

        summary = run_stage_b(kept_baselines, out_dir, args, cache_path=cache_path)

    print("\n" + "=" * 72)
    print("PHASE 2 COUNTERFACTUAL ROLLOUT SUMMARY")
    print("-" * 72)
    for k, v in summary.items():
        print(f"  {k:<32}: {v}")
    print("=" * 72)
    return 0


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    ap = argparse.ArgumentParser(description="AiTeammate v1.3.0 Phase 2: Counterfactual Pairwise Rollout Generator.")
    mode_grp = ap.add_mutually_exclusive_group()
    mode_grp.add_argument("--pilot", action="store_true", help="pilot calibration mode (5 snapshots, ~15-20 rollouts)")
    mode_grp.add_argument("--full", action="store_true", help="full overnight collection mode (all snapshots)")
    ap.add_argument("--snapshot-dir", default=DEFAULT_SNAPSHOT_DIR, help="training Act 2 snapshots dir")
    ap.add_argument("--snapshot-dirs", nargs="+", default=None, help="multiple snapshot dirs (space- or comma-separated)")
    ap.add_argument("--expected-cand-dim", type=int, default=DEFAULT_EXPECTED_CAND_DIM, help="expected candidate feature dim (default 47)")
    ap.add_argument("--expected-schema", default=DEFAULT_EXPECTED_SCHEMA, help="expected feature schema version (default postsim_v2)")
    ap.add_argument("--out-dir", default=None, help="output directory for Phase 2 JSONL files (default: phase2 for pilot, phase2_full for full)")
    ap.add_argument("--workers", type=int, default=3, help="parallel workers (default 3; host OOM safety cap)")
    ap.add_argument("--timescale", type=float, default=15.0, help="Engine.TimeScale (default 15.0)")
    ap.add_argument("--limit-snapshots", type=int, default=None, help="override max snapshots to process")
    ap.add_argument("--max-branches-per-snap", type=int, default=None, help="override dynamic expansion budget per snapshot (default: dynamic 1/2/4/6)")
    ap.add_argument("--margin-max", type=float, default=DEFAULT_MARGIN_MAX, help=f"max margin_top1_top2 filter (default {DEFAULT_MARGIN_MAX})")
    ap.add_argument("--max-wall-sec", type=float, default=300.0, help="hard per-rollout wall timeout seconds (default 300)")
    ap.add_argument("--stall-timeout", type=float, default=90.0, help="in-process stall timeout seconds (default 90)")
    ap.add_argument("--sts2-root", default=None, help="Slay the Spire 2 install directory")
    ap.add_argument("--dry-run", action="store_true", help="print plan without launching STS2")
    args = ap.parse_args(argv)
    if args.out_dir is None:
        args.out_dir = DEFAULT_FULL_OUT_DIR if args.full else DEFAULT_OUT_DIR
    return args


def main(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)
    return run_pipeline(args)


if __name__ == "__main__":
    raise SystemExit(main())
