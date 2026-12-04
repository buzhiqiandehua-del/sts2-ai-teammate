#!/usr/bin/env python3
"""Directive #5.193 Task 2 - offline NNUE-style terminal value trainer.

Pure standard library.  Reads real BattleTraces JSONL files, builds a 48-dim
state vector at every ``turn_start`` decision point, trains a tiny
48 -> 64 -> 32 -> 1 network with mini-batch Adam, and exports a flat JSON
weight file consumed by ``src/CombatNnueEvaluator5_193.cs``.

The trace format does not expose every live-combat scalar (Osty HP, orb count,
exhaust pile, exact intent target).  Those dimensions are deterministically
approximated as 0 / self-block-only so that the Python contract stays aligned
with the C# feature order and the C# live extractor can simply read real values
where the game does provide them.
"""

from __future__ import annotations

import argparse
import collections
import glob
import json
import math
import os
import random
import struct
import sys
import time

try:
    import numpy as np
    HAS_NUMPY = True
except ImportError:
    np = None
    HAS_NUMPY = False

_THIS_DIR = os.path.dirname(os.path.abspath(__file__))
if _THIS_DIR not in sys.path:
    sys.path.insert(0, _THIS_DIR)
from train_from_traces import (
    apply_party_balance_to_samples,
    compute_recency_weight,
    format_recency_stats,
    is_human_archive_path,
)

VERSION = 1
INPUT_DIM = 48
HIDDEN1 = 64
HIDDEN2 = 32
WEIGHT_COUNT = 5249
ALPHA = 15.0
SCALE = 1.0
GAMMA = 0.92

FEATURE_NAMES = [
    "self_hp_ratio", "self_max_hp_norm", "self_block_norm", "self_energy_norm",
    "self_str", "self_dex", "self_focus", "self_osty_hp_norm",
    "self_osty_max_hp_norm", "self_orb_count_norm", "self_stars_norm", "self_hand_n",
    "self_draw_n", "self_discard_n", "self_exhaust_n", "self_deck_size_norm",
    "ally_alive", "ally_hp_ratio", "ally_block_norm", "team_hp_ratio",
    "team_min_hp_ratio", "party_size_norm",
    "enemies_alive_norm", "enemies_total_hp_norm", "enemy_min_hp_norm", "net_incoming_dmg_norm",
    "raw_incoming_dmg_norm", "is_lethal_incoming", "is_lethal_available", "enemy_max_str",
    "enemy_total_block_norm", "enemy_vuln_any", "enemy_weak_any", "enemy_poison_norm", "enemy_doom_ratio",
    "enemy_slippery_norm", "enemy_hive_norm", "enemy_burrowed_block_norm", "enemy_skittish_any",
    "enemy_illusion_any", "enemy_asleep_any", "enemy_hard_to_kill_any",
    "turn_norm", "act_norm", "room_is_elite", "room_is_boss", "potions_held_norm", "sim_cards_played_norm",
]
assert len(FEATURE_NAMES) == INPUT_DIM

ACT2_IDS = {
    "MONSTER.ENTOMANCER", "MONSTER.THE_OBSCURA", "MONSTER.PARAFRIGHT",
    "MONSTER.EXOSKELETON", "MONSTER.TUNNELER", "MONSTER.CHOMPER", "MONSTER.HUNTER_KILLER",
    "MONSTER.BYRDonis".upper(), "MONSTER.CALCIFIED_CULTIST", "MONSTER.DAMP_CULTIST",
    "MONSTER.FOSSIL_STALKER", "MONSTER.FLYCONID", "MONSTER.FOGMOG",
    "MONSTER.LAGAVULIN_MATRIARCH", "MONSTER.PHROG_PARASITE", "MONSTER.SLITHERING_STRANGLER",
    "MONSTER.SOUL_FYSH", "MONSTER.TERROR_EEL", "MONSTER.VINE_SHAMBLER",
    "MONSTER.WATERFALL_GIANT", "MONSTER.CUBEX_CONSTRUCT", "MONSTER.PUNCH_CONSTRUCT",
    "MONSTER.RUBY_RAIDER", "MONSTER.ASSASSIN_RUBY_RAIDER", "MONSTER.AXE_RUBY_RAIDER",
    "MONSTER.BRUTE_RUBY_RAIDER", "MONSTER.CROSSBOW_RUBY_RAIDER", "MONSTER.TRACKER_RUBY_RAIDER",
}
ACT2_BOSS_TOKENS = (
    "THE_INSATIABLE", "KNOWLEDGE_DEMON", "CRUSHER", "ROCKET", "DECIMILLIPEDE",
)
ACT3_BOSS_TOKENS = (
    "TEST_SUBJECT", "AEONGLASS", "QUEEN", "TORCH_HEAD_AMALGAM",
)
ACT2_BOSS_IDS = {
    "MONSTER.THE_INSATIABLE", "MONSTER.KNOWLEDGE_DEMON",
    "MONSTER.CRUSHER", "MONSTER.ROCKET", "MONSTER.DECIMILLIPEDE",
    "MONSTER.DECIMILLIPEDE_SEGMENT_FRONT", "MONSTER.DECIMILLIPEDE_SEGMENT_MIDDLE", "MONSTER.DECIMILLIPEDE_SEGMENT_BACK",
}
ACT3_BOSS_IDS = {
    "MONSTER.TEST_SUBJECT", "MONSTER.AEONGLASS", "MONSTER.QUEEN", "MONSTER.TORCH_HEAD_AMALGAM",
}
BOSS_IDS = {
    "MONSTER.CEREMONIAL_BEAST", "MONSTER.LAGAVULIN_MATRIARCH", "MONSTER.THE_GUARD",
    "MONSTER.TIME_EATER", "MONSTER.BRONZE_AUTOMATON", "MONSTER.AWAKENED_ONE",
} | ACT2_BOSS_IDS | ACT3_BOSS_IDS


def classify_boss_act(enemies, act_hint: int = 0, is_boss: bool = False) -> int:
    """Return 3 for Act 3 Bosses, 2 for Act 2 Bosses, 1 for Act 1 Bosses, else 0."""
    ups = [str(e or "").upper() for e in (enemies or [])]
    for eid in ups:
        if eid in ACT3_BOSS_IDS or any(tok in eid for tok in ACT3_BOSS_TOKENS):
            return 3
    for eid in ups:
        if eid in ACT2_BOSS_IDS or any(tok in eid for tok in ACT2_BOSS_TOKENS):
            # Note: DECIMILLIPEDE is also in ELITE_IDS; only treat as Act 2 Boss if not explicitly non-boss or if boss/act2_boss id
            if "DECIMILLIPEDE" in eid and not is_boss and act_hint != 2:
                continue
            return 2
    if is_boss:
        if act_hint >= 3:
            return 3
        if act_hint == 2:
            return 2
        return 1
    return 0


def compute_boss_sample_weight(enemies, result: str, is_boss: bool = False, act_hint: int = 0):
    """Return (boss_weight, boss_act) for training-only sample weighting (losses strictly 1.0x)."""
    boss_act = classify_boss_act(enemies, act_hint=act_hint, is_boss=is_boss)
    is_win = (str(result or "").lower() == "win")
    if boss_act == 3:
        return (3.0 if is_win else 1.0), 3
    if boss_act == 2:
        return (2.0 if is_win else 1.0), 2
    return 1.0, 0
ELITE_IDS = {
    "MONSTER.BYGONE_EFFIGY", "MONSTER.BYRDONIS", "MONSTER.PHROG_PARASITE",
    "MONSTER.PHANTASMAL_GARDENER", "MONSTER.SKULKING_COLONY", "MONSTER.TERROR_EEL",
    "MONSTER.DECIMILLIPEDE_SEGMENT_FRONT", "MONSTER.DECIMILLIPEDE_SEGMENT_MIDDLE",
    "MONSTER.DECIMILLIPEDE_SEGMENT_BACK", "MONSTER.ENTOMANCER", "MONSTER.INFESTED_PRISM",
    "MONSTER.CRUSHER", "MONSTER.ROCKET",
    "MONSTER.MAGI_KNIGHT", "MONSTER.SPECTRAL_KNIGHT", "MONSTER.MECHA_KNIGHT",
}

POWER_EXACT = {
    "strength": {"STRENGTH_POWER", "STRENGTH", "STR"},
    "dexterity": {"DEXTERITY_POWER", "DEXTERITY", "DEX"},
    "focus": {"FOCUS_POWER", "FOCUS"},
    "vulnerable": {"VULNERABLE_POWER", "VULNERABLE"},
    "weak": {"WEAK_POWER", "WEAK"},
    "skittish": {"SKITTISH_POWER"},
    "illusion": {"ILLUSION_POWER"},
    "asleep": {"ASLEEP_POWER"},
    "hard_to_kill": {"HARD_TO_KILL_POWER"},
    "burrowed": {"BURROWED_POWER"},
    "hive": {"PERSONAL_HIVE_POWER"},
    "slippery": {"SLIPPERY_POWER"},
    "poison": {"POISON_POWER", "POISON"},
    "doom": {"DOOM_POWER", "DOOM"},
    "stars": {"CHILD_OF_THE_STARS_POWER", "STAR_NEXT_TURN_POWER"},
}


def f32(x: float) -> float:
    """Round to IEEE float32 so Python and C# consume bit-equivalent weights."""
    return struct.unpack("f", struct.pack("f", float(x)))[0]


def exp_num(x: float) -> float:
    """Compact JSON number: float32-rounded then 6 decimals (~50 KB weight file)."""
    return round(f32(x), 6)


def clamp(x: float, lo: float, hi: float) -> float:
    return lo if x < lo else (hi if x > hi else x)


def power_amount(powers, kind: str) -> float:
    if not powers:
        return 0.0
    wanted = POWER_EXACT[kind]
    total = 0.0
    for pw in powers:
        if not isinstance(pw, dict):
            continue
        pid = str(pw.get("id", "")).upper()
        entry = pid.split(".")[-1]
        if entry in wanted or pid in wanted:
            try:
                total += float(pw.get("amount", 1))
            except (TypeError, ValueError):
                total += 1.0
    return total


def default_trace_dir() -> str:
    return os.environ.get(
        "AITEAMMATE_BATTLE_TRACE_DIR",
        os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\BattleTraces"),
    )


def default_out() -> str:
    return os.environ.get(
        "AITEAMMATE_NNUE_OUT",
        r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\nnue_value_weights.json",
    )


def default_mirror() -> str:
    return os.environ.get("AITEAMMATE_NNUE_MIRROR", r"F:\dev\AiTeammate\mod\nnue_value_weights.json")


def collect_dedup_battle_files(trace_dir: str) -> list:
    archive_dir = os.path.join(trace_dir, "HumanArchive")
    candidates = sorted(glob.glob(os.path.join(archive_dir, "battle-*.jsonl"))) + sorted(
        glob.glob(os.path.join(trace_dir, "battle-*.jsonl"))
    )
    seen = set()
    result = []
    for path in candidates:
        key = "file:" + os.path.basename(path)
        try:
            with open(path, "r", encoding="utf-8", errors="ignore") as fh:
                for line in fh:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        obj = json.loads(line)
                        if isinstance(obj, dict) and obj.get("ev") == "battle_start" and obj.get("battle_id"):
                            key = "id:" + str(obj.get("battle_id"))
                    except Exception:
                        pass
                    break
        except OSError:
            pass
        if key in seen:
            continue
        seen.add(key)
        result.append(path)
    return result


def load_battles(trace_dir: str):
    battles = []
    files = collect_dedup_battle_files(trace_dir)
    now_ts = time.time()
    recency_weights = []
    for path in files:
        events = []
        try:
            with open(path, "r", encoding="utf-8", errors="ignore") as fh:
                for line in fh:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        events.append(json.loads(line))
                    except Exception:
                        continue
        except OSError:
            continue
        bs = next((e for e in events if e.get("ev") == "battle_start"), None)
        be = next((e for e in events if e.get("ev") == "battle_end"), None)
        if not bs or not be:
            continue
        result = str(be.get("result", "")).lower()
        start = {p.get("actor"): p for p in bs.get("players", []) if isinstance(p, dict)}
        final = {p.get("actor"): p for p in be.get("final_players", []) if isinstance(p, dict)}
        start_hp = sum(float(p.get("hp", 0)) for p in start.values())
        start_max = max(1.0, sum(float(p.get("max_hp", 1)) for p in start.values()))
        end_hp = sum(float(p.get("hp", 0)) for p in final.values())
        loss_ratio = clamp((start_hp - end_hp) / start_max, 0.0, 1.0)
        if result == "abandoned":
            # Ordinary abandon is noise; a bloodbath abandon is still a losing fight.
            if not final:
                continue
            if end_hp <= 0 or (start_hp > 0 and loss_ratio >= 0.55):
                result = "lose"
            else:
                continue
        if result not in ("win", "lose"):
            continue
        enemies = [str(e.get("id", "")).upper() for e in bs.get("enemies", []) if isinstance(e, dict)]
        room_type = str(bs.get("room_type", "")).lower()
        encounter = str(bs.get("encounter", "")).lower()
        is_boss = "boss" in room_type or "boss" in encounter or any(e in BOSS_IDS for e in enemies)
        boss_act_hint = classify_boss_act(enemies, is_boss=is_boss)
        act = 3 if boss_act_hint == 3 else (2 if (boss_act_hint == 2 or any(e in ACT2_IDS for e in enemies)) else 1)
        is_elite = ("elite" in room_type or "elite" in encounter or any(e in ELITE_IDS for e in enemies)) and not is_boss
        boss_w, boss_act = compute_boss_sample_weight(enemies, result, is_boss=is_boss, act_hint=act)
        turns = max(1, int(be.get("turns", 1) or 1))
        recency_w = compute_recency_weight(path, now_ts=now_ts, is_human=is_human_archive_path(path))
        recency_weights.append(recency_w)
        battles.append({
            "path": path,
            "events": events,
            "start": start,
            "result": result,
            "start_hp": start_hp,
            "start_max": start_max,
            "loss_ratio": loss_ratio,
            "act": act,
            "is_boss": is_boss,
            "is_elite": is_elite,
            "boss_w": boss_w,
            "boss_act": boss_act,
            "turns": turns,
            "recency_w": recency_w,
        })
    print(f"[nnue] {format_recency_stats(recency_weights)}")
    return battles


def extract_features(ev: dict, battle: dict) -> list:
    actor = str(ev.get("actor", "P1"))
    players = [p for p in ev.get("players", []) if isinstance(p, dict)]
    me = next((p for p in players if p.get("actor") == actor), players[0] if players else {})
    ally = next((p for p in players if p.get("actor") != actor and isinstance(p, dict)), None)

    hp = float(me.get("hp", 0))
    max_hp = max(1.0, float(me.get("max_hp", 1)))
    blk = float(ev.get("block", me.get("block", 0)))
    energy = float(ev.get("energy", me.get("energy", 0)))
    max_energy = max(1.0, float(me.get("max_energy", 3)))
    hand = me.get("hand", []) or []
    draw_n = float(me.get("draw_n", 0))
    disc_n = float(me.get("disc_n", 0))
    exhaust_n = float(ev.get("exhaust_n", me.get("exhaust_n", 0)) or 0)
    my_powers = me.get("powers", []) or []
    deck_n = float(ev.get("deck_n", len(battle["start"].get(actor, {}).get("deck", []) or [])) or 0)
    if "potions_held" in ev:
        potions_n = float(ev.get("potions_held", 0) or 0)
    else:
        potions_n = float(len(battle["start"].get(actor, {}).get("potions", []) or []))

    ally_alive = float(ev.get("ally_alive", 0) or 0) if "ally_alive" in ev else 0.0
    ally_hp_ratio = 0.0
    ally_block = float(ev.get("ally_block", 0) or 0) if "ally_block" in ev else 0.0
    team_hp = hp
    team_max = max_hp
    min_ratio = hp / max_hp
    if "ally_alive" in ev and ally_alive > 0:
        ahp = float(ev.get("ally_hp", 0) or 0)
        amax = max(1.0, float(ev.get("ally_max_hp", 1) or 1))
        ally_hp_ratio = ahp / amax
        team_hp += ahp
        team_max += amax
        min_ratio = min(min_ratio, ahp / amax)
    elif ally:
        ahp = float(ally.get("hp", 0))
        amax = max(1.0, float(ally.get("max_hp", 1)))
        team_hp += ahp
        team_max += amax
        min_ratio = min(min_ratio, ahp / amax)
        if ahp > 0:
            ally_alive = 1.0
            ally_hp_ratio = ahp / amax
            ally_block = float(ally.get("block", 0))

    enemies = [e for e in ev.get("enemies", []) if isinstance(e, dict) and float(e.get("hp", 0)) > 0]
    enemy_hp = sum(float(e.get("hp", 0)) for e in enemies)
    enemy_block = sum(max(0.0, float(e.get("block", 0))) for e in enemies)
    min_enemy = min((float(e.get("hp", 0)) for e in enemies), default=0.0)
    if "raw_incoming_dmg" in ev:
        raw_incoming = max(0.0, float(ev.get("raw_incoming_dmg", 0) or 0))
    else:
        raw_incoming = sum(max(0.0, float(e.get("intent_total_dmg", e.get("intent_dmg", 0)) or 0)) for e in enemies)
    if "net_incoming_dmg" in ev:
        net_incoming = max(0.0, float(ev.get("net_incoming_dmg", 0) or 0))
    else:
        net_incoming = max(0.0, raw_incoming - blk)
    max_str = 0.0
    vuln = weak = skittish = illusion = asleep = hard = burrow_block = 0.0
    poison = doom = hive = slippery = 0.0
    for e in enemies:
        powers = e.get("powers", []) or []
        max_str = max(max_str, power_amount(powers, "strength"))
        if power_amount(powers, "vulnerable") > 0:
            vuln = 1.0
        if power_amount(powers, "weak") > 0:
            weak = 1.0
        if power_amount(powers, "skittish") > 0:
            skittish = 1.0
        if power_amount(powers, "illusion") > 0:
            illusion = 1.0
        if power_amount(powers, "asleep") > 0:
            asleep = 1.0
        if power_amount(powers, "hard_to_kill") > 0:
            hard = 1.0
        if power_amount(powers, "burrowed") > 0:
            burrow_block += max(0.0, float(e.get("block", 0)))
        poison += power_amount(powers, "poison")
        doom += power_amount(powers, "doom")
        hive = max(hive, power_amount(powers, "hive"))
        slippery = max(slippery, power_amount(powers, "slippery"))

    emech = ev.get("enemy_mech")
    if isinstance(emech, dict):
        slippery = max(slippery, float(emech.get("slippery", 0) or 0))
        hive = max(hive, float(emech.get("hive", 0) or 0))
        burrow_block = max(burrow_block, float(emech.get("burrowed_block", 0) or 0))
        skittish = max(skittish, 1.0 if float(emech.get("skittish", 0) or 0) > 0 else 0.0)
        illusion = max(illusion, 1.0 if float(emech.get("illusion", 0) or 0) > 0 else 0.0)
        asleep = max(asleep, 1.0 if float(emech.get("asleep", 0) or 0) > 0 else 0.0)
        hard = max(hard, 1.0 if float(emech.get("hard_to_kill", 0) or 0) > 0 else 0.0)

    if "is_lethal_available" in ev:
        lethal_available = 1.0 if float(ev.get("is_lethal_available", 0) or 0) > 0 else 0.0
    else:
        has_attack = any("STRIKE" in str(c).upper() or "ATTACK" in str(c).upper() for c in hand)
        lethal_available = 1.0 if has_attack and min_enemy > 0 and min_enemy <= 14.0 else 0.0

    if "is_lethal_incoming" in ev:
        lethal_incoming = 1.0 if float(ev.get("is_lethal_incoming", 0) or 0) > 0 else 0.0
    else:
        lethal_incoming = 1.0 if (net_incoming >= hp and hp > 0) else 0.0

    osty_hp = float(ev.get("osty_hp", 0) or 0)
    osty_max_hp = float(ev.get("osty_max_hp", 0) or 0)
    orb_count = float(ev.get("orb_count", 0) or 0)
    stars = float(ev.get("stars", power_amount(my_powers, "stars")) or 0)
    cards_played = float(ev.get("cards_played_this_turn", 0) or 0)

    act_val = float(ev.get("act", battle["act"]) or battle["act"])
    rt = str(ev.get("room_tier", "")).lower()
    if rt == "boss":
        is_boss = 1.0
        is_elite = 0.0
    elif rt == "elite":
        is_boss = 0.0
        is_elite = 1.0
    else:
        is_boss = 1.0 if battle["is_boss"] else 0.0
        is_elite = 1.0 if (not is_boss and battle["is_elite"]) else 0.0

    turn = max(1, int(ev.get("turn", 1) or 1))
    f = [0.0] * INPUT_DIM
    f[0] = hp / max_hp
    f[1] = max_hp / 100.0
    f[2] = blk / 60.0
    f[3] = energy / 6.0 if ev.get("ev") == "turn_end_state" else (energy / max_energy)
    f[4] = power_amount(my_powers, "strength")
    f[5] = power_amount(my_powers, "dexterity")
    f[6] = power_amount(my_powers, "focus")
    f[7] = osty_hp / 60.0
    f[8] = osty_max_hp / 60.0
    f[9] = orb_count / 6.0
    f[10] = stars / 6.0
    f[11] = len(hand) / 10.0
    f[12] = draw_n / 30.0
    f[13] = disc_n / 30.0
    f[14] = exhaust_n / 20.0
    f[15] = deck_n / 30.0
    f[16] = ally_alive
    f[17] = ally_hp_ratio
    f[18] = ally_block / 60.0
    f[19] = team_hp / max(1.0, team_max)
    f[20] = clamp(min_ratio, 0.0, 1.0)
    f[21] = float(len(players)) / 2.0
    f[22] = len(enemies) / 4.0
    f[23] = enemy_hp / 200.0
    f[24] = min_enemy / 100.0
    f[25] = net_incoming / 60.0
    f[26] = raw_incoming / 60.0
    f[27] = lethal_incoming
    f[28] = lethal_available
    f[29] = max_str / 20.0
    f[30] = enemy_block / 80.0
    f[31] = vuln
    f[32] = weak
    f[33] = poison / 40.0
    f[34] = doom / max(1.0, enemy_hp)
    f[35] = slippery / 10.0
    f[36] = hive / 5.0
    f[37] = burrow_block / 80.0
    f[38] = skittish
    f[39] = illusion
    f[40] = asleep
    f[41] = hard
    f[42] = turn / 15.0
    f[43] = act_val / 3.0
    f[44] = is_elite
    f[45] = is_boss
    f[46] = potions_n / 5.0
    f[47] = cards_played / 12.0
    return [f32(x) for x in f]


def build_samples(battles):
    samples = []
    for b in battles:
        if b["result"] == "win":
            base = max(0.15, 1.0 - 0.85 * b["loss_ratio"])
        else:
            base = -1.0
        has_turn_end = any(ev.get("ev") == "turn_end_state" for ev in b["events"])
        target_ev = "turn_end_state" if has_turn_end else "turn_start"
        for ev in b["events"]:
            if ev.get("ev") != target_ev:
                continue
            turn = max(1, int(ev.get("turn", 1) or 1))
            y = base * (GAMMA ** max(0, b["turns"] - turn))
            control = str(ev.get("actor_control", "")).lower()
            human = control in ("human_local", "human_remote")
            weight = 2.5 if human else 1.0
            if b["act"] >= 2 or b["is_boss"]:
                weight *= 1.5
            weight *= b.get("recency_w", 1.0)
            players = [p for p in (ev.get("players") or []) if isinstance(p, dict)]
            ps = int(ev.get("party_size") or len(players) or len(b.get("start") or {}) or 2)
            samples.append({
                "x": extract_features(ev, b),
                "y": f32(clamp(y, -1.0, 1.0)),
                "w": weight,
                "boss_w": b.get("boss_w", 1.0),
                "boss_act": b.get("boss_act", 0),
                "party_size": max(2, min(4, ps)),
                "human": human,
                "result": b["result"],
                "battle": b["path"],
            })
    return samples


def normalize(samples, mean, std):
    for s in samples:
        z = []
        for i in range(INPUT_DIM):
            v = (s["x"][i] - mean[i]) / std[i]
            z.append(f32(clamp(v, -5.0, 5.0)))
        s["z"] = z


def zero_net():
    return {
        "w1": [[0.0] * INPUT_DIM for _ in range(HIDDEN1)],
        "b1": [0.0] * HIDDEN1,
        "w2": [[0.0] * HIDDEN1 for _ in range(HIDDEN2)],
        "b2": [0.0] * HIDDEN2,
        "w3": [0.0] * HIDDEN2,
        "b3": [0.0],
    }


def clone_net(net):
    return {
        "w1": [row[:] for row in net["w1"]],
        "b1": net["b1"][:],
        "w2": [row[:] for row in net["w2"]],
        "b2": net["b2"][:],
        "w3": net["w3"][:],
        "b3": net["b3"][:],
    }


def init_net(seed: int):
    rnd = random.Random(seed)
    net = zero_net()
    l1 = 0.5 / math.sqrt(INPUT_DIM)
    l2 = 0.5 / math.sqrt(HIDDEN1)
    l3 = 0.5 / math.sqrt(HIDDEN2)
    net["w1"] = [[rnd.uniform(-l1, l1) for _ in range(INPUT_DIM)] for _ in range(HIDDEN1)]
    net["w2"] = [[rnd.uniform(-l2, l2) for _ in range(HIDDEN1)] for _ in range(HIDDEN2)]
    net["w3"] = [rnd.uniform(-l3, l3) for _ in range(HIDDEN2)]
    return net


def forward(net, x):
    z1 = [0.0] * HIDDEN1
    for o in range(HIDDEN1):
        row = net["w1"][o]
        acc = net["b1"][o]
        for i in range(INPUT_DIM):
            acc += row[i] * x[i]
        z1[o] = acc
    h1 = [0.0 if v < 0.0 else (1.0 if v > 1.0 else v) for v in z1]
    z2 = [0.0] * HIDDEN2
    for o in range(HIDDEN2):
        row = net["w2"][o]
        acc = net["b2"][o]
        for i in range(HIDDEN1):
            acc += row[i] * h1[i]
        z2[o] = acc
    h2 = [0.0 if v < 0.0 else (1.0 if v > 1.0 else v) for v in z2]
    last = net["b3"][0]
    w3 = net["w3"]
    for i in range(HIDDEN2):
        last += w3[i] * h2[i]
    out = math.tanh(last)
    return out, h1, h2, z1, z2


def zero_grad():
    return {
        "w1": [[0.0] * INPUT_DIM for _ in range(HIDDEN1)],
        "b1": [0.0] * HIDDEN1,
        "w2": [[0.0] * HIDDEN1 for _ in range(HIDDEN2)],
        "b2": [0.0] * HIDDEN2,
        "w3": [0.0] * HIDDEN2,
        "b3": [0.0],
    }


def adam_step(net, grad, state, lr: float, l2: float, t: int):
    b1c, b2c = 0.9, 0.999
    ac1 = 1.0 - (b1c ** t)
    ac2 = 1.0 - (b2c ** t)
    for key in ("w1", "w2"):
        rows = net[key]
        grows = grad[key]
        mrows = state["m_" + key]
        vrows = state["v_" + key]
        for r in range(len(rows)):
            row = rows[r]
            gr = grows[r]
            mr = mrows[r]
            vr = vrows[r]
            for c in range(len(row)):
                g = gr[c] + l2 * row[c]
                mr[c] = b1c * mr[c] + (1.0 - b1c) * g
                vr[c] = b2c * vr[c] + (1.0 - b2c) * g * g
                mh = mr[c] / ac1
                vh = vr[c] / ac2
                row[c] -= lr * mh / (math.sqrt(vh) + 1e-8)
    arr = net["w3"]
    ga = grad["w3"]
    ma = state["m_w3"]
    va = state["v_w3"]
    for c in range(len(arr)):
        g = ga[c] + l2 * arr[c]
        ma[c] = b1c * ma[c] + (1.0 - b1c) * g
        va[c] = b2c * va[c] + (1.0 - b2c) * g * g
        mh = ma[c] / ac1
        vh = va[c] / ac2
        arr[c] -= lr * mh / (math.sqrt(vh) + 1e-8)

    for key in ("b1", "b2", "b3"):
        arr = net[key]
        ga = grad[key]
        ma = state["m_" + key]
        va = state["v_" + key]
        for c in range(len(arr)):
            g = ga[c]
            ma[c] = b1c * ma[c] + (1.0 - b1c) * g
            va[c] = b2c * va[c] + (1.0 - b2c) * g * g
            mh = ma[c] / ac1
            vh = va[c] / ac2
            arr[c] -= lr * mh / (math.sqrt(vh) + 1e-8)


def adam_state(net):
    st = {}
    for key in ("w1", "w2"):
        st["m_" + key] = [[0.0] * len(row) for row in net[key]]
        st["v_" + key] = [[0.0] * len(row) for row in net[key]]
    st["m_w3"] = [0.0] * len(net["w3"])
    st["v_w3"] = [0.0] * len(net["w3"])
    for key in ("b1", "b2", "b3"):
        st["m_" + key] = [0.0] * len(net[key])
        st["v_" + key] = [0.0] * len(net[key])
    return st


def weighted_mse(net, samples):
    if not samples:
        return 1.0
    acc = 0.0
    wsum = 0.0
    for s in samples:
        out, _, _, _, _ = forward(net, s["z"])
        d = out - s["y"]
        acc += s["w"] * d * d
        wsum += s["w"]
    return acc / max(1e-9, wsum)


def pearson(pairs):
    n = len(pairs)
    if n < 2:
        return 0.0
    mx = sum(x for x, _ in pairs) / n
    my = sum(y for _, y in pairs) / n
    num = sum((x - mx) * (y - my) for x, y in pairs)
    dx = sum((x - mx) ** 2 for x, _ in pairs)
    dy = sum((y - my) ** 2 for _, y in pairs)
    if dx <= 0 or dy <= 0:
        return 0.0
    return clamp(num / math.sqrt(dx * dy), -1.0, 1.0)


def forward_numpy_batch(net, Z):
    """Vectorized forward pass over matrix Z (N, 48). Returns (out, h1, h2)."""
    W1 = np.asarray(net["w1"], dtype=np.float64)
    B1 = np.asarray(net["b1"], dtype=np.float64)
    W2 = np.asarray(net["w2"], dtype=np.float64)
    B2 = np.asarray(net["b2"], dtype=np.float64)
    W3 = np.asarray(net["w3"], dtype=np.float64)
    B3 = float(net["b3"][0])
    h1 = np.clip(Z @ W1.T + B1, 0.0, 1.0)
    h2 = np.clip(h1 @ W2.T + B2, 0.0, 1.0)
    out = np.tanh(h2 @ W3 + B3)
    return out, h1, h2


def _train_numpy(train_set, val_set, seed: int, epochs: int, batch: int, lr: float, l2: float):
    net = init_net(seed)
    W1 = np.asarray(net["w1"], dtype=np.float64)
    B1 = np.asarray(net["b1"], dtype=np.float64)
    W2 = np.asarray(net["w2"], dtype=np.float64)
    B2 = np.asarray(net["b2"], dtype=np.float64)
    W3 = np.asarray(net["w3"], dtype=np.float64)
    B3 = float(net["b3"][0])

    def to_mat(ds):
        Z = np.asarray([s["z"] for s in ds], dtype=np.float64)
        Y = np.asarray([s["y"] for s in ds], dtype=np.float64)
        W = np.asarray([s["w"] for s in ds], dtype=np.float64)
        return Z, Y, W

    Z_tr, Y_tr, W_tr = to_mat(train_set)
    Z_va, Y_va, W_va = to_mat(val_set)

    def eval_np():
        if len(Z_va) == 0:
            return 1.0
        h1 = np.clip(Z_va @ W1.T + B1, 0.0, 1.0)
        h2 = np.clip(h1 @ W2.T + B2, 0.0, 1.0)
        out = np.tanh(h2 @ W3 + B3)
        return float(np.sum(W_va * ((out - Y_va) ** 2)) / max(1e-9, float(np.sum(W_va))))

    def snap():
        return {
            "w1": W1.tolist(), "b1": B1.tolist(),
            "w2": W2.tolist(), "b2": B2.tolist(),
            "w3": W3.tolist(), "b3": [float(B3)],
        }

    m = {k: np.zeros_like(v) for k, v in (("W1", W1), ("B1", B1), ("W2", W2), ("B2", B2), ("W3", W3))}
    v = {k: np.zeros_like(val) for k, val in (("W1", W1), ("B1", B1), ("W2", W2), ("B2", B2), ("W3", W3))}
    m_B3, v_B3 = 0.0, 0.0

    best = snap()
    best_mse = eval_np()
    patience = 0
    rng = np.random.default_rng(seed + 1)
    bs = max(batch, 256)
    b1, b2, eps = 0.9, 0.999, 1e-8
    t = 0
    n_tr = len(Z_tr)

    for epoch in range(1, epochs + 1):
        perm = rng.permutation(n_tr)
        for start in range(0, n_tr, bs):
            idx = perm[start:start + bs]
            zb = Z_tr[idx]
            yb = Y_tr[idx]
            wb = W_tr[idx]
            h1 = np.clip(zb @ W1.T + B1, 0.0, 1.0)
            h2 = np.clip(h1 @ W2.T + B2, 0.0, 1.0)
            out = np.tanh(h2 @ W3 + B3)
            inv_n = 1.0 / max(1, len(idx))
            d = wb * (out - yb) * (1.0 - out * out) * inv_n

            gW3 = d @ h2
            gB3 = float(np.sum(d))
            dh2 = np.outer(d, W3) * ((h2 > 0.0) & (h2 < 1.0))
            gW2 = dh2.T @ h1
            gB2 = np.sum(dh2, axis=0)
            dh1 = (dh2 @ W2) * ((h1 > 0.0) & (h1 < 1.0))
            gW1 = dh1.T @ zb
            gB1 = np.sum(dh1, axis=0)

            t += 1
            ac1 = 1.0 - (b1 ** t)
            ac2 = 1.0 - (b2 ** t)
            for name, arr, g, use_l2 in (
                ("W1", W1, gW1, True), ("B1", B1, gB1, False),
                ("W2", W2, gW2, True), ("B2", B2, gB2, False),
                ("W3", W3, gW3, True),
            ):
                gi = g + (l2 * arr if use_l2 else 0.0)
                m[name] = b1 * m[name] + (1.0 - b1) * gi
                v[name] = b2 * v[name] + (1.0 - b2) * (gi * gi)
                arr -= lr * (m[name] / ac1) / (np.sqrt(v[name] / ac2) + eps)
            m_B3 = b1 * m_B3 + (1.0 - b1) * gB3
            v_B3 = b2 * v_B3 + (1.0 - b2) * (gB3 * gB3)
            B3 -= lr * (m_B3 / ac1) / (math.sqrt(v_B3 / ac2) + eps)

        mse = eval_np()
        print(f"[nnue][numpy] epoch={epoch} val_mse={mse:.6f} best={best_mse:.6f}")
        if mse < best_mse - 1e-6:
            best = snap()
            best_mse = mse
            patience = 0
        else:
            patience += 1
            if patience >= 3:
                break
    return best, best_mse


def _apply_train_boss_weights(train_set):
    """Apply Act 2 / Act 3 boss weights on train_set only (val_set remains unweighted by boss_w)."""
    out = []
    a2_w = a2_l = a3_w = a3_l = 0
    for s in train_set:
        bw = float(s.get("boss_w", 1.0))
        ba = int(s.get("boss_act", 0))
        is_win = (str(s.get("result", "")).lower() == "win")
        if ba == 2:
            if is_win:
                a2_w += 1
            else:
                a2_l += 1
        elif ba == 3:
            if is_win:
                a3_w += 1
            else:
                a3_l += 1
        sc = dict(s)
        sc["w"] = float(s["w"]) * bw
        out.append(sc)
    print(f"[nnue] boss_w (train only): act2_boss W={a2_w} L={a2_l} (2.0x/1.0x), act3_boss W={a3_w} L={a3_l} (3.0x/1.0x)")
    return out


def train(train_set, val_set, seed: int, epochs: int, batch: int, lr: float, l2: float):
    train_set = _apply_train_boss_weights(train_set)
    if HAS_NUMPY and train_set and val_set:
        return _train_numpy(train_set, val_set, seed, epochs, batch, lr, l2)
    net = init_net(seed)
    state = adam_state(net)
    best = clone_net(net)
    best_mse = weighted_mse(net, val_set)
    patience = 0
    rnd = random.Random(seed + 1)
    t = 0
    for epoch in range(1, epochs + 1):
        order = list(range(len(train_set)))
        rnd.shuffle(order)
        for start in range(0, len(order), batch):
            indices = order[start:start + batch]
            grad = zero_grad()
            for idx in indices:
                s = train_set[idx]
                out, h1, h2, _, _ = forward(net, s["z"])
                d = s["w"] * (out - s["y"]) * (1.0 - out * out)
                for o in range(HIDDEN2):
                    grad["w3"][o] += d * h2[o]
                grad["b3"][0] += d
                for o in range(HIDDEN2):
                    dh = d * net["w3"][o] * (1.0 if 0.0 < h2[o] < 1.0 else 0.0)
                    row = grad["w2"][o]
                    for i in range(HIDDEN1):
                        row[i] += dh * h1[i]
                    grad["b2"][o] += dh
                for o in range(HIDDEN1):
                    dh = 0.0
                    for k in range(HIDDEN2):
                        dh += d * net["w3"][k] * (1.0 if 0.0 < h2[k] < 1.0 else 0.0) \
                              * net["w2"][k][o] * (1.0 if 0.0 < h1[o] < 1.0 else 0.0)
                    row = grad["w1"][o]
                    for i in range(INPUT_DIM):
                        row[i] += dh * s["z"][i]
                    grad["b1"][o] += dh
            scale = 1.0 / max(1, len(indices))
            for key in ("w1", "w2"):
                grows = grad[key]
                for r in range(len(grows)):
                    grows[r] = [v * scale for v in grows[r]]
            grad["w3"] = [v * scale for v in grad["w3"]]
            for key in ("b1", "b2", "b3"):
                grad[key] = [v * scale for v in grad[key]]
            t += 1
            adam_step(net, grad, state, lr, l2, t)
        mse = weighted_mse(net, val_set)
        print(f"[nnue] epoch={epoch} val_mse={mse:.6f} best={best_mse:.6f}")
        if mse < best_mse - 1e-6:
            best = clone_net(net)
            best_mse = mse
            patience = 0
        else:
            patience += 1
            if patience >= 3:
                break
    return best, best_mse


def flatten(net):
    return {
        "w1": [exp_num(v) for row in net["w1"] for v in row],
        "b1": [exp_num(v) for v in net["b1"]],
        "w2": [exp_num(v) for row in net["w2"] for v in row],
        "b2": [exp_num(v) for v in net["b2"]],
        "w3": [exp_num(v) for v in net["w3"]],
        "b3": [exp_num(net["b3"][0])],
    }


def net_from_flat(flat):
    w1 = flat["w1"]
    w2 = flat["w2"]
    return {
        "w1": [w1[o * INPUT_DIM:(o + 1) * INPUT_DIM] for o in range(HIDDEN1)],
        "b1": list(flat["b1"]),
        "w2": [w2[o * HIDDEN1:(o + 1) * HIDDEN1] for o in range(HIDDEN2)],
        "b2": list(flat["b2"]),
        "w3": list(flat["w3"]),
        "b3": list(flat["b3"]),
    }


def main(argv=None):
    ap = argparse.ArgumentParser(description="Train the #5.193 NNUE-style terminal residual.")
    ap.add_argument("--trace-dir", default=default_trace_dir())
    ap.add_argument("--out", default=default_out())
    ap.add_argument("--mirror", default=default_mirror())
    ap.add_argument("--epochs", type=int, default=12)
    ap.add_argument("--batch-size", type=int, default=64)
    ap.add_argument("--lr", type=float, default=0.008)
    ap.add_argument("--l2", type=float, default=1e-4)
    ap.add_argument("--seed", type=int, default=5193)
    args = ap.parse_args(argv)

    battles = load_battles(args.trace_dir)
    if len(battles) < 4:
        raise SystemExit(f"[nnue] not enough battles: {len(battles)} in {args.trace_dir}")
    rnd = random.Random(args.seed)
    rnd.shuffle(battles)
    cut = max(1, int(len(battles) * 0.8))
    train_b, val_b = battles[:cut], battles[cut:]
    train_raw = build_samples(train_b)
    val_raw = build_samples(val_b)
    if not train_raw or not val_raw:
        raise SystemExit("[nnue] empty train/validation sample set")
    apply_party_balance_to_samples(train_raw, "nnue")

    mean = [0.0] * INPUT_DIM
    for s in train_raw:
        for i in range(INPUT_DIM):
            mean[i] += s["x"][i]
    mean = [exp_num(v / len(train_raw)) for v in mean]
    std = []
    for i in range(INPUT_DIM):
        var = sum((s["x"][i] - mean[i]) ** 2 for s in train_raw) / len(train_raw)
        std.append(exp_num(max(0.05, math.sqrt(var))))
    normalize(train_raw, mean, std)
    normalize(val_raw, mean, std)

    net, val_mse = train(train_raw, val_raw, args.seed, args.epochs,
                         args.batch_size, args.lr, args.l2)
    flat = flatten(net)
    check_net = net_from_flat(flat)

    train_mean = sum(s["y"] for s in train_raw) / len(train_raw)
    baseline = sum(s["w"] * (train_mean - s["y"]) ** 2 for s in val_raw) / \
               max(1e-9, sum(s["w"] for s in val_raw))
    pairs = [(s["y"], forward(check_net, s["z"])[0]) for s in val_raw]
    corr = pearson(pairs)
    human_win = [forward(check_net, s["z"])[0] for s in val_raw if s["human"] and s["result"] == "win"]
    losses = [forward(check_net, s["z"])[0] for s in val_raw if s["result"] == "lose"]
    sep = (sum(human_win) / len(human_win) if human_win else 0.0) - \
          (sum(losses) / len(losses) if losses else 0.0)
    finite = all(math.isfinite(v) for arr in flat.values() for v in arr)
    # w1 is flattened row-major; feature i uses column i of every row.
    dead = []
    for i in range(INPUT_DIM):
        mag = sum(abs(check_net["w1"][o][i]) for o in range(HIDDEN1))
        if mag < 1e-5:
            dead.append(i)

    print(f"[nnue] battles train={len(train_b)} val={len(val_b)} samples train={len(train_raw)} val={len(val_raw)}")
    print(f"[nnue] val_mse={val_mse:.6f} constant_mean_baseline={baseline:.6f} pearson_r={corr:.4f}")
    print(f"[nnue] human_win_avg={sum(human_win) / len(human_win) if human_win else 0.0:.4f} "
          f"loss_avg={sum(losses) / len(losses) if losses else 0.0:.4f} separation={sep:.4f} "
          f"dead_features={len(dead)} finite={finite}")
    if not finite:
        raise SystemExit("[nnue] quality gate failed: non-finite parameters")
    if val_mse >= baseline:
        raise SystemExit("[nnue] quality gate failed: val_mse >= constant-mean baseline")
    if corr <= 0.0:
        raise SystemExit("[nnue] quality gate failed: non-positive Pearson r")
    if sep <= 0.0:
        raise SystemExit("[nnue] quality gate failed: human wins are not separated from losses")

    golden = []
    for idx in range(min(5, len(val_raw))):
        s = val_raw[idx]
        out, _, _, _, _ = forward(check_net, s["z"])
        golden.append({"input": [exp_num(v) for v in s["z"]], "output": exp_num(out)})

    payload = {
        # NOTE: the game's mod loader treats any top-level JSON with a numeric
        # "version" field as a manifest attempt. Use nnue_version instead so the
        # weight file is skipped cleanly like learned_values.json (zero new errors).
        "nnue_version": VERSION,
        "schema": "aiteammate_nnue_value",
        "feature_names": FEATURE_NAMES,
        "mean": mean,
        "std": std,
        "w1": flat["w1"],
        "b1": flat["b1"],
        "w2": flat["w2"],
        "b2": flat["b2"],
        "w3": flat["w3"],
        "b3": flat["b3"],
        "alpha": ALPHA,
        "scale": SCALE,
        "golden_samples": golden,
        "metrics": {
            "val_mse": round(val_mse, 8),
            "constant_mean_baseline": round(baseline, 8),
            "pearson_r": round(corr, 6),
            "human_win_avg": round(sum(human_win) / len(human_win) if human_win else 0.0, 6),
            "loss_avg": round(sum(losses) / len(losses) if losses else 0.0, 6),
            "separation": round(sep, 6),
            "dead_feature_count": len(dead),
            "dead_features": dead,
            "train_battles": len(train_b),
            "val_battles": len(val_b),
            "train_samples": len(train_raw),
            "val_samples": len(val_raw),
        },
    }
    assert len(flat["w1"]) + len(flat["b1"]) + len(flat["w2"]) + len(flat["b2"]) + \
           len(flat["w3"]) + len(flat["b3"]) == WEIGHT_COUNT
    for path in (args.out, args.mirror):
        d = os.path.dirname(path)
        if d:
            os.makedirs(d, exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, separators=(",", ":"), allow_nan=False)
        print(f"[nnue] exported {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
