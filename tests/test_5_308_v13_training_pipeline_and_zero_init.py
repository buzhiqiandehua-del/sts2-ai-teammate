#!/usr/bin/env python3
"""Directive v1.3 (Route A Stage 2) verification suite (#5.308):
1. Frozen path write-protection lock (mod/, dist/, \\mods\\AiTeammate) + frozen SHA-256 invariance.
2. Mixed old + v1.3 JSONL synthesis & parsing:
   - 1P/2P/4P battles, legacy logs missing coop fields (zero-padded, no NaN/Inf)
   - v1.3 logs with exact ctx[9..14] & f[48..55] verification (< 1e-6)
   - ExIt beam_candidates matching via net_id -> actor + same-class dual-box anti-cross-slot check.
3. Step-0 zero-init zero-drift (< 1e-6) in both Python & C# (even with non-zero coop features).
4. Warm-start training (--epochs 3) + C# <-> Python end-to-end numerical parity (< 1e-5)
   on all golden_samples + offline C# CombatState coop feature extraction & residual check.
5. Automatic cleanup of scratch/bin/Test5308* and temporary directories.
"""

from __future__ import annotations

import hashlib
import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
RL_DIR = REPO / "scripts" / "rl_worker"
if str(RL_DIR) not in sys.path:
    sys.path.insert(0, str(RL_DIR))

import train_combat_cross_attn as tca  # noqa: E402
import train_nnue_value as tnv  # noqa: E402

STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
MOD_DIR = REPO / "mod"
REPO_DLL = MOD_DIR / "AiTeammate.dll"
SCRATCH_DIR = REPO / "scratch" / "bin"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"
PY_EXE = sys.executable

CA_SCRIPT = RL_DIR / "train_combat_cross_attn.py"
NNUE_SCRIPT = RL_DIR / "train_nnue_value.py"
FROZEN_CA = MOD_DIR / "combat_cross_attn_weights.json"
FROZEN_NNUE = MOD_DIR / "nnue_value_weights.json"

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


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def run_py(script: Path, args: list[str], extra_env: dict[str, str] | None = None) -> subprocess.CompletedProcess:
    env = os.environ.copy()
    env["PYTHONHASHSEED"] = "0"
    if extra_env:
        env.update(extra_env)
    return subprocess.run(
        [PY_EXE, str(script)] + args,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        env=env,
    )


def build_synthetic_mixed_traces(trace_dir: Path) -> None:
    """Create 24 synthetic battles covering 1P/2P/4P, old legacy + v1.3 + dual-box same-class."""
    trace_dir.mkdir(parents=True, exist_ok=True)

    # 1) Legacy battles (missing all v1.3 coop fields & beam_candidates) - 8 battles (1P / 2P / 4P)
    for bi in range(8):
        is_win = (bi % 2 == 0)
        psize = [1, 2, 4, 2][bi % 4]
        bid = f"legacy_b{bi:02d}"
        chars = ["CHARACTER.IRONCLAD", "CHARACTER.SILENT", "CHARACTER.DEFECT", "CHARACTER.NECROBINDER"][:psize]
        start_players = []
        final_players = []
        for pi in range(psize):
            act = f"P{pi + 1}"
            hp0 = 75 if is_win else 55
            hpf = 68 if is_win else 0
            start_players.append({
                "actor": act,
                "character": chars[pi],
                "hp": hp0,
                "max_hp": 80,
                "deck": ["STRIKE_IRONCLAD", "DEFEND_IRONCLAD"],
                "potions": [],
            })
            final_players.append({"actor": act, "hp": hpf, "max_hp": 80})

        events = [
            {
                "ev": "battle_start",
                "battle_id": bid,
                "room_type": "monster" if bi % 3 else "elite",
                "players": start_players,
                "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 44, "max_hp": 44}],
            }
        ]
        for turn in (1, 2):
            p_states = []
            for pi in range(psize):
                p_states.append({
                    "actor": f"P{pi + 1}",
                    "character": chars[pi],
                    "hp": (74 - turn * 2) if is_win else (25 - turn * 8),
                    "max_hp": 80,
                    "block": 12 if is_win else 0,
                    "energy": 0,
                    "max_energy": 3,
                    "hand": ["STRIKE_IRONCLAD(Attack,Dmg=6,Cost=1)"],
                    "draw_n": 6,
                    "disc_n": 4,
                    "powers": [{"id": "STRENGTH_POWER", "amount": 2 if is_win else 0}],
                })
            events.append({
                "ev": "turn_end_state",
                "turn": turn,
                "actor": "P1",
                "actor_control": "human_local" if is_win else "ai_p2",
                "party_size": psize,
                "act": 1,
                "players": p_states,
                "enemies": [{
                    "id": "MONSTER.JAW_WORM",
                    "hp": (18 if is_win else 42) - turn * 4,
                    "max_hp": 44,
                    "block": 0,
                    "intent_total_dmg": 8 if is_win else 24,
                    "intent_hits": 1,
                    "powers": [],
                }],
            })
        events.append({
            "ev": "battle_end",
            "result": "win" if is_win else "lose",
            "turns": 2,
            "final_players": final_players,
        })
        (trace_dir / f"battle-{bid}.jsonl").write_text(
            "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8"
        )

    # 2) v1.3 Coop + ExIt battles - 16 battles (2P / 4P, wins & losses with strong coop feature correlation)
    for bi in range(16):
        is_win = (bi % 2 == 0)
        psize = 4 if (bi % 3 == 0) else 2
        bid = f"v13_b{bi:02d}"
        chars = ["CHARACTER.IRONCLAD", "CHARACTER.NECROBINDER", "CHARACTER.REGENT", "CHARACTER.DEFECT"][:psize]
        start_players = []
        final_players = []
        for pi in range(psize):
            act = f"P{pi + 1}"
            nid = 1001 + pi
            relics = ["RELIC.BEACON_OF_HOPE"] if (is_win and pi == 0) else []
            start_players.append({
                "actor": act,
                "net_id": nid,
                "character": chars[pi],
                "hp": 76 if is_win else 48,
                "max_hp": 80,
                "deck": ["STRIKE_IRONCLAD", "BASH", "DEFEND_IRONCLAD"],
                "potions": ["POTION.FIRE_POTION"] if is_win else [],
                "relics": relics,
            })
            final_players.append({"actor": act, "hp": 70 if is_win else 0, "max_hp": 80})

        events = [
            {
                "ev": "battle_start",
                "battle_id": bid,
                "room_type": "elite" if (bi % 4 == 0) else "monster",
                "players": start_players,
                "enemies": [{"id": "MONSTER.BYGONE_EFFIGY", "hp": 80, "max_hp": 80}],
            }
        ]
        for turn in (1, 2, 3):
            p_states = []
            for pi in range(psize):
                act = f"P{pi + 1}"
                if pi == 0:
                    hp = (75 - turn) if is_win else (30 - turn * 7)
                    blk = 16 if is_win else 0
                    ended = False
                    net_inc = 0 if is_win else 28
                    osty = 0
                    stars = 0
                    orbs = 0
                    hand = ["BASH(Attack,Dmg=8,Cost=2)"]
                else:
                    hp = (72 - turn) if is_win else (18 - turn * 3)
                    blk = 18 if is_win else 0
                    ended = (not is_win) and (pi > 1)
                    net_inc = 4 if is_win else 34
                    osty = 24 if (is_win and pi == 1) else 0
                    stars = 3 if (is_win and pi == 2) else 0
                    orbs = 2 if (is_win and pi == 3) else 0
                    hand = (
                        ["STRIKE_IRONCLAD(Attack,Dmg=6,Cost=1)", "CLEAVE(Attack,Dmg=8,Cost=1)"]
                        if is_win
                        else ["DEFEND_IRONCLAD(Skill,Block=5,Cost=1)"]
                    )
                p_states.append({
                    "actor": act,
                    "character": chars[pi],
                    "hp": max(1, hp),
                    "max_hp": 80,
                    "block": blk,
                    "energy": 2 if not ended else 0,
                    "max_energy": 3,
                    "ended_turn": ended,
                    "incoming_dmg": net_inc + blk,
                    "net_incoming_dmg": net_inc,
                    "osty_hp": osty,
                    "osty_max_hp": 30 if osty > 0 else 0,
                    "orb_count": orbs,
                    "stars": stars,
                    "hand": hand,
                    "draw_n": 8,
                    "disc_n": 3,
                    "powers": [{"id": "STRENGTH_POWER", "amount": 3 if is_win else 0}],
                })

            unended_cnt = sum(1 for p in p_states[1:] if p["ended_turn"] is False)
            ally_max_net = max(p["net_incoming_dmg"] for p in p_states[1:])
            ally_lethal = any(p["net_incoming_dmg"] >= p["hp"] for p in p_states[1:])
            ally_mean_hp = sum(p["hp"] / p["max_hp"] for p in p_states[1:]) / len(p_states[1:])
            ally_mean_blk = sum(p["block"] for p in p_states[1:]) / len(p_states[1:])

            events.append({
                "ev": "beam_candidates",
                "turn": turn,
                "actor_net_id": 1002,
                "actor_char": chars[1].split(".")[-1],
                "chosen_rank": 0,
                "margin_top1_top2": 18.0 if is_win else 8.0,
                "beam_nodes": 128 if is_win else 32,
                "elapsed_ms": 14,
                "candidates": [
                    {
                        "rank": 0,
                        "steps": ["BASH", "DEFEND_IRONCLAD"],
                        "base_score": 52.0 if is_win else 10.0,
                        "nnue_res": 4.0 if is_win else -4.0,
                        "rerank_res": 5.0 if is_win else -3.0,
                        "final_score": 61.0 if is_win else 3.0,
                        "self_net_loss": 0.0 if is_win else 18.0,
                        "ally_max_net_loss": 2.0 if is_win else 24.0,
                        "enemy_dmg_total": 24.0 if is_win else 6.0,
                        "kills": 1 if (is_win and turn == 3) else 0,
                    },
                    {
                        "rank": 1,
                        "steps": ["STRIKE_IRONCLAD"],
                        "base_score": 38.0 if is_win else 14.0,
                        "nnue_res": 1.0,
                        "rerank_res": -1.0,
                        "final_score": 43.0 if is_win else -5.0,
                        "self_net_loss": 8.0,
                        "ally_max_net_loss": 16.0,
                        "enemy_dmg_total": 10.0,
                        "kills": 0,
                    },
                ],
            })

            events.append({
                "ev": "turn_end_state",
                "turn": turn,
                "actor": "P2",
                "actor_control": "human_local" if is_win else "ai_p2",
                "party_size": psize,
                "act": 2 if (bi % 4 == 0) else 1,
                "unended_allies": unended_cnt,
                "ally_max_net_incoming_dmg": ally_max_net,
                "ally_lethal_threat_any": ally_lethal,
                "team_block_synergy_active": is_win,
                "ally_mean_hp_ratio": round(ally_mean_hp, 6),
                "ally_mean_block": round(ally_mean_blk, 6),
                "players": p_states,
                "enemies": [{
                    "id": "MONSTER.BYGONE_EFFIGY",
                    "hp": max(1, (65 if is_win else 80) - turn * (18 if is_win else 4)),
                    "max_hp": 80,
                    "block": 0 if is_win else 12,
                    "intent_total_dmg": 10 if is_win else 34,
                    "intent_hits": 1 if is_win else 2,
                    "powers": [{"id": "VULNERABLE_POWER", "amount": 2}] if is_win else [],
                }],
            })

        events.append({
            "ev": "battle_end",
            "result": "win" if is_win else "lose",
            "turns": 3,
            "final_players": final_players,
        })
        (trace_dir / f"battle-{bid}.jsonl").write_text(
            "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8"
        )


def build_exact_unit_check_traces(unit_dir: Path) -> None:
    """Build 3 targeted battles to verify exact ctx[9..14], f[48..55], legacy zero-pad, and dual-box ExIt."""
    unit_dir.mkdir(parents=True, exist_ok=True)

    # Battle A: legacy 1P/2P with missing coop keys
    legacy_events = [
        {
            "ev": "battle_start",
            "battle_id": "unit_legacy",
            "room_type": "monster",
            "players": [
                {"actor": "P1", "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80, "deck": [], "potions": []},
                {"actor": "P2", "character": "CHARACTER.SILENT", "hp": 60, "max_hp": 70, "deck": [], "potions": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 40, "max_hp": 40}],
        },
        {
            "ev": "turn_end_state",
            "turn": 1,
            "actor": "P1",
            "players": [
                {"actor": "P1", "hp": 75, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
                {"actor": "P2", "hp": 60, "max_hp": 70, "block": 12, "energy": 0, "hand": [], "powers": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 30, "max_hp": 40, "intent_total_dmg": 11, "intent_hits": 1, "powers": []}],
        },
        {
            "ev": "battle_end",
            "result": "win",
            "turns": 1,
            "final_players": [{"actor": "P1", "hp": 75, "max_hp": 80}, {"actor": "P2", "hp": 60, "max_hp": 70}],
        },
    ]
    (unit_dir / "battle-unit_legacy.jsonl").write_text(
        "\n".join(json.dumps(e) for e in legacy_events) + "\n", encoding="utf-8"
    )

    # Battle B: v1.3 4P with explicit known values for every ctx[9..14] and f[48..55]
    # Alive allies of P1: P2 (unended, 2 Attack cards, hp=20/80, blk=12, net_inc=25 lethal, osty=15, stars=0, orbs=0)
    #                     P3 (unended, 1 Attack card, hp=60/80, blk=18, net_inc=10, osty=0, stars=3, orbs=0)
    #                     P4 (ended, hp=40/80, blk=30, net_inc=0, osty=0, stars=0, orbs=2)
    # Expected:
    #   unended_allies = 2 -> ctx[9] = 2/3, f[50] = 2/3
    #   ally_max_net_inc = 25 -> ctx[10] = 25/40 = 0.625, f[48] = 25/60
    #   ally_lethal = 1.0 -> ctx[11] = 1.0, f[49] = 1.0
    #   shared_debuff = enemy has VULNERABLE, unended_ally_atk_cards = 3, unended_allies = 2
    #     -> clamp01(0.20*3 + 0.10*2) = 0.80 -> ctx[12] = 0.80, f[53] = 0.80
    #   team_block_synergy = P3 has RELIC.BEACON_OF_HOPE in battle_start -> ctx[13] = 1.0, f[54] = 1.0
    #   ally_special = (15/60) + (3/6) + (2/6) = 0.25 + 0.50 + 0.3333333 = 1.0833 -> clamp01 = 1.0 -> ctx[14] = 1.0, f[55] = 1.0
    #   ally_mean_hp_ratio = (0.25 + 0.75 + 0.50) / 3 = 0.50 -> f[51] = 0.50
    #   ally_mean_block = (12 + 18 + 30) / 3 = 20 -> f[52] = 20/60
    v13_events = [
        {
            "ev": "battle_start",
            "battle_id": "unit_v13_exact",
            "room_type": "elite",
            "players": [
                {"actor": "P1", "net_id": 101, "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80, "relics": []},
                {"actor": "P2", "net_id": 102, "character": "CHARACTER.NECROBINDER", "hp": 80, "max_hp": 80, "relics": []},
                {"actor": "P3", "net_id": 103, "character": "CHARACTER.REGENT", "hp": 80, "max_hp": 80, "relics": ["RELIC.BEACON_OF_HOPE"]},
                {"actor": "P4", "net_id": 104, "character": "CHARACTER.DEFECT", "hp": 80, "max_hp": 80, "relics": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 60, "max_hp": 60}],
        },
        {
            "ev": "turn_end_state",
            "turn": 2,
            "actor": "P1",
            "party_size": 4,
            "players": [
                {"actor": "P1", "hp": 70, "max_hp": 80, "block": 10, "energy": 0, "ended_turn": False, "hand": [], "powers": []},
                {
                    "actor": "P2", "hp": 20, "max_hp": 80, "block": 12, "energy": 2, "ended_turn": False,
                    "net_incoming_dmg": 25, "osty_hp": 15, "stars": 0, "orb_count": 0,
                    "hand": ["STRIKE(Attack,Dmg=6)", "BASH(Attack,Dmg=8)", "DEFEND(Skill,Block=5)"], "powers": [],
                },
                {
                    "actor": "P3", "hp": 60, "max_hp": 80, "block": 18, "energy": 2, "ended_turn": False,
                    "net_incoming_dmg": 10, "osty_hp": 0, "stars": 3, "orb_count": 0,
                    "hand": ["CLEAVE(Attack,Dmg=8)"], "powers": [],
                },
                {
                    "actor": "P4", "hp": 40, "max_hp": 80, "block": 30, "energy": 0, "ended_turn": True,
                    "net_incoming_dmg": 0, "osty_hp": 0, "stars": 0, "orb_count": 2,
                    "hand": ["ZAP(Skill)"], "powers": [],
                },
            ],
            "enemies": [
                {
                    "id": "MONSTER.JAW_WORM", "hp": 40, "max_hp": 60, "intent_total_dmg": 25, "intent_hits": 1,
                    "powers": [{"id": "VULNERABLE_POWER", "amount": 2}],
                }
            ],
        },
        {
            "ev": "battle_end",
            "result": "win",
            "turns": 2,
            "final_players": [{"actor": "P1", "hp": 70, "max_hp": 80}],
        },
    ]
    (unit_dir / "battle-unit_v13_exact.jsonl").write_text(
        "\n".join(json.dumps(e) for e in v13_events) + "\n", encoding="utf-8"
    )

    # Battle C: Same-class dual-box (P1 IRONCLAD net_id=1001, P2 IRONCLAD net_id=1002)
    # Turn 1: beam_candidates has actor_net_id=1002 -> must match ONLY P2, NOT P1.
    # Turn 2: beam_candidates omits actor_net_id and only sets actor_char="IRONCLAD" -> must NOT match either!
    dualbox_events = [
        {
            "ev": "battle_start",
            "battle_id": "unit_dualbox",
            "room_type": "monster",
            "players": [
                {"actor": "P1", "net_id": 1001, "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80},
                {"actor": "P2", "net_id": 1002, "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 50, "max_hp": 50}],
        },
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 1002,
            "actor_char": "IRONCLAD",
            "chosen_rank": 0,
            "margin_top1_top2": 20.0,
            "beam_nodes": 128,
            "candidates": [
                {"rank": 0, "final_score": 50.0, "self_net_loss": 0.0, "ally_max_net_loss": 0.0, "kills": 1},
                {"rank": 1, "final_score": 30.0, "self_net_loss": 5.0, "ally_max_net_loss": 5.0, "kills": 0},
            ],
        },
        {
            "ev": "turn_end_state",
            "turn": 1,
            "actor": "P1",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
                {"actor": "P2", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 40, "max_hp": 50, "intent_total_dmg": 10, "intent_hits": 1, "powers": []}],
        },
        {
            "ev": "turn_end_state",
            "turn": 1,
            "actor": "P2",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
                {"actor": "P2", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 32, "max_hp": 50, "intent_total_dmg": 10, "intent_hits": 1, "powers": []}],
        },
        {
            "ev": "beam_candidates",
            "turn": 2,
            "actor_char": "IRONCLAD",
            "chosen_rank": 0,
            "margin_top1_top2": 15.0,
            "beam_nodes": 128,
            "candidates": [
                {"rank": 0, "final_score": 45.0, "self_net_loss": 0.0, "ally_max_net_loss": 0.0, "kills": 0},
                {"rank": 1, "final_score": 30.0, "self_net_loss": 5.0, "ally_max_net_loss": 5.0, "kills": 0},
            ],
        },
        {
            "ev": "turn_end_state",
            "turn": 2,
            "actor": "P1",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
                {"actor": "P2", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 20, "max_hp": 50, "intent_total_dmg": 10, "intent_hits": 1, "powers": []}],
        },
        {
            "ev": "turn_end_state",
            "turn": 2,
            "actor": "P2",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
                {"actor": "P2", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "hand": [], "powers": []},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 10, "max_hp": 50, "intent_total_dmg": 10, "intent_hits": 1, "powers": []}],
        },
        {
            "ev": "battle_end",
            "result": "win",
            "turns": 2,
            "final_players": [{"actor": "P1", "hp": 80, "max_hp": 80}, {"actor": "P2", "hp": 80, "max_hp": 80}],
        },
    ]
    (unit_dir / "battle-unit_dualbox.jsonl").write_text(
        "\n".join(json.dumps(e) for e in dualbox_events) + "\n", encoding="utf-8"
    )


def build_beam_overwrite_trace(beam_dir: Path) -> None:
    """Build a synthetic battle where each (turn, actor) has multiple len>=2 beam_candidates
    followed by a trailing len==1 EndTurn record, plus bare CARD.ID+0 hand entries."""
    beam_dir.mkdir(parents=True, exist_ok=True)
    events = [
        {
            "ev": "battle_start",
            "battle_id": "unit_beam_overwrite",
            "room_type": "monster",
            "players": [
                {"actor": "P1", "net_id": 201, "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80},
                {"actor": "P2", "net_id": 202, "character": "CHARACTER.SILENT", "hp": 70, "max_hp": 70},
            ],
            "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 44, "max_hp": 44}],
        },
        # P1: two len>=2 candidates with different margins (5.0 vs 25.0), then trailing EndTurn (len==1)
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 201,
            "chosen_rank": 0,
            "margin_top1_top2": 5.0,
            "beam_nodes": 64,
            "candidates": [
                {"rank": 0, "final_score": 30.0, "self_net_loss": 10.0, "ally_max_net_loss": 10.0, "kills": 0},
                {"rank": 1, "final_score": 25.0, "self_net_loss": 12.0, "ally_max_net_loss": 12.0, "kills": 0},
            ],
        },
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 201,
            "chosen_rank": 0,
            "margin_top1_top2": 25.0,
            "beam_nodes": 128,
            "candidates": [
                {"rank": 0, "final_score": 90.0, "self_net_loss": 0.0, "ally_max_net_loss": 0.0, "kills": 1},
                {"rank": 1, "final_score": 65.0, "self_net_loss": 5.0, "ally_max_net_loss": 5.0, "kills": 0},
                {"rank": 2, "final_score": 50.0, "self_net_loss": 8.0, "ally_max_net_loss": 8.0, "kills": 0},
            ],
        },
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 201,
            "chosen_rank": 0,
            "margin_top1_top2": 0.0,
            "beam_nodes": 1,
            "candidates": [
                {"rank": 0, "final_score": 0.0, "self_net_loss": 15.0, "ally_max_net_loss": 15.0, "kills": 0},
            ],
        },
        # P2: tie margin=12.0 (beam_nodes=32 vs 128), then trailing EndTurn (len==1)
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 202,
            "chosen_rank": 0,
            "margin_top1_top2": 12.0,
            "beam_nodes": 32,
            "candidates": [
                {"rank": 0, "final_score": 20.0, "self_net_loss": 10.0, "ally_max_net_loss": 10.0, "kills": 0},
                {"rank": 1, "final_score": 8.0, "self_net_loss": 14.0, "ally_max_net_loss": 14.0, "kills": 0},
            ],
        },
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 202,
            "chosen_rank": 0,
            "margin_top1_top2": 12.0,
            "beam_nodes": 128,
            "candidates": [
                {"rank": 0, "final_score": 60.0, "self_net_loss": 0.0, "ally_max_net_loss": 0.0, "kills": 1},
                {"rank": 1, "final_score": 48.0, "self_net_loss": 6.0, "ally_max_net_loss": 6.0, "kills": 0},
            ],
        },
        {
            "ev": "beam_candidates",
            "turn": 1,
            "actor_net_id": 202,
            "chosen_rank": 0,
            "margin_top1_top2": 0.0,
            "beam_nodes": 1,
            "candidates": [
                {"rank": 0, "final_score": 0.0, "self_net_loss": 12.0, "ally_max_net_loss": 12.0, "kills": 0},
            ],
        },
        {
            "ev": "turn_end_state",
            "turn": 1,
            "actor": "P1",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "ended_turn": True, "hand": [], "powers": []},
                {
                    "actor": "P2", "hp": 70, "max_hp": 70, "block": 0, "energy": 3, "ended_turn": False,
                    "hand": ["CARD.STRIKE_REGENT+0", "CARD.BASH+0", "CARD.DEFEND_SILENT+0"], "powers": [],
                },
            ],
            "enemies": [
                {
                    "id": "MONSTER.JAW_WORM", "hp": 30, "max_hp": 44, "intent_total_dmg": 10, "intent_hits": 1,
                    "powers": [{"id": "POWER.VULNERABLE_POWER", "amount": 1}],
                }
            ],
        },
        {
            "ev": "turn_end_state",
            "turn": 1,
            "actor": "P2",
            "players": [
                {"actor": "P1", "hp": 80, "max_hp": 80, "block": 5, "energy": 0, "ended_turn": True, "hand": [], "powers": []},
                {"actor": "P2", "hp": 70, "max_hp": 70, "block": 10, "energy": 0, "ended_turn": True, "hand": [], "powers": []},
            ],
            "enemies": [
                {"id": "MONSTER.JAW_WORM", "hp": 10, "max_hp": 44, "intent_total_dmg": 10, "intent_hits": 1, "powers": []}
            ],
        },
        {
            "ev": "battle_end",
            "result": "win",
            "turns": 1,
            "final_players": [{"actor": "P1", "hp": 80, "max_hp": 80}, {"actor": "P2", "hp": 70, "max_hp": 70}],
        },
    ]
    (beam_dir / "battle-unit_beam_overwrite.jsonl").write_text(
        "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8"
    )


def build_extra_replay_dir(extra_dir: Path, dup_primary_filename: str) -> None:
    """Create an extra trace dir with HumanArchive/ (4 files), root (8 files > quota),
    and 1 duplicate filename matching a file in primary_dir."""
    ha_dir = extra_dir / "HumanArchive"
    ha_dir.mkdir(parents=True, exist_ok=True)

    def write_battle(path: Path, bid: str, is_win: bool) -> None:
        events = [
            {
                "ev": "battle_start",
                "battle_id": bid,
                "room_type": "monster",
                "players": [
                    {"actor": "P1", "net_id": 301, "character": "CHARACTER.IRONCLAD", "hp": 80, "max_hp": 80},
                    {"actor": "P2", "net_id": 302, "character": "CHARACTER.SILENT", "hp": 70, "max_hp": 70},
                ],
                "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 44, "max_hp": 44}],
            },
        ]
        for turn in (1, 2):
            events.append({
                "ev": "turn_end_state",
                "turn": turn,
                "actor": "P1",
                "actor_control": "human_local" if is_win else "ai_p2",
                "party_size": 2,
                "players": [
                    {"actor": "P1", "hp": 75 if is_win else 25, "max_hp": 80, "block": 10 if is_win else 0, "energy": 0, "hand": ["CARD.BASH+0"], "powers": []},
                    {"actor": "P2", "hp": 65 if is_win else 15, "max_hp": 70, "block": 10 if is_win else 0, "energy": 2, "ended_turn": False, "hand": ["CARD.STRIKE_SILENT+0"], "powers": []},
                ],
                "enemies": [
                    {
                        "id": "MONSTER.JAW_WORM",
                        "hp": 20 if is_win else 40,
                        "max_hp": 44,
                        "intent_total_dmg": 8 if is_win else 22,
                        "intent_hits": 1,
                        "powers": [{"id": "POWER.WEAK_POWER", "amount": 1}] if is_win else [],
                    }
                ],
            })
        events.append({
            "ev": "battle_end",
            "result": "win" if is_win else "lose",
            "turns": 2,
            "final_players": [
                {"actor": "P1", "hp": 72 if is_win else 0, "max_hp": 80},
                {"actor": "P2", "hp": 62 if is_win else 0, "max_hp": 70},
            ],
        })
        path.write_text("\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8")

    for i in range(4):
        write_battle(ha_dir / f"battle-20260101-00000{i}-ha{i:02d}.jsonl", f"extra_ha_{i:02d}", (i % 2 == 0))
    for i in range(8):
        write_battle(extra_dir / f"battle-20260102-00000{i}-rt{i:02d}.jsonl", f"extra_rt_{i:02d}", (i % 2 == 0))
    # Duplicate filename present in primary_dir -> must be skipped in favor of primary_dir
    write_battle(extra_dir / dup_primary_filename, "dup_should_skip", True)


def _fmt_float_arr(arr: list[float]) -> str:
    return "new float[] { " + ", ".join(repr(float(v)) + "f" for v in arr) + " }"


CS_RUNNER_TEMPLATE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public static class Test5308Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static readonly float[][] NnueGoldenInputs = new float[][]
    {
__NNUE_GOLDEN_INPUTS__
    };
    static readonly double[] NnueGoldenOutputs = new double[]
    {
        __NNUE_GOLDEN_OUTPUTS__
    };

    static readonly int[] CaGoldenActorCls = new int[] { __CA_GOLDEN_CLS__ };
    static readonly int[] CaGoldenNumQ = new int[] { __CA_GOLDEN_NQ__ };
    static readonly int[] CaGoldenNumK = new int[] { __CA_GOLDEN_NK__ };
    static readonly float[][] CaGoldenQueries = new float[][]
    {
__CA_GOLDEN_Q__
    };
    static readonly float[][] CaGoldenKeys = new float[][]
    {
__CA_GOLDEN_K__
    };
    static readonly float[][] CaGoldenCtx = new float[][]
    {
__CA_GOLDEN_CTX__
    };
    static readonly double[] CaGoldenExpected = new double[]
    {
        __CA_GOLDEN_EXPECTED__
    };

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { modDir, scratchBin, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string[] args)
    {
        string frozenCaV4 = args[0];
        string frozenNnueV1 = args[1];
        string step0CaV5 = args[2];
        string step0NnueV2 = args[3];
        string trainedCaV5 = args[4];
        string trainedNnueV2 = args[5];

        string prevNnueEnv = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH");
        string prevCaEnv = Environment.GetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH");

        try
        {
            // ---- Step-0 Zero-Init Drift Check (C# v4 vs step-0 v5, v1 vs step-0 v2) ----
            float[] q = new float[CombatCrossAttnReranker5_226.QDim * 2];
            float[] kArr = new float[CombatCrossAttnReranker5_226.KDim * 2];
            for (int i = 0; i < q.Length; i++) q[i] = 0.15f * ((i % 5) - 2);
            for (int i = 0; i < kArr.Length; i++) kArr[i] = 0.11f * ((i % 4) - 1);
            float[] ctx15NonZero = new float[] {
                0.4f, 0.5f, 0.35f, 0.25f, 0f, 0.25f, 0.33f, 1f, 0f,
                0.666667f, 0.75f, 1.0f, 0.80f, 1.0f, 0.90f
            };

            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", frozenCaV4);
            bool okCaV4 = CombatCrossAttnReranker5_226.Reload();
            double caOutV4 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx15NonZero, 1);

            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", step0CaV5);
            bool okCaStep0 = CombatCrossAttnReranker5_226.Reload();
            double caOutStep0 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx15NonZero, 1);
            double caStep0Drift = Math.Abs(caOutV4 - caOutStep0);
            Check(okCaV4 && okCaStep0 && CombatCrossAttnReranker5_226.LoadedVersion == 5 && caStep0Drift < 1e-6,
                "Step-0 C# CrossAttn v5 vs frozen v4 zero-drift < 1e-6 (max_abs_diff=" + caStep0Drift.ToString("E3") + ")");

            float[] raw56NonZero = new float[56];
            for (int i = 0; i < 48; i++) raw56NonZero[i] = 0.2f * ((i % 4) + 1);
            raw56NonZero[48] = 0.75f; raw56NonZero[49] = 1.0f; raw56NonZero[50] = 0.67f; raw56NonZero[51] = 0.55f;
            raw56NonZero[52] = 0.40f; raw56NonZero[53] = 0.80f; raw56NonZero[54] = 1.0f; raw56NonZero[55] = 0.95f;

            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", frozenNnueV1);
            bool okNnueV1 = CombatNnueEvaluator5_193.Reload();
            double nnueOutV1 = 0.0;
            bool fV1Ok = CombatNnueEvaluator5_193.ForwardRaw(raw56NonZero, out nnueOutV1);

            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", step0NnueV2);
            bool okNnueStep0 = CombatNnueEvaluator5_193.Reload();
            double nnueOutStep0 = 0.0;
            bool fStep0Ok = CombatNnueEvaluator5_193.ForwardRaw(raw56NonZero, out nnueOutStep0);
            double nnueStep0Drift = Math.Abs(nnueOutV1 - nnueOutStep0);
            Check(okNnueV1 && okNnueStep0 && fV1Ok && fStep0Ok && CombatNnueEvaluator5_193.LoadedVersion == 2 && nnueStep0Drift < 1e-6,
                "Step-0 C# NNUE v2 vs frozen v1 zero-drift < 1e-6 (max_abs_diff=" + nnueStep0Drift.ToString("E3") + ")");

            // ---- Trained v5 CrossAttn & v2 NNUE Golden Sample Numerical Parity (< 1e-5) ----
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", trainedCaV5);
            bool okCaTrained = CombatCrossAttnReranker5_226.Reload();
            Check(okCaTrained && CombatCrossAttnReranker5_226.LoadedVersion == 5,
                "Loaded trained CrossAttn v5 via AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH");

            double caMaxDiff = 0.0;
            for (int i = 0; i < CaGoldenExpected.Length; i++)
            {
                double pred = CombatCrossAttnReranker5_226.ForwardRaw(
                    CaGoldenQueries[i], CaGoldenNumQ[i],
                    CaGoldenKeys[i], CaGoldenNumK[i],
                    CaGoldenCtx[i], CaGoldenActorCls[i]);
                double diff = Math.Abs(pred - CaGoldenExpected[i]);
                if (diff > caMaxDiff) caMaxDiff = diff;
            }
            Console.WriteLine("[METRIC] CA_V5_GOLDEN_MAX_ABS_DIFF=" + caMaxDiff.ToString("E6"));
            Check(CaGoldenExpected.Length >= 5 && caMaxDiff < 1e-5,
                "Trained CrossAttn v5 C#<->Python golden_samples parity < 1e-5 (n=" + CaGoldenExpected.Length + ", max_abs_diff=" + caMaxDiff.ToString("E3") + ")");

            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", trainedNnueV2);
            bool okNnueTrained = CombatNnueEvaluator5_193.Reload();
            Check(okNnueTrained && CombatNnueEvaluator5_193.LoadedVersion == 2,
                "Loaded trained NNUE v2 via AITEAMMATE_NNUE_WEIGHTS_PATH");

            double nnueMaxDiff = 0.0;
            for (int i = 0; i < NnueGoldenOutputs.Length; i++)
            {
                double pred = 0.0;
                bool ok = CombatNnueEvaluator5_193.ForwardNormalized(NnueGoldenInputs[i], out pred);
                Check(ok, "Trained NNUE v2 golden sample #" + i + " ForwardNormalized succeeded (56-dim)");
                double diff = Math.Abs(pred - NnueGoldenOutputs[i]);
                if (diff > nnueMaxDiff) nnueMaxDiff = diff;
            }
            Console.WriteLine("[METRIC] NNUE_V2_GOLDEN_MAX_ABS_DIFF=" + nnueMaxDiff.ToString("E6"));
            Check(NnueGoldenOutputs.Length >= 5 && nnueMaxDiff < 1e-5,
                "Trained NNUE v2 C#<->Python golden_samples parity < 1e-5 (n=" + NnueGoldenOutputs.Length + ", max_abs_diff=" + nnueMaxDiff.ToString("E3") + ")");

            // ---- Offline C# CombatState with non-zero coop teammate state ----
            CombatState fakeCs = Uninit<CombatState>();
            Player p1 = Uninit<Player>();
            SetFieldOrProp(p1, "<NetId>k__BackingField", 1001UL);
            Creature c1 = Uninit<Creature>();
            SetFieldOrProp(c1, "_currentHp", 68);
            SetFieldOrProp(c1, "_maxHp", 80);
            SetFieldOrProp(c1, "_block", 12);
            SetFieldOrProp(c1, "_powers", new List<PowerModel>());
            SetFieldOrProp(c1, "<Player>k__BackingField", p1);
            SetFieldOrProp(p1, "<Creature>k__BackingField", c1);

            Player p2 = Uninit<Player>();
            SetFieldOrProp(p2, "<NetId>k__BackingField", 1002UL);
            Creature c2 = Uninit<Creature>();
            SetFieldOrProp(c2, "_currentHp", 30);
            SetFieldOrProp(c2, "_maxHp", 60);
            SetFieldOrProp(c2, "_block", 15);
            SetFieldOrProp(c2, "_powers", new List<PowerModel>());
            SetFieldOrProp(c2, "<Player>k__BackingField", p2);
            SetFieldOrProp(p2, "<Creature>k__BackingField", c2);

            Creature e1 = Uninit<Creature>();
            SetFieldOrProp(e1, "_currentHp", 45);
            SetFieldOrProp(e1, "_maxHp", 60);
            SetFieldOrProp(e1, "_block", 0);
            SetFieldOrProp(e1, "_powers", new List<PowerModel>());

            SetFieldOrProp(fakeCs, "_allies", new List<Creature> { c1, c2 });
            SetFieldOrProp(fakeCs, "_enemies", new List<Creature> { e1 });

            var sim = new LearnedValueStore.SimCombatOverlay();
            sim.SimTeamBlockGained = 10;
            sim.SimAddedVulnerable.Add(e1);

            CombatCrossAttnReranker5_226.CoopTeamSnapshot snap;
            CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(fakeCs, p1, sim, false, out snap);
            Check(snap.AliveAllies == 1 && snap.UnendedAllies == 1
                && Math.Abs(snap.AllyMeanHpRatio - 0.5f) < 1e-4
                && snap.AllyMeanBlock >= 24.9f
                && snap.TeamBlockSynergyActive
                && snap.SharedDebuffBurstPotential > 0.05f,
                "Offline C# CombatState ExtractCoopTeamSnapshot captures unended ally, HP/block, team_block_synergy & shared_debuff");

            float[] liveFeat56 = new float[56];
            CombatNnueEvaluator5_193.ExtractFeatures(fakeCs, p1, sim, 2, 12.0, 24.0, false, false, liveFeat56);
            bool liveFeatFinite = true;
            for (int i = 0; i < 56; i++)
            {
                if (float.IsNaN(liveFeat56[i]) || float.IsInfinity(liveFeat56[i])) liveFeatFinite = false;
            }
            double liveNnueVal = 0.0;
            bool liveNnueOk = CombatNnueEvaluator5_193.ForwardRaw(liveFeat56, out liveNnueVal);
            Check(liveFeatFinite && liveFeat56[50] > 0.2f && liveFeat56[51] > 0.4f && liveFeat56[52] > 0.3f
                && liveFeat56[53] > 0.05f && liveFeat56[54] > 0.5f
                && liveNnueOk && !double.IsNaN(liveNnueVal) && !double.IsInfinity(liveNnueVal) && Math.Abs(liveNnueVal) > 1e-7,
                "Offline C# CombatState NNUE v2 ExtractFeatures[50..54] non-zero & ForwardRaw finite/non-zero (val=" + liveNnueVal.ToString("F6") + ")");

            var beamNode = new NativeTacticalRlEngine.BeamNode();
            beamNode.Sim = sim;
            beamNode.Energy = 2;
            double liveCaRaw = 0.0;
            double liveCaRes = CombatCrossAttnReranker5_226.EvaluateCandidateResidual(fakeCs, p1, beamNode, out liveCaRaw);
            Check(!double.IsNaN(liveCaRes) && !double.IsInfinity(liveCaRes) && !double.IsNaN(liveCaRaw) && Math.Abs(liveCaRaw) > 1e-7,
                "Offline C# CombatState CrossAttn v5 EvaluateCandidateResidual finite/non-zero (raw=" + liveCaRaw.ToString("F6") + ", res=" + liveCaRes.ToString("F4") + ")");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", prevNnueEnv);
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", prevCaEnv);
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # Record initial SHA-256 of frozen weights
    check(FROZEN_CA.exists() and FROZEN_NNUE.exists(), "Frozen weights exist in mod/")
    init_ca_sha = sha256_file(FROZEN_CA)
    init_nnue_sha = sha256_file(FROZEN_NNUE)

    tmp_root = Path(tempfile.mkdtemp(prefix="test_5_308_"))
    cs_path = SCRATCH_DIR / "Test5308Runner.cs"
    exe_path = SCRATCH_DIR / "Test5308Runner.exe"
    rc_path = SCRATCH_DIR / "Test5308Runner.runtimeconfig.json"

    try:
        # =====================================================================
        # 1. Frozen Path Write-Protection Lock
        # =====================================================================
        trace_dir = tmp_root / "traces_mixed"
        build_synthetic_mixed_traces(trace_dir)

        r_ca_lock = run_py(CA_SCRIPT, ["--trace-dir", str(trace_dir), "--out", str(FROZEN_CA), "--epochs", "0"])
        r_nnue_lock = run_py(NNUE_SCRIPT, ["--trace-dir", str(trace_dir), "--out", str(FROZEN_NNUE), "--epochs", "0"])
        r_ca_mirror_lock = run_py(
            CA_SCRIPT,
            ["--trace-dir", str(trace_dir), "--out", str(tmp_root / "ok_ca.json"),
             "--mirror", r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\combat_cross_attn_weights.json",
             "--epochs", "0"],
        )
        r_nnue_dist_lock = run_py(
            NNUE_SCRIPT,
            ["--trace-dir", str(trace_dir), "--out", str(REPO / "dist" / "workshop_stage" / "nnue_value_weights.json"), "--epochs", "0"],
        )
        check(r_ca_lock.returncode == 2, f"Lock: train_combat_cross_attn refuses mod/ overwrite (rc={r_ca_lock.returncode})")
        check(r_nnue_lock.returncode == 2, f"Lock: train_nnue_value refuses mod/ overwrite (rc={r_nnue_lock.returncode})")
        check(r_ca_mirror_lock.returncode == 2, f"Lock: train_combat_cross_attn refuses \\mods\\AiTeammate mirror (rc={r_ca_mirror_lock.returncode})")
        check(r_nnue_dist_lock.returncode == 2, f"Lock: train_nnue_value refuses dist/ overwrite (rc={r_nnue_dist_lock.returncode})")
        check(sha256_file(FROZEN_CA) == init_ca_sha, "Lock: frozen combat_cross_attn_weights.json SHA-256 unchanged")
        check(sha256_file(FROZEN_NNUE) == init_nnue_sha, "Lock: frozen nnue_value_weights.json SHA-256 unchanged")

        # =====================================================================
        # 2. Mixed Old + v1.3 JSONL Feature Extraction & Dual-Box ExIt Matching
        # =====================================================================
        unit_dir = tmp_root / "traces_unit"
        build_exact_unit_check_traces(unit_dir)

        ca_tr, ca_va, _ = tca.build_samples_from_battles(str(unit_dir))
        all_ca = ca_tr + ca_va
        nnue_battles = tnv.load_battles(str(unit_dir))
        all_nnue = tnv.build_samples(nnue_battles)

        # Verify no NaN/Inf anywhere
        check(
            all(math.isfinite(x) for s in all_ca for x in s["ctx"])
            and all(math.isfinite(x) for s in all_nnue for x in s["x"]),
            "Mixed JSONL: all extracted CrossAttn ctx(15) & NNUE x(56) values are finite",
        )

        # Legacy sample: ctx[9..14] all 0.0, NNUE f[48..50,53..55] all 0.0
        leg_ca = next(s for s in all_ca if s["battle_id"] == "unit_legacy")
        check(len(leg_ca["ctx"]) == 15 and all(abs(x) < 1e-6 for x in leg_ca["ctx"][9:15]),
              f"Legacy JSONL: CrossAttn ctx[9..14] zero-padded cleanly ({leg_ca['ctx'][9:15]})")
        leg_nnue = next(s for s in all_nnue if "unit_legacy" in s["battle"])
        check(len(leg_nnue["x"]) == 56 and abs(leg_nnue["x"][48]) < 1e-6 and abs(leg_nnue["x"][49]) < 1e-6
              and abs(leg_nnue["x"][50]) < 1e-6 and abs(leg_nnue["x"][53]) < 1e-6
              and abs(leg_nnue["x"][54]) < 1e-6 and abs(leg_nnue["x"][55]) < 1e-6,
              "Legacy JSONL: NNUE v2 coop fields degrade safely without error")

        # Exact v1.3 4P sample verification
        v13_ca = next(s for s in all_ca if s["battle_id"] == "unit_v13_exact")
        exp_ctx = [2.0 / 3.0, 25.0 / 40.0, 1.0, 0.80, 1.0, 1.0]
        ca_feat_err = max(abs(a - b) for a, b in zip(v13_ca["ctx"][9:15], exp_ctx))
        check(ca_feat_err < 1e-6, f"v1.3 exact CrossAttn ctx[9..14] matches spec (< 1e-6, err={ca_feat_err:.2e})")

        v13_nnue = next(s for s in all_nnue if "unit_v13_exact" in s["battle"])
        exp_nnue_coop = [25.0 / 60.0, 1.0, 2.0 / 3.0, 0.50, 20.0 / 60.0, 0.80, 1.0, 1.0]
        nnue_feat_err = max(abs(a - b) for a, b in zip(v13_nnue["x"][48:56], exp_nnue_coop))
        check(nnue_feat_err < 1e-6, f"v1.3 exact NNUE f[48..55] matches spec (< 1e-6, err={nnue_feat_err:.2e})")

        # Same-class dual-box anti-cross-slot ExIt matching
        dual_samples = {(s["turn"], s["actor"]): s for s in all_ca if s["battle_id"] == "unit_dualbox"}
        check(
            (not dual_samples[(1, "P1")]["has_exit"])
            and dual_samples[(1, "P2")]["has_exit"]
            and (not dual_samples[(2, "P1")]["has_exit"])
            and (not dual_samples[(2, "P2")]["has_exit"]),
            "Dual-box same-class ExIt matching: net_id=1002 hits P2 only; ambiguous char-only fallback rejected",
        )

        # =====================================================================
        # 3. Step-0 Zero-Init Zero-Drift (Python + C#)
        # =====================================================================
        step0_ca_path = tmp_root / "ca_v5_step0.json"
        step0_nnue_path = tmp_root / "nnue_v2_step0.json"

        rc_ca0 = run_py(CA_SCRIPT, [
            "--trace-dir", str(trace_dir),
            "--init-from", str(FROZEN_CA),
            "--epochs", "0",
            "--out", str(step0_ca_path),
        ])
        check(rc_ca0.returncode == 0 and step0_ca_path.exists(),
              f"Step-0 CrossAttn v5 export succeeded (rc={rc_ca0.returncode})")
        if rc_ca0.returncode != 0:
            print(rc_ca0.stdout, rc_ca0.stderr)

        rc_nnue0 = run_py(NNUE_SCRIPT, [
            "--trace-dir", str(trace_dir),
            "--init-from", str(FROZEN_NNUE),
            "--epochs", "0",
            "--out", str(step0_nnue_path),
        ])
        check(rc_nnue0.returncode == 0 and step0_nnue_path.exists(),
              f"Step-0 NNUE v2 export succeeded (rc={rc_nnue0.returncode})")
        if rc_nnue0.returncode != 0:
            print(rc_nnue0.stdout, rc_nnue0.stderr)

        # Python-side step-0 zero-drift check with non-zero coop features
        v4_raw = json.loads(FROZEN_CA.read_text(encoding="utf-8"))
        v5_step0_raw = json.loads(step0_ca_path.read_text(encoding="utf-8"))
        check(v5_step0_raw["monster_vocab"] == v4_raw["monster_vocab"],
              "Step-0 CrossAttn preserves frozen v4 monster_vocab order 1:1")

        # Forward v4 manually vs v5 step-0 with non-zero ctx[9..14]
        v5_net_step0, _, _, _, _ = tca.load_init_weights(str(step0_ca_path))
        v4_net_as_v5, _, _, _, _ = tca.load_init_weights(str(FROZEN_CA))
        sample_zero_coop = {
            "queries": [[0.1 * ((i % 5) - 2) for i in range(24)], [0.08 * ((i % 4) - 1) for i in range(24)]],
            "keys": [[0.12 * ((i % 3) - 1) for i in range(24)]],
            "ctx": [0.4, 0.5, 0.3, 0.2, 0.0, 0.25, 0.33, 1.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0],
            "actor_cls": 1,
        }
        sample_nonzero_coop = dict(sample_zero_coop)
        sample_nonzero_coop["ctx"] = [0.4, 0.5, 0.3, 0.2, 0.0, 0.25, 0.33, 1.0, 0.0, 1.0, 0.9, 1.0, 0.8, 1.0, 0.95]
        py_ca_v4, _ = tca.forward_sample(v4_net_as_v5, sample_zero_coop)
        py_ca_v5_step0, _ = tca.forward_sample(v5_net_step0, sample_nonzero_coop)
        py_ca_drift = abs(py_ca_v4 - py_ca_v5_step0)
        check(py_ca_drift < 1e-6, f"Step-0 Python CrossAttn v5 vs v4 zero-drift < 1e-6 (err={py_ca_drift:.2e})")

        v1_net_as_v2, v1_mean, v1_std, _, _, _, _ = tnv.load_init_weights(str(FROZEN_NNUE))
        v2_net_step0, v2_mean0, v2_std0, _, _, _, _ = tnv.load_init_weights(str(step0_nnue_path))
        raw56 = [0.2 * ((i % 4) + 1) for i in range(48)] + [0.75, 1.0, 0.67, 0.55, 0.40, 0.80, 1.0, 0.95]
        z_v1 = [tnv.f32(tnv.clamp((raw56[i] - v1_mean[i]) / v1_std[i], -5.0, 5.0)) for i in range(48)] + [0.0] * 8
        z_v2 = [tnv.f32(tnv.clamp((raw56[i] - v2_mean0[i]) / v2_std0[i], -5.0, 5.0)) for i in range(56)]
        py_nnue_v1 = tnv.forward(v1_net_as_v2, z_v1)[0]
        py_nnue_v2_step0 = tnv.forward(v2_net_step0, z_v2)[0]
        py_nnue_drift = abs(py_nnue_v1 - py_nnue_v2_step0)
        check(py_nnue_drift < 1e-6, f"Step-0 Python NNUE v2 vs v1 zero-drift < 1e-6 (err={py_nnue_drift:.2e})")

        # =====================================================================
        # 4. Warm-Start Training (--epochs 3) + C#<->Python Alignment (< 1e-5)
        # =====================================================================
        trained_ca_path = tmp_root / "ca_v5_trained.json"
        trained_nnue_path = tmp_root / "nnue_v2_trained.json"

        rc_ca_tr = run_py(CA_SCRIPT, [
            "--trace-dir", str(trace_dir),
            "--init-from", str(FROZEN_CA),
            "--epochs", "3",
            "--lr", "0.005",
            "--out", str(trained_ca_path),
        ])
        check(rc_ca_tr.returncode == 0 and trained_ca_path.exists(),
              f"Warm-start CrossAttn v5 training (--epochs 3) succeeded (rc={rc_ca_tr.returncode})")
        if rc_ca_tr.returncode != 0:
            print(rc_ca_tr.stdout, rc_ca_tr.stderr)

        rc_nnue_tr = run_py(NNUE_SCRIPT, [
            "--trace-dir", str(trace_dir),
            "--init-from", str(FROZEN_NNUE),
            "--epochs", "3",
            "--lr", "0.01",
            "--out", str(trained_nnue_path),
        ])
        check(rc_nnue_tr.returncode == 0 and trained_nnue_path.exists(),
              f"Warm-start NNUE v2 training (--epochs 3) succeeded (rc={rc_nnue_tr.returncode})")
        if rc_nnue_tr.returncode != 0:
            print(rc_nnue_tr.stdout, rc_nnue_tr.stderr)

        ca_tr_json = json.loads(trained_ca_path.read_text(encoding="utf-8"))
        nnue_tr_json = json.loads(trained_nnue_path.read_text(encoding="utf-8"))

        check(ca_tr_json.get("combat_cross_attn_version") == 5
              and ca_tr_json.get("schema") == "aiteammate_combat_cross_attn_reranker_v5"
              and len(ca_tr_json.get("w_rho1", [])) == 2016,
              "Trained CrossAttn JSON has version=5, v5 schema, and len(w_rho1)==2016")
        check(nnue_tr_json.get("nnue_version") == 2
              and len(nnue_tr_json.get("w1", [])) == 3584
              and len(nnue_tr_json.get("feature_names", [])) == 56,
              "Trained NNUE JSON has version=2, len(w1)==3584, and 56 feature_names")

        # Verify gradients flowed into newly added columns w_rho1[:, 57:63] and w1[:, 48:56]
        w_rho1 = ca_tr_json["w_rho1"]
        new_ca_cols = [w_rho1[r * 63 + c] for r in range(32) for c in range(57, 63)]
        check(all(math.isfinite(v) for v in new_ca_cols) and any(abs(v) > 1e-6 for v in new_ca_cols),
              f"CrossAttn w_rho1[:, 57:63] finite & non-zero after training (max_abs={max(abs(v) for v in new_ca_cols):.6f})")

        w1 = nnue_tr_json["w1"]
        new_nnue_cols = [w1[o * 56 + c] for o in range(64) for c in range(48, 56)]
        check(all(math.isfinite(v) for v in new_nnue_cols) and any(abs(v) > 1e-6 for v in new_nnue_cols),
              f"NNUE w1[:, 48:56] finite & non-zero after training (max_abs={max(abs(v) for v in new_nnue_cols):.6f})")

        ca_metrics = ca_tr_json.get("metrics", {})
        check(
            "val_pairwise_acc" in ca_metrics
            and "val_top1_top2_acc" in ca_metrics
            and "exit_matched_samples" in ca_metrics
            and int(ca_metrics["exit_matched_samples"]) > 0,
            f"CrossAttn metrics include val_pairwise_acc={ca_metrics.get('val_pairwise_acc')}, "
            f"val_top1_top2_acc={ca_metrics.get('val_top1_top2_acc')}, "
            f"exit_matched_samples={ca_metrics.get('exit_matched_samples')}",
        )

        # Compile & execute C# Test5308Runner
        ca_gold = ca_tr_json.get("golden_samples", [])
        nnue_gold = nnue_tr_json.get("golden_samples", [])
        check(len(ca_gold) >= 5 and len(nnue_gold) >= 5,
              f"Golden samples populated (CA={len(ca_gold)}, NNUE={len(nnue_gold)})")

        nnue_g_inputs = ",\n".join("        " + _fmt_float_arr(g["input"]) for g in nnue_gold)
        nnue_g_outputs = ", ".join(repr(float(g["output"])) for g in nnue_gold)

        ca_g_cls = ", ".join(str(int(g.get("actor_cls", 0))) for g in ca_gold)
        ca_g_nq = ", ".join(str(len(g["queries"])) for g in ca_gold)
        ca_g_nk = ", ".join(str(len(g["keys"])) for g in ca_gold)
        ca_g_q = ",\n".join(
            "        " + _fmt_float_arr([x for row in g["queries"] for x in row]) for g in ca_gold
        )
        ca_g_k = ",\n".join(
            "        " + _fmt_float_arr([x for row in g["keys"] for x in row]) for g in ca_gold
        )
        ca_g_ctx = ",\n".join("        " + _fmt_float_arr(g["ctx"]) for g in ca_gold)
        ca_g_exp = ", ".join(repr(float(g["expected"])) for g in ca_gold)

        cs_code = (
            CS_RUNNER_TEMPLATE
            .replace("__NNUE_GOLDEN_INPUTS__", nnue_g_inputs)
            .replace("__NNUE_GOLDEN_OUTPUTS__", nnue_g_outputs)
            .replace("__CA_GOLDEN_CLS__", ca_g_cls)
            .replace("__CA_GOLDEN_NQ__", ca_g_nq)
            .replace("__CA_GOLDEN_NK__", ca_g_nk)
            .replace("__CA_GOLDEN_Q__", ca_g_q)
            .replace("__CA_GOLDEN_K__", ca_g_k)
            .replace("__CA_GOLDEN_CTX__", ca_g_ctx)
            .replace("__CA_GOLDEN_EXPECTED__", ca_g_exp)
        )

        SCRATCH_DIR.mkdir(parents=True, exist_ok=True)
        cs_path.write_text(cs_code, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if comp.stdout:
            print(comp.stdout)
        if comp.stderr:
            print(comp.stderr)
        check(comp.returncode == 0, f"C# Test5308Runner compiled cleanly (rc={comp.returncode})")

        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                }
            }), encoding="utf-8")
            run_args = [
                DOTNET, "exec", str(exe_path),
                str(FROZEN_CA), str(FROZEN_NNUE),
                str(step0_ca_path), str(step0_nnue_path),
                str(trained_ca_path), str(trained_nnue_path),
            ]
            proc = subprocess.run(run_args, capture_output=True, text=True, encoding="utf-8", errors="replace")
            if proc.stdout:
                print(proc.stdout)
            if proc.stderr:
                print(proc.stderr)
            check(proc.returncode == 0, f"C# Test5308Runner passed all runtime assertions (rc={proc.returncode})")

        # =====================================================================
        # 5. Multi-beam_candidates best-margin selection (no EndTurn overwrite)
        #    + bare CARD.ID+0 attack detection
        # =====================================================================
        beam_dir = tmp_root / "traces_beam_best"
        build_beam_overwrite_trace(beam_dir)
        b_tr, b_va, _ = tca.build_samples_from_battles(str(beam_dir), exit_weight=0.35, exit_blend=0.15)
        b_all = {(s["turn"], s["actor"]): s for s in (b_tr + b_va)}
        check(
            len(b_all) == 2 and all(s["has_exit"] for s in b_all.values()),
            f"Beam candidates best-margin selection: exit_matched=2/2 (got {sum(1 for s in b_all.values() if s['has_exit'])}/{len(b_all)})",
        )
        p1_b = b_all[(1, "P1")]
        p2_b = b_all[(1, "P2")]
        # P1 winning record: margin=25.0, beam_nodes=128 (vs margin=5.0, beam_nodes=64 and EndTurn len=1)
        # Expected y_exit = tanh((90 - 205/3)/40)*0.5 + 0.25; y = 0.85*1.0 + 0.15*y_exit
        exp_p1_adv = 90.0 - (90.0 + 65.0 + 50.0) / 3.0
        exp_p1_y_exit = math.tanh(exp_p1_adv / 40.0) * 0.5 + 0.25
        exp_p1_y = 0.85 * 1.0 + 0.15 * exp_p1_y_exit
        check(
            abs(p1_b["y"] - exp_p1_y) < 1e-5 and p1_b["w"] > 1.30 * 1.34,
            f"Beam P1 selected max-margin (25.0) record instead of margin=5.0 or trailing EndTurn (y={p1_b['y']:.5f}, w={p1_b['w']:.4f})",
        )
        # P2 tie-break: same margin=12.0, beam_nodes=128 (kills=1) beats beam_nodes=32 (kills=0)
        exp_p2_y_exit = math.tanh(6.0 / 40.0) * 0.5 + 0.25
        exp_p2_y = 0.85 * 1.0 + 0.15 * exp_p2_y_exit
        check(
            abs(p2_b["y"] - exp_p2_y) < 1e-5,
            f"Beam P2 tie-break selected larger beam_nodes=128 over 32 (y={p2_b['y']:.5f}, exp={exp_p2_y:.5f})",
        )
        # Bare CARD.STRIKE_REGENT+0 & CARD.BASH+0 (2 attack cards + 1 unended ally -> 0.50)
        check(
            abs(p1_b["ctx"][12] - 0.50) < 1e-6,
            f"Bare CARD.ID+0 attack detection in CrossAttn ctx[12] == 0.50 (got {p1_b['ctx'][12]:.4f})",
        )
        b_nnue = tnv.build_samples(tnv.load_battles(str(beam_dir)))
        p1_bn = next(s for s in b_nnue if abs(s["x"][50] - (1.0 / 3.0)) < 1e-5)
        check(
            abs(p1_bn["x"][53] - 0.50) < 1e-6,
            f"Bare CARD.ID+0 attack detection in NNUE f[53] == 0.50 (got {p1_bn['x'][53]:.4f})",
        )

        # =====================================================================
        # 6. Multi-directory replay mixing (--extra-trace-dir, --extra-max-files 3, --primary-weight-mult 2.5)
        # =====================================================================
        extra_dir = tmp_root / "traces_extra"
        build_extra_replay_dir(extra_dir, dup_primary_filename="battle-legacy_b00.jsonl")

        # Verify weight scaling in-memory
        m_ca_tr1, m_ca_va1, _ = tca.build_samples_from_battles(
            str(trace_dir), extra_trace_dirs=[str(extra_dir)], extra_max_files=3, primary_weight_mult=1.0, seed=5229
        )
        m_ca_tr2, m_ca_va2, _ = tca.build_samples_from_battles(
            str(trace_dir), extra_trace_dirs=[str(extra_dir)], extra_max_files=3, primary_weight_mult=2.5, seed=5229
        )
        ca_prim_1 = [s["w"] for s in (m_ca_tr1 + m_ca_va1) if s.get("is_primary")]
        ca_prim_2 = [s["w"] for s in (m_ca_tr2 + m_ca_va2) if s.get("is_primary")]
        ca_ext_1 = [s["w"] for s in (m_ca_tr1 + m_ca_va1) if not s.get("is_primary")]
        ca_ext_2 = [s["w"] for s in (m_ca_tr2 + m_ca_va2) if not s.get("is_primary")]
        check(
            len(ca_prim_1) == len(ca_prim_2) > 0 and len(ca_ext_1) == len(ca_ext_2) > 0
            and all(abs(b - 2.5 * a) < 1e-6 for a, b in zip(ca_prim_1, ca_prim_2))
            and all(abs(b - a) < 1e-6 for a, b in zip(ca_ext_1, ca_ext_2)),
            "CrossAttn --primary-weight-mult 2.5 scales primary weights 2.5x while keeping extra weights 1.0x",
        )

        ca_mix_1 = tmp_root / "ca_mix_1.json"
        ca_mix_2 = tmp_root / "ca_mix_2.json"
        nnue_mix_1 = tmp_root / "nnue_mix_1.json"
        nnue_mix_2 = tmp_root / "nnue_mix_2.json"
        mix_ca_args = [
            "--trace-dir", str(trace_dir),
            "--extra-trace-dir", str(extra_dir),
            "--extra-max-files", "3",
            "--primary-weight-mult", "2.5",
            "--init-from", str(FROZEN_CA),
            "--epochs", "2",
            "--seed", "5229",
        ]
        mix_nnue_args = [
            "--trace-dir", str(trace_dir),
            "--extra-trace-dir", str(extra_dir),
            "--extra-max-files", "3",
            "--primary-weight-mult", "2.5",
            "--init-from", str(FROZEN_NNUE),
            "--epochs", "2",
            "--seed", "5193",
        ]
        rc_ca_m1 = run_py(CA_SCRIPT, mix_ca_args + ["--out", str(ca_mix_1)])
        rc_ca_m2 = run_py(CA_SCRIPT, mix_ca_args + ["--out", str(ca_mix_2)])
        rc_nn_m1 = run_py(NNUE_SCRIPT, mix_nnue_args + ["--out", str(nnue_mix_1)])
        rc_nn_m2 = run_py(NNUE_SCRIPT, mix_nnue_args + ["--out", str(nnue_mix_2)])
        check(
            rc_ca_m1.returncode == 0 and rc_ca_m2.returncode == 0
            and rc_nn_m1.returncode == 0 and rc_nn_m2.returncode == 0,
            "Multi-dir replay mixing CLI runs succeeded for both CrossAttn & NNUE",
        )
        if rc_ca_m1.returncode != 0:
            print(rc_ca_m1.stdout, rc_ca_m1.stderr)
        if rc_nn_m1.returncode != 0:
            print(rc_nn_m1.stdout, rc_nn_m1.stderr)

        ca_j1 = json.loads(ca_mix_1.read_text(encoding="utf-8"))
        ca_j2 = json.loads(ca_mix_2.read_text(encoding="utf-8"))
        nn_j1 = json.loads(nnue_mix_1.read_text(encoding="utf-8"))
        nn_j2 = json.loads(nnue_mix_2.read_text(encoding="utf-8"))
        cm1, cm2 = ca_j1["metrics"], ca_j2["metrics"]
        nm1, nm2 = nn_j1["metrics"], nn_j2["metrics"]

        check(
            cm1["primary_files"] == 24 and 1 <= cm1["extra_files"] <= 3
            and cm1["primary_samples"] > 0 and cm1["extra_samples"] > 0
            and cm1["primary_samples"] + cm1["extra_samples"] == cm1["train_samples"] + cm1["val_samples"]
            and abs(cm1["primary_weight_mult"] - 2.5) < 1e-6,
            f"CrossAttn mix metrics valid & deduped: {cm1}",
        )
        check(
            nm1["primary_files"] == 24 and 1 <= nm1["extra_files"] <= 3
            and nm1["primary_samples"] > 0 and nm1["extra_samples"] > 0
            and nm1["primary_samples"] + nm1["extra_samples"] == nm1["train_samples"] + nm1["val_samples"]
            and abs(nm1["primary_weight_mult"] - 2.5) < 1e-6,
            f"NNUE mix metrics valid & deduped: {nm1}",
        )
        check(
            ca_j1["w_rho1"] == ca_j2["w_rho1"] and cm1 == cm2
            and nn_j1["w1"] == nn_j2["w1"] and nm1 == nm2,
            "Multi-dir sampling & training 100% deterministic across repeated runs",
        )
        check(
            all(math.isfinite(v) for k in ("w_q", "w_k", "w_v", "w_rho1", "w_rho2", "w_rho2_cls") for v in ca_j1[k])
            and all(math.isfinite(v) for k in ("w1", "b1", "w2", "b2", "w3", "b3") for v in nn_j1[k]),
            "Multi-dir exported weights finite (no NaN/Inf)",
        )
        r_ca_mix_lock = run_py(CA_SCRIPT, mix_ca_args + ["--out", str(FROZEN_CA)])
        r_nn_mix_lock = run_py(NNUE_SCRIPT, mix_nnue_args + ["--out", str(FROZEN_NNUE)])
        check(
            r_ca_mix_lock.returncode == 2 and r_nn_mix_lock.returncode == 2,
            "Frozen path write-protection lock still enforced with multi-dir flags",
        )

        # Final frozen SHA-256 verification
        check(sha256_file(FROZEN_CA) == init_ca_sha, "Final check: frozen combat_cross_attn_weights.json SHA-256 intact")
        check(sha256_file(FROZEN_NNUE) == init_nnue_sha, "Final check: frozen nnue_value_weights.json SHA-256 intact")

    finally:
        # 5. Cleanup scratch/bin/Test5308* and temporary directories
        for p in SCRATCH_DIR.glob("Test5308*"):
            try:
                p.unlink()
            except OSError:
                pass
        shutil.rmtree(tmp_root, ignore_errors=True)

    print(f"\n[test_5_308_v13_training_pipeline_and_zero_init] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
