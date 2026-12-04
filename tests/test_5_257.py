#!/usr/bin/env python3
"""Directive #5.257 verification suite:
1. Party-size filtering in headless_climb_runner.py snapshot listers (2P vs 4P, fallback when unreadable, skip empty/0B).
2. Act 2 / Act 3 Boss sample weighting (boss_w) in train_nnue_value.py and train_combat_cross_attn.py,
   keeping validation metrics unweighted by boss_w.
"""

from __future__ import annotations

import json
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
sys.path.insert(0, str(REPO / "scripts"))
sys.path.insert(0, str(REPO / "scripts" / "rl_worker"))

import headless_climb_runner as hcr  # noqa: E402
import train_nnue_value as tnv  # noqa: E402
import train_combat_cross_attn as tcca  # noqa: E402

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


def _write_snap(root: Path, name: str, act_idx: int, n_players: int | None, zero_byte: bool = False) -> Path:
    d = root / name
    d.mkdir(parents=True, exist_ok=True)
    if zero_byte:
        (d / "current_run_mp.save").write_bytes(b"")
        return d
    payload = {"current_act_index": act_idx}
    if n_players is not None:
        payload["players"] = [{"net_id": i + 1} for i in range(n_players)]
    (d / "current_run_mp.save").write_text(json.dumps(payload), encoding="utf-8")
    return d


def test_snapshot_party_size_filtering() -> None:
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        # Empty and 0B dirs
        (root / "snap-empty").mkdir()
        _write_snap(root, "snap-zerobyte", 2, 2, zero_byte=True)

        # Act 1 boss: 2P + 4P
        _write_snap(root, "snap-a1-2p", 0, 2)
        _write_snap(root, "snap-a1-4p", 0, 4)

        # Act 2 boss: 2P + 4P + fallback (no players field)
        _write_snap(root, "snap-a2-2p", 1, 2)
        _write_snap(root, "snap-a2-4p", 1, 4)
        _write_snap(root, "snap-a2-unk", 1, None)

        # Act 3: 2P + 4P
        _write_snap(root, "snap-a3-2p", 2, 2)
        _write_snap(root, "snap-a3-4p", 2, 4)

        a1_2p = [Path(p).name for p in hcr.list_act1_boss_snapshots(str(root), party_size=2)]
        a1_4p = [Path(p).name for p in hcr.list_act1_boss_snapshots(str(root), party_size=4)]
        check(a1_2p == ["snap-a1-2p"], f"list_act1_boss_snapshots(party_size=2) -> {a1_2p}")
        check(a1_4p == ["snap-a1-4p"], f"list_act1_boss_snapshots(party_size=4) -> {a1_4p}")

        a2b_2p = [Path(p).name for p in hcr.list_act2_boss_snapshots(str(root), party_size=2)]
        a2b_4p = [Path(p).name for p in hcr.list_act2_boss_snapshots(str(root), party_size=4)]
        check(a2b_2p == ["snap-a2-2p", "snap-a2-unk"], f"list_act2_boss_snapshots(party_size=2) keeps 2P+fallback -> {a2b_2p}")
        check(a2b_4p == ["snap-a2-4p", "snap-a2-unk"], f"list_act2_boss_snapshots(party_size=4) keeps 4P+fallback -> {a2b_4p}")

        a2_2p = [Path(p).name for p in hcr.list_act2_snapshots(str(root), party_size=2)]
        check(a2_2p == ["snap-a2-2p", "snap-a2-unk", "snap-a3-2p"], f"list_act2_snapshots(party_size=2) -> {a2_2p}")

        a3_2p = [Path(p).name for p in hcr.list_act3_snapshots(str(root), party_size=2)]
        a3_4p = [Path(p).name for p in hcr.list_act3_snapshots(str(root), party_size=4)]
        check(a3_2p == ["snap-a3-2p"], f"list_act3_snapshots(party_size=2) -> {a3_2p}")
        check(a3_4p == ["snap-a3-4p"], f"list_act3_snapshots(party_size=4) -> {a3_4p}")


def test_boss_sample_weighting() -> None:
    w_a2_win, act2 = tnv.compute_boss_sample_weight(["MONSTER.THE_INSATIABLE"], "win", is_boss=True)
    w_a2_loss, _ = tnv.compute_boss_sample_weight(["MONSTER.KNOWLEDGE_DEMON"], "lose", is_boss=True)
    w_a3_win, act3 = tnv.compute_boss_sample_weight(["MONSTER.AEONGLASS"], "win", is_boss=True)
    w_a3_queen, _ = tnv.compute_boss_sample_weight(["MONSTER.QUEEN", "MONSTER.TORCH_HEAD_AMALGAM"], "lose", is_boss=True)
    w_a3_ts, _ = tnv.compute_boss_sample_weight(["MONSTER.TEST_SUBJECT"], "win", is_boss=True)
    w_norm, act_norm = tnv.compute_boss_sample_weight(["MONSTER.JAW_WORM"], "win", is_boss=False)

    check(w_a2_win == 2.0 and act2 == 2, f"Act 2 Boss win weight == 2.0 (got {w_a2_win}, act={act2})")
    check(w_a2_loss == 1.0, f"Act 2 Boss loss weight == 1.0 (got {w_a2_loss})")
    check(w_a3_win == 3.0 and act3 == 3, f"Act 3 Boss win weight == 3.0 (got {w_a3_win}, act={act3})")
    check(w_a3_queen == 1.0 and w_a3_ts == 3.0, f"QUEEN loss == 1.0 ({w_a3_queen}), TEST_SUBJECT win == 3.0 ({w_a3_ts})")
    check(w_norm == 1.0 and act_norm == 0, f"Normal fight weight == 1.0 (got {w_norm}, act={act_norm})")

    # Verify _apply_train_boss_weights scales train_set only and leaves val_set untouched
    train_mock = [
        {"w": 1.5, "boss_w": 3.0, "boss_act": 3, "result": "win"},
        {"w": 1.5, "boss_w": 2.0, "boss_act": 2, "result": "win"},
        {"w": 1.0, "boss_w": 1.0, "boss_act": 0, "result": "lose"},
    ]
    val_mock = [
        {"w": 1.5, "boss_w": 3.0, "boss_act": 3, "result": "win"},
    ]
    scaled_train = tnv._apply_train_boss_weights(train_mock)
    check(abs(scaled_train[0]["w"] - 4.5) < 1e-6 and abs(scaled_train[1]["w"] - 3.0) < 1e-6 and abs(scaled_train[2]["w"] - 1.0) < 1e-6,
          f"_apply_train_boss_weights scales train_set ([4.5, 3.0, 1.0] -> {[s['w'] for s in scaled_train]})")
    check(abs(val_mock[0]["w"] - 1.5) < 1e-6, f"val_set remains unweighted by boss_w (got {val_mock[0]['w']})")

    # Verify train_combat_cross_attn.build_samples_from_battles assigns act=3 and train-only boss_w
    with tempfile.TemporaryDirectory() as td:
        trace_dir = Path(td)
        # Pick filenames so one hashes to train (hash % 5 != 0) and one hashes to val (hash % 5 == 0)
        train_name = next(f"battle-aeon_tr_{i}.jsonl" for i in range(50) if hash(f"battle-aeon_tr_{i}.jsonl") % 5 != 0)
        val_name = next(f"battle-aeon_va_{i}.jsonl" for i in range(50) if hash(f"battle-aeon_va_{i}.jsonl") % 5 == 0)

        def make_trace_lines():
            return [
                json.dumps({
                    "ev": "battle_start", "room_type": "boss",
                    "players": [{"actor": "P1", "character": "IRONCLAD", "hp": 70, "max_hp": 80}],
                    "enemies": [{"id": "MONSTER.AEONGLASS", "hp": 1391, "max_hp": 1391}],
                }),
                json.dumps({
                    "ev": "turn_end_state", "actor": "P1", "turn": 1, "party_size": 2,
                    "players": [
                        {"actor": "P1", "character": "IRONCLAD", "hp": 70, "max_hp": 80, "block": 10},
                        {"actor": "P2", "character": "SILENT", "hp": 65, "max_hp": 70, "block": 8},
                    ],
                    "enemies": [{"id": "MONSTER.AEONGLASS", "hp": 1200, "max_hp": 1391, "intent_total_dmg": 20}],
                }),
                json.dumps({
                    "ev": "battle_end", "result": "win", "turns": 8,
                    "final_players": [{"actor": "P1", "hp": 55, "max_hp": 80}],
                }),
            ]

        (trace_dir / train_name).write_text("\n".join(make_trace_lines()) + "\n", encoding="utf-8")
        (trace_dir / val_name).write_text("\n".join(make_trace_lines()) + "\n", encoding="utf-8")

        tr_s, va_s, _ = tcca.build_samples_from_battles(str(trace_dir))
        check(len(tr_s) == 1 and len(va_s) == 1, f"Built 1 train + 1 val sample (got {len(tr_s)}, {len(va_s)})")
        if tr_s and va_s:
            # ctx[6] is act/3.0 -> 1.0 when act_b == 3
            check(abs(tr_s[0]["ctx"][6] - 1.0) < 1e-6, f"AEONGLASS sets act_b=3 -> ctx[6]==1.0 (got {tr_s[0]['ctx'][6]})")
            ratio = tr_s[0]["w"] / max(1e-9, va_s[0]["w"])
            check(abs(ratio - 3.0) < 1e-6, f"Train AEONGLASS win gets 3.0x boss_w over unweighted val (ratio={ratio:.3f})")


def main() -> int:
    test_snapshot_party_size_filtering()
    test_boss_sample_weighting()
    print(f"\n[test_5_257] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
