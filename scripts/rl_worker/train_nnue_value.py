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

VERSION = 2
INPUT_DIM = 56
LEGACY_INPUT_DIM_V1 = 48
HIDDEN1 = 64
HIDDEN2 = 32
WEIGHT_COUNT = 5761
ALPHA = 15.0
SCALE = 1.0
GAMMA = 0.92
SCHEMA_NAME = "aiteammate_nnue_value_v2"
DEFAULT_OUT_PATH = r"F:\dev\AiTeammate\scratch\exp_v13\nnue_value_weights_v2.json"
DEFAULT_MIRROR_PATH = ""
_REPO_ROOT = os.path.normcase(os.path.normpath(os.path.abspath(os.path.join(_THIS_DIR, "..", ".."))))
FREEZE_MODES = ("none", "backbone_except_new_cols", "input_legacy_only")


def parse_feature_mask_args(mask_features: str = "", active_new_features: str = None) -> list:
    """Resolve sorted unique feature indices [0..INPUT_DIM-1] to zero-mask."""
    mask_str = str(mask_features or "").strip()
    if active_new_features is not None:
        if mask_str:
            raise ValueError("--mask-features and --active-new-features are mutually exclusive")
        raw = str(active_new_features).strip()
        active = set()
        if raw and raw.lower() != "none":
            for tok in raw.split(","):
                t = tok.strip()
                if not t:
                    continue
                try:
                    idx = int(t)
                except ValueError as exc:
                    raise ValueError(f"Invalid feature index '{t}' in --active-new-features") from exc
                if idx < LEGACY_INPUT_DIM_V1 or idx >= INPUT_DIM:
                    raise ValueError(
                        f"--active-new-features index {idx} out of range [{LEGACY_INPUT_DIM_V1}, {INPUT_DIM - 1}]"
                    )
                active.add(idx)
        return [i for i in range(LEGACY_INPUT_DIM_V1, INPUT_DIM) if i not in active]

    if not mask_str or mask_str.lower() == "none":
        return []
    masked = set()
    for tok in mask_str.split(","):
        t = tok.strip()
        if not t:
            continue
        try:
            idx = int(t)
        except ValueError as exc:
            raise ValueError(f"Invalid feature index '{t}' in --mask-features") from exc
        if idx < 0 or idx >= INPUT_DIM:
            raise ValueError(f"--mask-features index {idx} out of range [0, {INPUT_DIM - 1}]")
        masked.add(idx)
    return sorted(masked)


def apply_feature_mask_to_net(net, masked_features) -> None:
    """Zero out W1 columns corresponding to masked features in-place."""
    if not masked_features or not net:
        return
    mset = set(int(i) for i in masked_features if 0 <= int(i) < INPUT_DIM)
    if not mset:
        return
    for row in net["w1"]:
        for i in mset:
            row[i] = 0.0


def compute_raw_new_feature_stats(samples) -> dict:
    """Compute pre-mask non-zero rate, mean, and std for f[48..55]."""
    stats = {}
    n = len(samples)
    for i in range(LEGACY_INPUT_DIM_V1, INPUT_DIM):
        if n == 0:
            stats[i] = {"nonzero_rate": 0.0, "mean": 0.0, "std": 0.0}
            continue
        vals = [float(s["x"][i]) for s in samples]
        nz = sum(1 for v in vals if abs(v) > 1e-9) / float(n)
        m = sum(vals) / float(n)
        var = sum((v - m) ** 2 for v in vals) / float(n)
        stats[i] = {"nonzero_rate": nz, "mean": m, "std": math.sqrt(var)}
    return stats


def compute_legacy_drift(net, ref_net) -> dict:
    """Compute max_abs_diff and l2_diff across all 5,249 legacy v1 parameters."""
    if net is None or ref_net is None:
        return {"max_abs_diff": 0.0, "l2_diff": 0.0, "param_count": 0}
    max_abs = 0.0
    sq_sum = 0.0
    count = 0
    for o in range(HIDDEN1):
        r1 = net["w1"][o]
        r0 = ref_net["w1"][o]
        for i in range(LEGACY_INPUT_DIM_V1):
            d = abs(float(r1[i]) - float(r0[i]))
            if d > max_abs:
                max_abs = d
            sq_sum += d * d
            count += 1
    for o in range(HIDDEN1):
        d = abs(float(net["b1"][o]) - float(ref_net["b1"][o]))
        if d > max_abs:
            max_abs = d
        sq_sum += d * d
        count += 1
    for o in range(HIDDEN2):
        r1 = net["w2"][o]
        r0 = ref_net["w2"][o]
        for i in range(HIDDEN1):
            d = abs(float(r1[i]) - float(r0[i]))
            if d > max_abs:
                max_abs = d
            sq_sum += d * d
            count += 1
    for o in range(HIDDEN2):
        d = abs(float(net["b2"][o]) - float(ref_net["b2"][o]))
        if d > max_abs:
            max_abs = d
        sq_sum += d * d
        count += 1
    for i in range(HIDDEN2):
        d = abs(float(net["w3"][i]) - float(ref_net["w3"][i]))
        if d > max_abs:
            max_abs = d
        sq_sum += d * d
        count += 1
    d_b3 = abs(float(net["b3"][0]) - float(ref_net["b3"][0]))
    if d_b3 > max_abs:
        max_abs = d_b3
    sq_sum += d_b3 * d_b3
    count += 1
    return {"max_abs_diff": max_abs, "l2_diff": math.sqrt(sq_sum), "param_count": count}


def compute_source_val_metrics(net, val_samples) -> dict:
    """Compute weighted val_mse and pearson_r split by extra (anchor) vs primary (new) traces."""
    out = {}
    splits = (
        ("extra", [s for s in val_samples if not s.get("is_primary", True)]),
        ("primary", [s for s in val_samples if s.get("is_primary", True)]),
    )
    for tag, sub in splits:
        if not sub:
            out[tag] = {"samples": 0, "val_mse": None, "pearson_r": None}
            continue
        mse = weighted_mse(net, sub)
        pairs = [(s["y"], forward(net, s["z"])[0]) for s in sub]
        out[tag] = {"samples": len(sub), "val_mse": mse, "pearson_r": pearson(pairs)}
    return out


def is_frozen_output_path(path: str) -> bool:
    if not path:
        return False
    norm = os.path.normcase(os.path.normpath(os.path.abspath(path)))
    norm_bs = norm.replace("/", "\\").lower()
    for root in (_REPO_ROOT, os.path.normcase(os.path.normpath(r"F:\dev\AiTeammate"))):
        for sub in ("mod", "dist"):
            sub_dir = os.path.normcase(os.path.normpath(os.path.join(root, sub)))
            if norm == sub_dir or norm.startswith(sub_dir + os.sep):
                return True
    if "\\mods\\aiteammate" in norm_bs:
        return True
    return False


def guard_frozen_output_path(path: str, allow_overwrite_frozen: bool, tag: str = "nnue") -> None:
    if not path or allow_overwrite_frozen:
        return
    if is_frozen_output_path(path):
        print(
            f"[{tag}] ERROR: refusing to write frozen path '{path}' without --allow-overwrite-frozen",
            file=sys.stderr,
        )
        sys.exit(2)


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
    "ally_max_net_incoming_norm", "ally_lethal_threat_any", "unended_allies_norm", "ally_mean_hp_ratio",
    "ally_mean_block_norm", "shared_debuff_synergy", "team_block_synergy_active", "ally_osty_and_special_norm",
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


_CARD_SCORES_CACHE = None

# Known STS2 / character attack card IDs (verified from SpecialCardSemantics & BattleTraces play_card)
# used when hand[] entries contain only bare card IDs (e.g. "CARD.STRIKE_REGENT+0") without type tags.
_KNOWN_ATTACK_CARD_IDS = frozenset({
    "ALL_FOR_ONE", "ANGER", "ANGUISH", "ARROW_STAB", "ASHEN_STRIKE", "ASSASSINATE",
    "ASTRAL_PULSE", "BACKSTAB", "BALL_LIGHTNING", "BARRAGE", "BASH", "BEAM_CELL",
    "BEAT_INTO_SHAPE", "BLIGHT_STRIKE", "BLOSSOM_SHOT", "BLUDGEON", "BODY_SLAM", "BOLAS",
    "BOMBARDMENT", "BONE_SHARDS", "BOW_SMACK", "BREAK", "BREAKTHROUGH", "BULLY", "BURY",
    "BYRD_SWOOP", "CELESTIAL_MIGHT", "CINDER", "CLASH", "CLAW", "CLEAVE", "COLD_SNAP",
    "COLLISION_COURSE", "COMET", "COMPILE_DRIVER", "CONFLAGRATION", "CRASH_LANDING",
    "CRESCENT_SPEAR", "CRUSH_UNDER", "DAGGER_SPRAY", "DAGGER_THROW", "DASH", "DEATH_KNELL",
    "DEATH_MARCH", "DEBILITATE", "DEFILE", "DEVASTATE", "DINGY_DAGGER", "DISLIKE_YOU",
    "DISMANTLE", "DIVINE_SHOT", "DRAIN_POWER", "DRAMATIC_ENTRANCE", "DYING_STAR",
    "ECHOING_SLASH", "EPIC_RETRIEVAL", "ERADICATE", "EXTERMINATE", "FALLING_STAR",
    "FEAR", "FEED", "FETCH", "FIEND_FIRE", "FIGHT_ME", "FINISHER", "FISTICUFFS",
    "FLAK_CANNON", "FLASH_OF_STEEL", "FLATTEN", "FLICK_FLACK", "FOCUSED_STRIKE",
    "FOOLISH_SHOT", "FTL", "GAMMA_BLAST", "GANG_UP", "GIANT_ROCK", "GO_FOR_THE_EYES",
    "GOLD_AXE", "GRAVEBLAST", "GUIDING_STAR", "GUNK_UP", "HAND_OF_GREED", "HANG",
    "HEADBUTT", "HEAVENLY_DRILL", "HEAVY_SHOT", "HEGEMONY", "HEIRLOOM_HAMMER",
    "HELIX_DRILL", "HEMOKINESIS", "HIGH_FIVE", "HOBBLING_SHOT", "HOWL_FROM_BEYOND",
    "HYPERBEAM", "ICE_LANCE", "IMPERIAL_STRIKE", "IRON_WAVE", "JACKPOT", "JUSTICE",
    "KINGLY_KICK", "KINGLY_PUNCH", "KI_HOP", "KI_WHIP", "KNOCKDOWN", "LEADING_STRIKE",
    "LUNAR_BLAST", "MAKE_IT_SO", "MANGLE", "MAUL", "MEMENTO_MORI", "METEOR_SHOWER",
    "METEOR_STRIKE", "MIDNIGHT", "MIGHTY_WEAPON", "MIND_BLAST", "MINION_DIVE_BOMB",
    "MINION_STRIKE", "MISERY", "MOLTEN_FIST", "MOMENTUM_STRIKE", "MOURNING_BLOW",
    "MURDER", "MY_SHINIES", "NEOWS_FURY", "NEUTRALIZE", "NULL", "OMNISLICE", "OUTRAGE",
    "PACTS_END", "PECK", "PERFECTED_STRIKE", "PHOTON_CUT", "PILLAGE", "PINPOINT",
    "POISONED_STAB", "POKE", "POMMEL_STRIKE", "POUNCE", "PRECISE_CUT", "PREDATOR",
    "PROTECTOR", "PULL_FROM_BELOW", "PUNCH_OF_JOY", "QUICK_SHOT", "RADIATE", "RAIN_SHOT",
    "RAMPAGE", "RATTLE", "REAP", "REAVE", "REBOUND", "REFRACT", "REND", "REPEAT_SHOT",
    "RHYTHM_STRIKE", "RICOCHET", "RIGHT_HAND_HAND", "RIP_AND_TEAR", "ROCKET_PUNCH",
    "SALVO", "SCEPTER_BEAM", "SCRAPE", "SCULPTING_STRIKE", "SEEKER_STRIKE",
    "SETUP_STRIKE", "SEVEN_STARS", "SEVERANCE", "SHATTER", "SHINING_STRIKE", "SHIV",
    "SIC_EM", "SKEWER", "SKY_SHOT", "SLICE", "SNAP", "SOLAR_STRIKE", "SORROWFUL_STRIKE",
    "SOUL_STORM", "SOVEREIGN_BLADE", "SOW", "SPITE", "SQUASH", "SQUEEZE", "STARDUST",
    "STEADY_CADENCE", "STOMP", "STRANGLE", "STRIKE", "STRIKE_DEFECT", "STRIKE_FOOL",
    "STRIKE_IRONCLAD", "STRIKE_NECROBINDER", "STRIKE_REGENT", "STRIKE_SILENT",
    "SUCKER_PUNCH", "SUNDER", "SUPERMASSIVE", "SUPPRESS", "SWEEPING_BEAM",
    "SWEEPING_GAZE", "SWORD_BOOMERANG", "SYNTHESIS", "TAG_TEAM", "TEAR_ASUNDER",
    "TESLA_COIL", "THE_BALL", "THE_CHARIOT", "THE_HUNT", "THE_SCYTHE", "THE_SHOT",
    "THE_TOWER", "THRASH", "THRUMMING_HATCHET", "THUNDERCLAP", "TIMES_UP", "TRICK_SHOT",
    "TWIN_SHOT", "TWIN_STRIKE", "ULTIMATE_STRIKE", "UNLEASH", "UNRELENTING",
    "UPPERCUT", "UPROAR", "VEILPIERCER", "VOLLEY", "WAH_BLAST", "WAH_CHO",
    "WAH_CHO_KI", "WAH_HAMMER", "WAH_KI", "WAH_SWEEP", "WAH_SYMPHONY", "WAH_TOUCH",
    "WHIRLWIND", "WHISTLE", "WROUGHT_IN_WAR",
})

_NON_TYPE_MARKERS = (
    "(SKILL", "(POWER", "(STATUS", "(CURSE",
    ",SKILL", ",POWER", ",STATUS", ",CURSE",
    "TYPE=SKILL", "TYPE=POWER", "TYPE=STATUS", "TYPE=CURSE",
)


def normalize_card_id_token(raw_card) -> str:
    """Normalize a serialized card entry (e.g. 'CARD.BASH+1' or 'BASH(Attack,Dmg=8)') to 'BASH'."""
    if not raw_card:
        return ""
    if isinstance(raw_card, dict):
        s = str(raw_card.get("id") or raw_card.get("card") or raw_card.get("name") or "")
    else:
        s = str(raw_card)
    s = s.strip()
    if "(" in s:
        s = s.split("(", 1)[0]
    if "+" in s:
        s = s.split("+", 1)[0]
    u = s.strip().upper()
    if u.startswith("CARD."):
        u = u[5:]
    return u


def _get_card_scores_type_sets():
    """Read-only load of mod/card_scores.json to classify pure attack vs non-attack card IDs."""
    global _CARD_SCORES_CACHE
    if _CARD_SCORES_CACHE is not None:
        return _CARD_SCORES_CACHE
    atk_ids = set()
    non_atk_ids = set()
    candidates = [
        os.path.join(_REPO_ROOT, "mod", "card_scores.json"),
        r"F:\dev\AiTeammate\mod\card_scores.json",
    ]
    for path in candidates:
        if not os.path.isfile(path):
            continue
        try:
            with open(path, "r", encoding="utf-8") as fh:
                data = json.load(fh)
            cards = data.get("cards") if isinstance(data, dict) else None
            if isinstance(cards, dict):
                for raw_key, entry in cards.items():
                    if not isinstance(entry, dict):
                        continue
                    nid = normalize_card_id_token(entry.get("id") or raw_key)
                    if not nid:
                        continue
                    tags = {str(t).strip().lower() for t in (entry.get("tags") or []) if t}
                    non_atk_tags = tags & {"skill", "power", "status", "curse"}
                    if "attack" in tags and not non_atk_tags:
                        atk_ids.add(nid)
                    elif non_atk_tags:
                        non_atk_ids.add(nid)
            break
        except Exception:
            continue
    _CARD_SCORES_CACHE = (frozenset(atk_ids), frozenset(non_atk_ids))
    return _CARD_SCORES_CACHE


def extract_battle_card_types(events) -> dict:
    """Collect per-battle ground-truth card_type mapping from play_card trace events."""
    types = {}
    for ev in (events or []):
        if not isinstance(ev, dict) or ev.get("ev") != "play_card":
            continue
        ct = str(ev.get("card_type") or "").strip().upper()
        if not ct:
            continue
        nid = normalize_card_id_token(ev.get("card"))
        if nid:
            types[nid] = ct
    return types


def is_attack_card(card_entry, battle_card_types=None) -> bool:
    """Determine if a serialized hand card entry is an Attack card.

    Supports dict entries with type/card_type, annotated strings ('BASH(Attack,Dmg=8)'),
    per-battle play_card types, read-only mod/card_scores.json lookup, and STS2 ID fallback.
    """
    if not card_entry:
        return False
    if isinstance(card_entry, dict):
        ct = card_entry.get("type") or card_entry.get("card_type")
        if ct:
            return "ATTACK" in str(ct).upper()
        card_str = str(card_entry.get("id") or card_entry.get("card") or card_entry.get("name") or "")
    else:
        card_str = str(card_entry)

    u = card_str.upper()
    if "(ATTACK" in u or ",ATTACK" in u or "TYPE=ATTACK" in u:
        return True
    if any(tok in u for tok in _NON_TYPE_MARKERS):
        return False
    if "ATTACK" in u:
        return True

    nid = normalize_card_id_token(card_str)
    if not nid:
        return False
    if battle_card_types and nid in battle_card_types:
        return battle_card_types[nid] == "ATTACK"
    cs_atk, cs_non_atk = _get_card_scores_type_sets()
    if nid in cs_atk:
        return True
    if nid in cs_non_atk:
        return False
    if nid in _KNOWN_ATTACK_CARD_IDS:
        return True
    if nid == "STRIKE" or nid.startswith("STRIKE_") or nid.endswith("_STRIKE") or nid.endswith("_SHOT"):
        return True
    return False


def default_trace_dir() -> str:
    return os.environ.get(
        "AITEAMMATE_BATTLE_TRACE_DIR",
        os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\BattleTraces"),
    )


def default_out() -> str:
    return os.environ.get("AITEAMMATE_NNUE_OUT", DEFAULT_OUT_PATH)


def default_mirror() -> str:
    return os.environ.get("AITEAMMATE_NNUE_MIRROR", DEFAULT_MIRROR_PATH)


def _list_dir_battle_files(directory: str) -> list:
    if not directory or not os.path.isdir(directory):
        return []
    files = sorted(glob.glob(os.path.join(directory, "battle-*.jsonl")))
    if not files:
        files = sorted(
            p for p in glob.glob(os.path.join(directory, "*.jsonl"))
            if not os.path.basename(p).lower().startswith("macro-")
        )
    return files


def _deterministic_stratified_sample(pool: list, k: int, seed: int) -> list:
    """Select k items deterministically across sorted pool for uniform time coverage."""
    if k <= 0 or not pool:
        return []
    n = len(pool)
    if n <= k:
        return list(pool)
    rng = random.Random(seed)
    picked = []
    for i in range(k):
        lo = (i * n) // k
        hi = ((i + 1) * n) // k
        if hi <= lo:
            hi = lo + 1
        idx = rng.randrange(lo, min(hi, n))
        picked.append(pool[idx])
    return picked


def collect_dedup_battle_files(trace_dir: str) -> list:
    archive_dir = os.path.join(trace_dir, "HumanArchive")
    candidates = _list_dir_battle_files(archive_dir) + _list_dir_battle_files(trace_dir)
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


def select_multi_dir_battle_files(
    primary_dir: str,
    extra_dirs=None,
    extra_max_files: int = 0,
    seed: int = 5193,
) -> list:
    """Return [(path, is_primary), ...] with primary-first cross-dir dedup and fast extra sampling."""
    primary_files = collect_dedup_battle_files(primary_dir)
    seen_normpaths = set()
    seen_basenames = set()
    records = []
    for path in primary_files:
        seen_normpaths.add(os.path.normcase(os.path.normpath(os.path.abspath(path))))
        seen_basenames.add(os.path.normcase(os.path.basename(path)))
        records.append((path, True))

    quota = max(0, int(extra_max_files or 0))
    for dir_idx, edir in enumerate(extra_dirs or []):
        if not edir or not os.path.isdir(edir):
            continue
        ha_raw = _list_dir_battle_files(os.path.join(edir, "HumanArchive"))
        root_raw = _list_dir_battle_files(edir)

        local_basenames = set()
        ha_cands = []
        for p in ha_raw:
            np_ = os.path.normcase(os.path.normpath(os.path.abspath(p)))
            bn_ = os.path.normcase(os.path.basename(p))
            if np_ in seen_normpaths or bn_ in seen_basenames or bn_ in local_basenames:
                continue
            local_basenames.add(bn_)
            ha_cands.append(p)

        root_cands = []
        for p in root_raw:
            np_ = os.path.normcase(os.path.normpath(os.path.abspath(p)))
            bn_ = os.path.normcase(os.path.basename(p))
            if np_ in seen_normpaths or bn_ in seen_basenames or bn_ in local_basenames:
                continue
            local_basenames.add(bn_)
            root_cands.append(p)

        if quota > 0:
            ha_cap = min(len(ha_cands), int(quota * 0.30))
            picked_ha = _deterministic_stratified_sample(ha_cands, ha_cap, int(seed) + dir_idx * 101 + 17)
            root_cap = min(len(root_cands), quota - len(picked_ha))
            picked_root = _deterministic_stratified_sample(root_cands, root_cap, int(seed) + dir_idx * 101 + 31)
            picked = picked_ha + picked_root
            if len(picked) < quota and len(picked_ha) < len(ha_cands):
                picked_set = set(picked)
                rem_ha = [p for p in ha_cands if p not in picked_set]
                picked.extend(
                    _deterministic_stratified_sample(rem_ha, quota - len(picked), int(seed) + dir_idx * 101 + 53)
                )
        else:
            picked = ha_cands + root_cands

        for p in picked:
            seen_normpaths.add(os.path.normcase(os.path.normpath(os.path.abspath(p))))
            seen_basenames.add(os.path.normcase(os.path.basename(p)))
            records.append((p, False))
    return records


def load_battles(
    trace_dir: str,
    extra_trace_dirs=None,
    extra_max_files: int = 0,
    seed: int = 5193,
    stats_out: dict = None,
):
    battles = []
    file_records = select_multi_dir_battle_files(
        trace_dir,
        extra_dirs=extra_trace_dirs,
        extra_max_files=extra_max_files,
        seed=seed,
    )
    now_ts = time.time()
    recency_weights = []
    seen_battle_ids = set()
    primary_files = 0
    extra_files = 0
    for path, is_primary in file_records:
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
        bid = str(bs.get("battle_id") or "")
        if bid:
            if bid in seen_battle_ids:
                continue
            seen_battle_ids.add(bid)
        if is_primary:
            primary_files += 1
        else:
            extra_files += 1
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
            "card_types": extract_battle_card_types(events),
            "is_primary": is_primary,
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
    if isinstance(stats_out, dict):
        stats_out["primary_files"] = primary_files
        stats_out["extra_files"] = extra_files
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

    battle_card_types = battle.get("card_types") if isinstance(battle, dict) else None
    if "is_lethal_available" in ev:
        lethal_available = 1.0 if float(ev.get("is_lethal_available", 0) or 0) > 0 else 0.0
    else:
        has_attack = any(is_attack_card(c, battle_card_types) for c in hand)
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

    # v2 [48..55]: multiplayer coop features matching CombatNnueEvaluator5_193.cs L542-549
    alive_allies = [
        p for p in players
        if (p is not me and p.get("actor") != actor) and float(p.get("hp", 0) or 0) > 0.0
    ]
    board_cleared = (len(enemies) == 0)

    if "unended_allies" in ev and ev.get("unended_allies") is not None:
        try:
            unended_allies = max(0, int(float(ev.get("unended_allies"))))
        except (TypeError, ValueError):
            unended_allies = 0
    else:
        unended_allies = sum(1 for p in alive_allies if p.get("ended_turn") is False)

    if board_cleared or not alive_allies:
        ally_max_net_inc = 0.0
        ally_lethal = 0.0
    else:
        if "ally_max_net_incoming_dmg" in ev and ev.get("ally_max_net_incoming_dmg") is not None:
            try:
                ally_max_net_inc = max(0.0, float(ev.get("ally_max_net_incoming_dmg")))
            except (TypeError, ValueError):
                ally_max_net_inc = 0.0
        else:
            ally_max_net_inc = max(
                (max(0.0, float(p.get("net_incoming_dmg", 0) or 0)) for p in alive_allies),
                default=0.0,
            )
        if "ally_lethal_threat_any" in ev and ev.get("ally_lethal_threat_any") is not None:
            lv = ev.get("ally_lethal_threat_any")
            ally_lethal = 1.0 if (bool(lv) if isinstance(lv, bool) else float(lv or 0) > 0.0) else 0.0
        else:
            ally_lethal = 1.0 if any(
                float(p.get("net_incoming_dmg", 0) or 0) >= float(p.get("hp", 0) or 0) > 0.0
                for p in alive_allies
            ) else 0.0

    if not alive_allies:
        ally_mean_hp_ratio = 0.0
        ally_mean_block = 0.0
        ally_special_norm = 0.0
    else:
        if "ally_mean_hp_ratio" in ev and ev.get("ally_mean_hp_ratio") is not None:
            try:
                ally_mean_hp_ratio = clamp(float(ev.get("ally_mean_hp_ratio")), 0.0, 1.0)
            except (TypeError, ValueError):
                ally_mean_hp_ratio = 0.0
        else:
            ally_mean_hp_ratio = clamp(
                sum(float(p.get("hp", 0) or 0) / max(1.0, float(p.get("max_hp", 1) or 1)) for p in alive_allies)
                / len(alive_allies),
                0.0,
                1.0,
            )
        if "ally_mean_block" in ev and ev.get("ally_mean_block") is not None:
            try:
                ally_mean_block = max(0.0, float(ev.get("ally_mean_block")))
            except (TypeError, ValueError):
                ally_mean_block = 0.0
        else:
            ally_mean_block = sum(max(0.0, float(p.get("block", 0) or 0)) for p in alive_allies) / len(alive_allies)

        special_sum = 0.0
        for p in alive_allies:
            p_osty = max(0.0, float(p.get("osty_hp", 0) or 0))
            p_stars = max(0.0, float(p.get("stars", 0) or 0))
            p_orbs = max(0.0, float(p.get("orb_count", 0) or 0))
            special_sum += (p_osty / 60.0) + (p_stars / 6.0) + (p_orbs / 6.0)
        ally_special_norm = clamp(special_sum, 0.0, 1.0)

    any_shared_debuff = (not board_cleared) and (vuln > 0.0 or weak > 0.0 or doom > 0.0)
    if not any_shared_debuff and not board_cleared:
        for e in enemies:
            for pw in (e.get("powers") or []):
                if not isinstance(pw, dict):
                    continue
                pid = str(pw.get("id", "")).upper()
                try:
                    amt = float(pw.get("amount", 0) or 0)
                except (TypeError, ValueError):
                    amt = 0.0
                if amt > 0.0 and ("VULNERABLE" in pid or "WEAK" in pid or "DOOM" in pid):
                    any_shared_debuff = True
                    break
            if any_shared_debuff:
                break

    if any_shared_debuff and unended_allies > 0:
        unended_ally_atk_cards = 0
        for p in alive_allies:
            if p.get("ended_turn") is False:
                for c in (p.get("hand") or []):
                    if is_attack_card(c, battle_card_types):
                        unended_ally_atk_cards += 1
        shared_debuff_synergy = clamp(0.20 * unended_ally_atk_cards + 0.10 * unended_allies, 0.0, 1.0)
    else:
        shared_debuff_synergy = 0.0

    if "team_block_synergy_active" in ev and ev.get("team_block_synergy_active") is not None:
        tbv = ev.get("team_block_synergy_active")
        team_block_synergy = 1.0 if (bool(tbv) if isinstance(tbv, bool) else float(tbv or 0) > 0.0) else 0.0
    else:
        team_block_synergy = 0.0
        bs_start = battle.get("start") or {}
        for p in players:
            if float(p.get("hp", 0) or 0) <= 0.0:
                continue
            for pw in (p.get("powers") or []):
                if not isinstance(pw, dict):
                    continue
                pid = str(pw.get("id", "")).upper()
                if "BEACON_OF_HOPE" in pid or "BEACONOFHOPE" in pid:
                    try:
                        amt = float(pw.get("amount", 1) if pw.get("amount") is not None else 1)
                    except (TypeError, ValueError):
                        amt = 1.0
                    if amt > 0.0:
                        team_block_synergy = 1.0
                        break
            if team_block_synergy > 0.0:
                break
            bs_p = bs_start.get(p.get("actor")) or {}
            for rel_src in (p.get("relics") or [], bs_p.get("relics") or []):
                for rel in rel_src:
                    ru = str(rel).upper()
                    if "BEACON_OF_HOPE" in ru or "BEACONOFHOPE" in ru:
                        team_block_synergy = 1.0
                        break
                if team_block_synergy > 0.0:
                    break
            if team_block_synergy > 0.0:
                break

    f[48] = max(0.0, ally_max_net_inc / 60.0)
    f[49] = ally_lethal
    f[50] = unended_allies / 3.0
    f[51] = ally_mean_hp_ratio
    f[52] = ally_mean_block / 60.0
    f[53] = shared_debuff_synergy
    f[54] = team_block_synergy
    f[55] = ally_special_norm
    return [f32(x) for x in f]


def build_samples(battles, primary_weight_mult: float = 1.0):
    samples = []
    pmult = max(0.0, float(primary_weight_mult))
    for b in battles:
        if b["result"] == "win":
            base = max(0.15, 1.0 - 0.85 * b["loss_ratio"])
        else:
            base = -1.0
        is_primary = bool(b.get("is_primary", True))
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
            if is_primary:
                weight *= pmult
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
                "is_primary": is_primary,
                "result": b["result"],
                "battle": b["path"],
            })
    return samples


def normalize(samples, mean, std, masked_features=None):
    mset = set(int(i) for i in (masked_features or ()) if 0 <= int(i) < INPUT_DIM)
    for s in samples:
        if mset:
            x = list(s["x"])
            for i in mset:
                x[i] = f32(0.0)
            s["x"] = x
        z = []
        for i in range(INPUT_DIM):
            if i in mset:
                z.append(f32(0.0))
            else:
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


def adam_step(
    net,
    grad,
    state,
    lr: float,
    l2: float,
    t: int,
    freeze_mode: str = "none",
    masked_features=None,
    legacy_l2_anchor: float = 0.0,
    anchor_weights=None,
):
    b1c, b2c = 0.9, 0.999
    ac1 = 1.0 - (b1c ** t)
    ac2 = 1.0 - (b2c ** t)
    mset = set(int(i) for i in (masked_features or ()) if 0 <= int(i) < INPUT_DIM)
    freeze_legacy_input = freeze_mode in ("backbone_except_new_cols", "input_legacy_only")
    freeze_tail = freeze_mode == "backbone_except_new_cols"
    anc = max(0.0, float(legacy_l2_anchor or 0.0))
    use_anchor = (anc > 0.0 and anchor_weights is not None)

    rows = net["w1"]
    grows = grad["w1"]
    mrows = state["m_w1"]
    vrows = state["v_w1"]
    arows_w1 = anchor_weights["w1"] if use_anchor else None
    for r in range(len(rows)):
        row = rows[r]
        gr = grows[r]
        mr = mrows[r]
        vr = vrows[r]
        arow = arows_w1[r] if arows_w1 is not None else None
        for c in range(len(row)):
            if c in mset:
                continue
            if freeze_legacy_input and c < LEGACY_INPUT_DIM_V1:
                continue
            g = gr[c] + l2 * row[c]
            if use_anchor and c < LEGACY_INPUT_DIM_V1:
                g += 2.0 * anc * (row[c] - arow[c])
            mr[c] = b1c * mr[c] + (1.0 - b1c) * g
            vr[c] = b2c * vr[c] + (1.0 - b2c) * g * g
            mh = mr[c] / ac1
            vh = vr[c] / ac2
            row[c] -= lr * mh / (math.sqrt(vh) + 1e-8)

    if freeze_tail:
        return

    rows = net["w2"]
    grows = grad["w2"]
    mrows = state["m_w2"]
    vrows = state["v_w2"]
    arows_w2 = anchor_weights["w2"] if use_anchor else None
    for r in range(len(rows)):
        row = rows[r]
        gr = grows[r]
        mr = mrows[r]
        vr = vrows[r]
        arow = arows_w2[r] if arows_w2 is not None else None
        for c in range(len(row)):
            g = gr[c] + l2 * row[c]
            if use_anchor:
                g += 2.0 * anc * (row[c] - arow[c])
            mr[c] = b1c * mr[c] + (1.0 - b1c) * g
            vr[c] = b2c * vr[c] + (1.0 - b2c) * g * g
            mh = mr[c] / ac1
            vh = vr[c] / ac2
            row[c] -= lr * mh / (math.sqrt(vh) + 1e-8)

    arr = net["w3"]
    ga = grad["w3"]
    ma = state["m_w3"]
    va = state["v_w3"]
    a_w3 = anchor_weights["w3"] if use_anchor else None
    for c in range(len(arr)):
        g = ga[c] + l2 * arr[c]
        if use_anchor:
            g += 2.0 * anc * (arr[c] - a_w3[c])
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
        a_arr = anchor_weights[key] if use_anchor else None
        for c in range(len(arr)):
            g = ga[c]
            if use_anchor:
                g += 2.0 * anc * (arr[c] - a_arr[c])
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


def _train_numpy(
    train_set,
    val_set,
    seed: int,
    epochs: int,
    batch: int,
    lr: float,
    l2: float,
    init_weights=None,
    freeze_mode: str = "none",
    masked_features=None,
    legacy_l2_anchor: float = 0.0,
    anchor_weights=None,
):
    net = clone_net(init_weights) if init_weights is not None else init_net(seed)
    apply_feature_mask_to_net(net, masked_features)
    W1 = np.asarray(net["w1"], dtype=np.float64)
    B1 = np.asarray(net["b1"], dtype=np.float64)
    W2 = np.asarray(net["w2"], dtype=np.float64)
    B2 = np.asarray(net["b2"], dtype=np.float64)
    W3 = np.asarray(net["w3"], dtype=np.float64)
    B3 = float(net["b3"][0])

    mset = set(int(i) for i in (masked_features or ()) if 0 <= int(i) < INPUT_DIM)
    trainable_w1_cols = [
        c for c in range(INPUT_DIM)
        if c not in mset and (freeze_mode == "none" or c >= LEGACY_INPUT_DIM_V1)
    ]
    train_tail = (freeze_mode != "backbone_except_new_cols")
    anc = max(0.0, float(legacy_l2_anchor or 0.0))
    use_anchor = (anc > 0.0 and anchor_weights is not None)
    if use_anchor:
        anc_W1 = np.asarray(anchor_weights["w1"], dtype=np.float64)
        anc_B1 = np.asarray(anchor_weights["b1"], dtype=np.float64)
        anc_W2 = np.asarray(anchor_weights["w2"], dtype=np.float64)
        anc_B2 = np.asarray(anchor_weights["b2"], dtype=np.float64)
        anc_W3 = np.asarray(anchor_weights["w3"], dtype=np.float64)
        anc_B3 = float(anchor_weights["b3"][0])
        anc_col_mask = np.asarray(
            [1.0 if c < LEGACY_INPUT_DIM_V1 else 0.0 for c in trainable_w1_cols],
            dtype=np.float64,
        )
    else:
        anc_W1 = anc_B1 = anc_W2 = anc_B2 = anc_W3 = anc_col_mask = None
        anc_B3 = 0.0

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

    best = snap()
    best_mse = eval_np()
    if epochs <= 0:
        return best, best_mse

    m = {k: np.zeros_like(v) for k, v in (("W1", W1), ("B1", B1), ("W2", W2), ("B2", B2), ("W3", W3))}
    v = {k: np.zeros_like(val) for k, val in (("W1", W1), ("B1", B1), ("W2", W2), ("B2", B2), ("W3", W3))}
    m_B3, v_B3 = 0.0, 0.0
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
            if trainable_w1_cols:
                cols = trainable_w1_cols
                gi_w1 = gW1[:, cols] + l2 * W1[:, cols]
                if use_anchor and freeze_mode == "none":
                    gi_w1 = gi_w1 + (2.0 * anc) * (W1[:, cols] - anc_W1[:, cols]) * anc_col_mask
                m["W1"][:, cols] = b1 * m["W1"][:, cols] + (1.0 - b1) * gi_w1
                v["W1"][:, cols] = b2 * v["W1"][:, cols] + (1.0 - b2) * (gi_w1 * gi_w1)
                W1[:, cols] -= lr * (m["W1"][:, cols] / ac1) / (np.sqrt(v["W1"][:, cols] / ac2) + eps)
            if train_tail:
                for name, arr, g, use_l2, anc_arr in (
                    ("B1", B1, gB1, False, anc_B1 if use_anchor else None),
                    ("W2", W2, gW2, True, anc_W2 if use_anchor else None),
                    ("B2", B2, gB2, False, anc_B2 if use_anchor else None),
                    ("W3", W3, gW3, True, anc_W3 if use_anchor else None),
                ):
                    gi = g + (l2 * arr if use_l2 else 0.0)
                    if anc_arr is not None:
                        gi = gi + (2.0 * anc) * (arr - anc_arr)
                    m[name] = b1 * m[name] + (1.0 - b1) * gi
                    v[name] = b2 * v[name] + (1.0 - b2) * (gi * gi)
                    arr -= lr * (m[name] / ac1) / (np.sqrt(v[name] / ac2) + eps)
                gi_b3 = gB3 + ((2.0 * anc) * (B3 - anc_B3) if use_anchor else 0.0)
                m_B3 = b1 * m_B3 + (1.0 - b1) * gi_b3
                v_B3 = b2 * v_B3 + (1.0 - b2) * (gi_b3 * gi_b3)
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
    apply_feature_mask_to_net(best, mset)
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


def train(
    train_set,
    val_set,
    seed: int,
    epochs: int,
    batch: int,
    lr: float,
    l2: float,
    init_weights=None,
    freeze_mode: str = "none",
    masked_features=None,
    legacy_l2_anchor: float = 0.0,
    anchor_weights=None,
):
    if freeze_mode not in FREEZE_MODES:
        raise ValueError(f"Invalid freeze_mode '{freeze_mode}'; expected one of {FREEZE_MODES}")
    train_set = _apply_train_boss_weights(train_set)
    if epochs <= 0:
        net = clone_net(init_weights) if init_weights is not None else init_net(seed)
        apply_feature_mask_to_net(net, masked_features)
        return net, weighted_mse(net, val_set)
    if HAS_NUMPY and train_set and val_set:
        return _train_numpy(
            train_set, val_set, seed, epochs, batch, lr, l2,
            init_weights=init_weights,
            freeze_mode=freeze_mode,
            masked_features=masked_features,
            legacy_l2_anchor=legacy_l2_anchor,
            anchor_weights=anchor_weights,
        )
    net = clone_net(init_weights) if init_weights is not None else init_net(seed)
    apply_feature_mask_to_net(net, masked_features)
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
            adam_step(
                net, grad, state, lr, l2, t,
                freeze_mode=freeze_mode,
                masked_features=masked_features,
                legacy_l2_anchor=legacy_l2_anchor,
                anchor_weights=anchor_weights,
            )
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
    apply_feature_mask_to_net(best, masked_features)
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


def load_init_weights(path: str):
    """Load pretrained v1 (48-dim) or v2 (56-dim) NNUE weights with zero-init expansion for w1[:, 48:56]."""
    with open(path, "r", encoding="utf-8") as fh:
        data = json.load(fh)
    ver = int(data.get("nnue_version", 1) or 1)
    mean_src = [float(x) for x in data["mean"]]
    std_src = [float(x) for x in data["std"]]
    if len(mean_src) == LEGACY_INPUT_DIM_V1 and len(std_src) == LEGACY_INPUT_DIM_V1:
        src_dim = LEGACY_INPUT_DIM_V1
    elif len(mean_src) == INPUT_DIM and len(std_src) == INPUT_DIM:
        src_dim = INPUT_DIM
    else:
        raise ValueError(
            f"Unsupported mean/std length ({len(mean_src)}, {len(std_src)}) in {path} "
            f"(expected {LEGACY_INPUT_DIM_V1} or {INPUT_DIM})"
        )

    w1_src = [float(x) for x in data["w1"]]
    if len(w1_src) != HIDDEN1 * src_dim:
        raise ValueError(f"w1 length {len(w1_src)} != {HIDDEN1 * src_dim}")
    w1 = []
    pad_len = INPUT_DIM - src_dim
    for o in range(HIDDEN1):
        row = list(w1_src[o * src_dim:(o + 1) * src_dim])
        if pad_len > 0:
            row.extend([0.0] * pad_len)
        w1.append(row)

    w2_src = [float(x) for x in data["w2"]]
    net = {
        "w1": w1,
        "b1": [float(x) for x in data["b1"]],
        "w2": [w2_src[o * HIDDEN1:(o + 1) * HIDDEN1] for o in range(HIDDEN2)],
        "b2": [float(x) for x in data["b2"]],
        "w3": [float(x) for x in data["w3"]],
        "b3": [float(x) for x in data["b3"]],
    }
    alpha = float(data.get("alpha", ALPHA))
    scale = float(data.get("scale", SCALE))
    return net, mean_src, std_src, alpha, scale, ver, src_dim


def main(argv=None):
    ap = argparse.ArgumentParser(description="Train the v2 (56-dim) NNUE-style terminal residual.")
    ap.add_argument("--trace-dir", default=default_trace_dir())
    ap.add_argument("--extra-trace-dir", action="append", default=[])
    ap.add_argument("--extra-max-files", type=int, default=0)
    ap.add_argument("--primary-weight-mult", type=float, default=1.0)
    ap.add_argument("--out", default=default_out())
    ap.add_argument("--mirror", default=default_mirror())
    ap.add_argument("--allow-overwrite-frozen", action="store_true", default=False)
    ap.add_argument("--init-from", default="")
    ap.add_argument("--epochs", type=int, default=12)
    ap.add_argument("--batch-size", type=int, default=64)
    ap.add_argument("--lr", type=float, default=0.008)
    ap.add_argument("--l2", type=float, default=1e-4)
    ap.add_argument(
        "--freeze-mode",
        choices=list(FREEZE_MODES),
        default="none",
        help="legacy v1 parameter protection mode (default: none)",
    )
    ap.add_argument(
        "--legacy-l2-anchor",
        type=float,
        default=0.0,
        help="L2 regularization lambda pulling unfrozen legacy params toward init_from (default: 0.0)",
    )
    mask_grp = ap.add_mutually_exclusive_group()
    mask_grp.add_argument(
        "--mask-features",
        default="",
        help="comma-separated feature indices [0..55] forced to 0.0 in train/val/export",
    )
    mask_grp.add_argument(
        "--active-new-features",
        default=None,
        help="comma-separated active indices in [48..55]; remaining [48..55] are masked to 0.0",
    )
    ap.add_argument("--seed", type=int, default=5193)
    args = ap.parse_args(argv)

    if args.legacy_l2_anchor < 0.0 or not math.isfinite(args.legacy_l2_anchor):
        raise SystemExit(f"[nnue] ERROR: --legacy-l2-anchor must be finite and >= 0 (got {args.legacy_l2_anchor})")
    try:
        masked_features = parse_feature_mask_args(args.mask_features, args.active_new_features)
    except ValueError as exc:
        raise SystemExit(f"[nnue] ERROR: {exc}") from exc
    masked_set = set(masked_features)
    active_new_features = [i for i in range(LEGACY_INPUT_DIM_V1, INPUT_DIM) if i not in masked_set]

    # Guard frozen paths before doing any work or creating directories.
    guard_frozen_output_path(args.out, args.allow_overwrite_frozen, "nnue")
    guard_frozen_output_path(args.mirror, args.allow_overwrite_frozen, "nnue")

    init_weights = None
    anchor_weights = None
    init_mean = None
    init_std = None
    init_src_dim = 0
    export_alpha = ALPHA
    export_scale = SCALE
    if args.init_from:
        init_weights, init_mean, init_std, export_alpha, export_scale, init_ver, init_src_dim = load_init_weights(
            args.init_from
        )
        anchor_weights = clone_net(init_weights)
        print(
            f"[nnue] warm-start init_from={args.init_from} "
            f"(v{init_ver} dim={init_src_dim} -> v{VERSION} dim={INPUT_DIM})"
        )
    print(
        f"[nnue] protection freeze_mode={args.freeze_mode} legacy_l2_anchor={args.legacy_l2_anchor} "
        f"masked_features={masked_features} active_new_features={active_new_features}"
    )

    source_stats = {}
    battles = load_battles(
        args.trace_dir,
        extra_trace_dirs=args.extra_trace_dir,
        extra_max_files=args.extra_max_files,
        seed=args.seed,
        stats_out=source_stats,
    )
    if len(battles) < 4 and not (args.epochs <= 0 and init_weights is not None and len(battles) >= 2):
        raise SystemExit(f"[nnue] not enough battles: {len(battles)} in {args.trace_dir}")
    rnd = random.Random(args.seed)
    rnd.shuffle(battles)
    cut = max(1, int(len(battles) * 0.8))
    if cut >= len(battles):
        cut = max(1, len(battles) - 1)
    train_b, val_b = battles[:cut], battles[cut:]
    train_raw = build_samples(train_b, primary_weight_mult=args.primary_weight_mult)
    val_raw = build_samples(val_b, primary_weight_mult=args.primary_weight_mult)
    if not train_raw or not val_raw:
        raise SystemExit("[nnue] empty train/validation sample set")
    primary_files = int(source_stats.get("primary_files", sum(1 for b in battles if b.get("is_primary", True))))
    extra_files = int(source_stats.get("extra_files", sum(1 for b in battles if not b.get("is_primary", True))))
    primary_samples = sum(1 for s in train_raw if s.get("is_primary", True)) + sum(
        1 for s in val_raw if s.get("is_primary", True)
    )
    extra_samples = sum(1 for s in train_raw if not s.get("is_primary", True)) + sum(
        1 for s in val_raw if not s.get("is_primary", True)
    )
    print(
        f"[nnue] sources primary_files={primary_files} extra_files={extra_files} "
        f"primary_samples={primary_samples} extra_samples={extra_samples} "
        f"primary_weight_mult={args.primary_weight_mult}"
    )
    apply_party_balance_to_samples(train_raw, "nnue")

    raw_new_stats = compute_raw_new_feature_stats(train_raw + val_raw)

    if init_weights is not None and init_src_dim == LEGACY_INPUT_DIM_V1:
        # Preserve pretrained v1 mean/std on [0..47] to prevent activation drift.
        mean = [exp_num(v) for v in init_mean] + [0.0] * (INPUT_DIM - LEGACY_INPUT_DIM_V1)
        std = [exp_num(v if v > 1e-4 else 1.0) for v in init_std] + [1.0] * (INPUT_DIM - LEGACY_INPUT_DIM_V1)
        if args.epochs > 0:
            for i in range(LEGACY_INPUT_DIM_V1, INPUT_DIM):
                if i in masked_set:
                    mean[i] = 0.0
                    std[i] = 1.0
                    continue
                if args.freeze_mode == "backbone_except_new_cols":
                    # Zero-centered so raw[48..55]==0 maps to z==0, preserving bit-exact v1 output.
                    mean[i] = 0.0
                    rms = math.sqrt(sum((s["x"][i]) ** 2 for s in train_raw) / len(train_raw))
                    std[i] = exp_num(max(0.05, rms))
                else:
                    mi = sum(s["x"][i] for s in train_raw) / len(train_raw)
                    mean[i] = exp_num(mi)
                    var = sum((s["x"][i] - mean[i]) ** 2 for s in train_raw) / len(train_raw)
                    std[i] = exp_num(max(0.05, math.sqrt(var)))
    elif init_weights is not None and init_src_dim == INPUT_DIM:
        mean = [exp_num(v) for v in init_mean]
        std = [exp_num(v if v > 1e-4 else 1.0) for v in init_std]
    else:
        mean = [0.0] * INPUT_DIM
        for s in train_raw:
            for i in range(INPUT_DIM):
                mean[i] += s["x"][i]
        mean = [exp_num(v / len(train_raw)) for v in mean]
        std = []
        for i in range(INPUT_DIM):
            var = sum((s["x"][i] - mean[i]) ** 2 for s in train_raw) / len(train_raw)
            std.append(exp_num(max(0.05, math.sqrt(var))))

    for i in masked_set:
        mean[i] = 0.0
        std[i] = 1.0

    normalize(train_raw, mean, std, masked_features=masked_features)
    normalize(val_raw, mean, std, masked_features=masked_features)

    init_source_val = compute_source_val_metrics(anchor_weights, val_raw) if anchor_weights is not None else None

    net, val_mse = train(
        train_raw, val_raw, args.seed, args.epochs,
        args.batch_size, args.lr, args.l2,
        init_weights=init_weights,
        freeze_mode=args.freeze_mode,
        masked_features=masked_features,
        legacy_l2_anchor=args.legacy_l2_anchor,
        anchor_weights=anchor_weights,
    )
    apply_feature_mask_to_net(net, masked_features)
    flat = flatten(net)
    check_net = net_from_flat(flat)
    for i in masked_set:
        for o in range(HIDDEN1):
            assert check_net["w1"][o][i] == 0.0, f"masked feature {i} has non-zero exported weight"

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

    legacy_drift = compute_legacy_drift(check_net, anchor_weights) if anchor_weights is not None else {
        "max_abs_diff": 0.0, "l2_diff": 0.0, "param_count": 0
    }
    if anchor_weights is not None:
        print(
            f"[nnue][legacy_drift] max_abs_diff={legacy_drift['max_abs_diff']:.8e} "
            f"l2_diff={legacy_drift['l2_diff']:.8e} params={legacy_drift['param_count']}"
        )
        if args.freeze_mode == "backbone_except_new_cols" and legacy_drift["max_abs_diff"] != 0.0:
            raise SystemExit(
                f"[nnue] quality gate failed: backbone_except_new_cols drifted legacy params "
                f"(max_abs_diff={legacy_drift['max_abs_diff']})"
            )

    source_val = compute_source_val_metrics(check_net, val_raw)
    for src_tag, label in (("extra", "anchor_extra"), ("primary", "primary_v13")):
        sv = source_val[src_tag]
        if sv["samples"] > 0:
            init_note = ""
            if init_source_val is not None and init_source_val[src_tag]["samples"] > 0:
                iv = init_source_val[src_tag]
                init_note = (
                    f" (init_mse={iv['val_mse']:.6f}, d_mse={sv['val_mse'] - iv['val_mse']:+.6f}; "
                    f"init_r={iv['pearson_r']:.4f}, d_r={sv['pearson_r'] - iv['pearson_r']:+.4f})"
                )
            print(
                f"[nnue][val_split:{label}] n={sv['samples']} val_mse={sv['val_mse']:.6f} "
                f"pearson_r={sv['pearson_r']:.4f}{init_note}"
            )
        else:
            print(f"[nnue][val_split:{label}] n=0")

    new_feature_table = []
    print("[nnue][f48..55_summary] idx | name                         | status | nz_rate | raw_std  | w1_col_l2")
    for idx in range(LEGACY_INPUT_DIM_V1, INPUT_DIM):
        is_masked = idx in masked_set
        st = raw_new_stats[idx]
        col_l2 = math.sqrt(sum(check_net["w1"][o][idx] ** 2 for o in range(HIDDEN1)))
        status_str = "MASKED" if is_masked else "ACTIVE"
        print(
            f"[nnue][f48..55_summary] {idx:3d} | {FEATURE_NAMES[idx]:<28s} | {status_str:<6s} | "
            f"{st['nonzero_rate']:7.4f} | {st['std']:8.5f} | {col_l2:9.6f}"
        )
        new_feature_table.append({
            "index": idx,
            "name": FEATURE_NAMES[idx],
            "masked": is_masked,
            "nonzero_rate": round(st["nonzero_rate"], 6),
            "raw_std": round(st["std"], 6),
            "w1_col_l2": round(col_l2, 6),
        })

    if not finite:
        raise SystemExit("[nnue] quality gate failed: non-finite parameters")
    if args.epochs > 0:
        if val_mse >= baseline:
            raise SystemExit("[nnue] quality gate failed: val_mse >= constant-mean baseline")
        if corr <= 0.0:
            raise SystemExit("[nnue] quality gate failed: non-positive Pearson r")
        if human_win and losses and sep <= 0.0:
            raise SystemExit("[nnue] quality gate failed: human wins are not separated from losses")

    coop_first = [s for s in val_raw if any(abs(float(x)) > 1e-9 for x in s["x"][48:56])]
    others = [s for s in val_raw if not any(abs(float(x)) > 1e-9 for x in s["x"][48:56])]
    ordered_golden = (coop_first + others)[:5]
    golden = []
    for s in ordered_golden:
        z_exp = [exp_num(v) for v in s["z"]]
        out, _, _, _, _ = forward(check_net, z_exp)
        golden.append({"input": z_exp, "output": exp_num(out)})

    payload = {
        # NOTE: the game's mod loader treats any top-level JSON with a numeric
        # "version" field as a manifest attempt. Use nnue_version instead so the
        # weight file is skipped cleanly like learned_values.json (zero new errors).
        "nnue_version": VERSION,
        "schema": SCHEMA_NAME,
        "feature_names": FEATURE_NAMES,
        "mean": mean,
        "std": std,
        "w1": flat["w1"],
        "b1": flat["b1"],
        "w2": flat["w2"],
        "b2": flat["b2"],
        "w3": flat["w3"],
        "b3": flat["b3"],
        "alpha": exp_num(export_alpha),
        "scale": exp_num(export_scale),
        "freeze_mode": args.freeze_mode,
        "legacy_l2_anchor": float(args.legacy_l2_anchor),
        "masked_features": masked_features,
        "active_new_features": active_new_features,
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
            "primary_files": primary_files,
            "extra_files": extra_files,
            "primary_samples": primary_samples,
            "extra_samples": extra_samples,
            "primary_weight_mult": round(float(args.primary_weight_mult), 6),
            "freeze_mode": args.freeze_mode,
            "legacy_l2_anchor": float(args.legacy_l2_anchor),
            "masked_features": masked_features,
            "active_new_features": active_new_features,
            "legacy_max_abs_diff": legacy_drift["max_abs_diff"],
            "legacy_l2_diff": round(legacy_drift["l2_diff"], 8),
            "extra_val_samples": source_val["extra"]["samples"],
            "extra_val_mse": round(source_val["extra"]["val_mse"], 8) if source_val["extra"]["val_mse"] is not None else None,
            "extra_val_pearson_r": round(source_val["extra"]["pearson_r"], 6) if source_val["extra"]["pearson_r"] is not None else None,
            "primary_val_samples": source_val["primary"]["samples"],
            "primary_val_mse": round(source_val["primary"]["val_mse"], 8) if source_val["primary"]["val_mse"] is not None else None,
            "primary_val_pearson_r": round(source_val["primary"]["pearson_r"], 6) if source_val["primary"]["pearson_r"] is not None else None,
            "new_feature_stats": new_feature_table,
        },
    }
    assert len(flat["w1"]) + len(flat["b1"]) + len(flat["w2"]) + len(flat["b2"]) + \
           len(flat["w3"]) + len(flat["b3"]) == WEIGHT_COUNT
    for path in (args.out, args.mirror):
        if not path:
            continue
        guard_frozen_output_path(path, args.allow_overwrite_frozen, "nnue")
        d = os.path.dirname(os.path.abspath(path))
        if d:
            os.makedirs(d, exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, separators=(",", ":"), allow_nan=False)
        print(f"[nnue] exported v{VERSION} -> {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
