#!/usr/bin/env python3
"""
Directive #5.195 — Pure-stdlib DeepSets trainer for dual-player deck + relic drafting.

Reads BattleTraces (+ HumanArchive) battle-*.jsonl, extracts (self_deck, ally_deck,
team_relics, context) per player at battle_start, splits 80/20 at the battle level,
trains phi_card (18->24, Mean+Max) + phi_relic (12->16, Mean+Max) + rho (138->64->32->1),
and exports deepsets_draft_weights.json for C# DeckDeepSetsEvaluator5_195.
"""

import argparse
import glob
import json
import math
import os
import random
import sys
import time

try:
    import numpy as np
    _HAS_NUMPY = True
except ImportError:
    np = None
    _HAS_NUMPY = False

_THIS_DIR = os.path.dirname(os.path.abspath(__file__))
if _THIS_DIR not in sys.path:
    sys.path.insert(0, _THIS_DIR)
from train_from_traces import (
    apply_party_balance_to_samples,
    compute_party_size_norm,
    compute_recency_weight,
    format_recency_stats,
    is_human_archive_path,
)

VERSION = 2
CARD_DIM = 18
CARD_HIDDEN = 24
RELIC_DIM = 12
RELIC_HIDDEN = 16
CTX_DIM = 11
RHO_IN = CARD_HIDDEN * 4 + RELIC_HIDDEN * 2 + CTX_DIM  # 139
RHO_H1 = 64
RHO_H2 = 32
ALPHA = 25.0
SCALE = 1.0

ACT2_IDS = {
    "MONSTER.BYRD", "MONSTER.CHOSEN", "MONSTER.SNECKO", "MONSTER.CENTURION", "MONSTER.MYSTIC",
    "MONSTER.SPHERIC_GUARDIAN", "MONSTER.SHELLED_PARASITE", "MONSTER.SNAKE_PLANT",
    "MONSTER.BOOK_OF_STABBING", "MONSTER.GREMLIN_LEADER", "MONSTER.TASKMASTER",
    "MONSTER.THE_CHAMP", "MONSTER.AUTOMATON", "MONSTER.BRONZE_AUTOMATON", "MONSTER.COLLECTOR",
}
BOSS_IDS = {
    "MONSTER.SLIME_BOSS", "MONSTER.THE_GUARDIAN", "MONSTER.HEXAGHOST",
    "MONSTER.CEREMONIAL_BEAST", "MONSTER.VANTOM", "MONSTER.SOUL_FYSH",
    "MONSTER.THE_CHAMP", "MONSTER.AUTOMATON", "MONSTER.BRONZE_AUTOMATON", "MONSTER.COLLECTOR",
}


def f32(x: float) -> float:
    if not math.isfinite(x):
        return 0.0
    return float(f"{x:.6g}")


def clamp(x: float, lo: float, hi: float) -> float:
    return lo if x < lo else (hi if x > hi else x)


def clamp01(x: float) -> float:
    return 0.0 if x < 0.0 else (1.0 if x > 1.0 else x)


def stable_hash(s: str) -> int:
    h = 2166136261
    for ch in s:
        h = ((h ^ ord(ch)) * 16777619) & 0xFFFFFFFF
    return h


def norm_token(raw: str) -> str:
    if not raw:
        return ""
    u = str(raw).strip().upper()
    if u.startswith("CARD."):
        u = u[5:]
    elif u.startswith("RELIC."):
        u = u[6:]
    plus = u.find("+")
    if plus >= 0:
        u = u[:plus]
    return u


def extract_card_features(formatted_card: str, card_ema: dict) -> list:
    dst = [0.0] * CARD_DIM
    if not formatted_card:
        return dst
    upg = "+1" in str(formatted_card)
    u = norm_token(formatted_card)
    if not u:
        return dst

    is_strike = u == "STRIKE" or u.startswith("STRIKE_")
    is_defend = u == "DEFEND" or u.startswith("DEFEND_")
    is_status_curse = any(k in u for k in (
        "WOUND", "DAZED", "BURN", "SLIME", "VOID", "CURSE", "INJURY", "CLUMSY",
        "REGRET", "DECAY", "DOUBT", "PAIN", "WRITHE", "PARASITE", "SHAME",
        "ASCENDERS_BANE", "NECRONOMICURSE", "SMOG",
    ))
    is_power = (not is_status_curse) and any(k in u for k in (
        "FORM", "INFLAME", "BARRICADE", "DEMON", "FEEL_NO_PAIN", "DARK_EMBRACE",
        "CORRUPTION", "RUPTURE", "METALLICIZE", "JUGGERNAUT", "FOOTWORK",
        "ACCURACY", "AFTERIMAGE", "ENVENOM", "NOXIOUS", "THOUSAND_CUTS",
        "DEFRAGMENT", "LOOP", "BIASED", "CREATIVE_AI", "ECHO_FORM",
        "ELECTRODYNAMICS", "CAPACITOR", "ORBIT", "SEEKING_EDGE", "PHANTOM_BLADES",
        "TOOLS", "POWER", "ACCELERANT", "CALCIFY",
        "COVERING_FIRE", "SONG_PATH", "VIOLENT_CHORD", "LULLABY",
        "SERRATED_ARROWS", "EXPLOSIVE_ARROWS", "YAH",
    ))
    is_skill = (not is_status_curse) and (not is_power) and (is_defend or any(k in u for k in (
        "BLOCK", "GUARD", "SHIELD", "DEFENSE", "SHRUG", "BACKFLIP", "BLUR",
        "DODGE", "SURVIVOR", "ACROBATICS", "PREPARED", "CALCULATED", "CATALYST",
        "DEADLY_POISON", "BLADE_DANCE", "CLOAK", "BURST", "ADRENALINE", "OFFERING",
        "BATTLE_TRANCE", "GLACIER", "COOLHEADED", "CHARGE_BATTERY", "HOLOGRAM",
        "SEEK", "TURBO", "GATHER_LIGHT", "VENERATE", "SUMMON", "BODYGUARD",
        "FLAME_BARRIER", "ENTRENCH", "IMPERVIOUS", "FLEX", "SPOT_WEAKNESS",
        "ARMAMENTS", "TRUE_GRIT", "BURNING_PACT", "SECOND_WIND", "SHOCKWAVE",
        "TERROR", "PIERCING_WAIL", "LEG_SWEEP", "MALAISE", "DEFLECT", "REFLEX",
        "TACTICIAN", "CONCENTRATE", "OUTMANEUVER", "SKIP", "KI_REST", "RUMMAGE", "TAKE_AIM",
    )))
    is_attack = (not is_status_curse) and (not is_power) and (not is_skill)

    cost = 1.0
    if any(k in u for k in ("WHIRLWIND", "SKEWER", "TEMPEST", "MALAISE", "MULTI_CAST", "REINFORCED_BODY")):
        cost = 2.0
    elif any(k in u for k in ("BLUDGEON", "METEOR", "DEMON_FORM", "ECHO_FORM", "BARRICADE", "CORRUPTION", "WRAITH_FORM", "VOID_FORM", "SOVEREIGN_BLADE")):
        cost = 3.0
    elif any(k in u for k in ("BASH", "UPPERCUT", "CARNAGE", "IMMOLATE", "FIEND_FIRE", "CLOTHESLINE", "LEG_SWEEP", "PREDATOR", "DASH", "GLACIER", "DOOM_AND_GLOOM", "SUNDER", "FLAME_BARRIER", "IMPERVIOUS", "FALLING_STAR")):
        cost = 2.0
    elif any(k in u for k in ("NEUTRALIZE", "FLEX", "ANGER", "CLASH", "BLOODLETTING", "WARCRY", "PREPARED", "DEFLECT", "SLICE", "BACKSTAB", "ENDLESS_AGONY", "ADRENALINE", "OFFERING", "GO_FOR_THE_EYES", "BEAM_CELL", "ZAP", "TURBO", "SEEK", "FINESSE", "FLASH_OF_STEEL", "MASTER_OF_STRATEGY", "SHIV", "ESCAPE_PLAN")):
        cost = 0.0

    dmg = 0.0
    if is_attack:
        dmg = (9.0 if upg else 6.0) if is_strike else ((20.0 if upg else 14.0) if cost >= 2.0 else (11.0 if upg else 8.0))
        if "BLUDGEON" in u:
            dmg = 42.0 if upg else 32.0
        elif "CARNAGE" in u or "IMMOLATE" in u:
            dmg = 28.0 if upg else 20.0
        elif "SUNDER" in u:
            dmg = 32.0 if upg else 24.0

    blk = 0.0
    if is_defend:
        blk = 8.0 if upg else 5.0
    elif is_skill and any(k in u for k in ("BLOCK", "SHRUG", "BACKFLIP", "SURVIVOR", "GLACIER", "FLAME_BARRIER", "IMPERVIOUS", "LEG_SWEEP", "DASH", "BODYGUARD", "BLUR", "DODGE", "DEFLECT", "ARMAMENTS", "TRUE_GRIT", "GATHER_LIGHT")):
        blk = 30.0 if "IMPERVIOUS" in u else (12.0 if cost >= 2.0 else 8.0)
        if upg:
            blk += 3.0

    is_multi = any(k in u for k in ("TWIN", "PUMMEL", "SWORD_BOOMERANG", "WHIRLWIND", "RIDDLE", "DAGGER_SPRAY", "BLADE_DANCE", "BARRAGE", "RIP_AND_TEAR", "FLURRY", "MULTI", "GLASS_KNIFE", "EVISCERATE", "SKEWER", "BANE"))
    is_aoe = any(k in u for k in ("CLEAVE", "WHIRLWIND", "IMMOLATE", "DAGGER_SPRAY", "ALL_OUT_ATTACK", "SWEEPING_BEAM", "DOOM_AND_GLOOM", "ELECTRODYNAMICS", "SHOCKWAVE", "PIERCING_WAIL", "CRIPPLING"))
    draw = 0.0
    if any(k in u for k in ("ACROBATICS", "BACKFLIP", "SHRUG", "POMMEL", "COOLHEADED", "SKIM", "BATTLE_TRANCE", "OFFERING", "ADRENALINE", "MASTER_OF_STRATEGY", "PREDATOR", "EXPERTISE", "CALCULATED", "PREPARED", "FINESSE", "FLASH_OF_STEEL", "ESCAPE_PLAN", "BURNING_PACT")):
        draw = 3.0 if any(k in u for k in ("ACROBATICS", "SKIM", "BATTLE_TRANCE", "OFFERING", "MASTER_OF_STRATEGY")) else 1.0
    energy_gain = any(k in u for k in ("ADRENALINE", "OFFERING", "SEEING_RED", "BLOODLETTING", "TACTICIAN", "CONCENTRATE", "OUTMANEUVER", "TURBO", "AGGREGATE", "FUSION", "CHARGE_BATTERY", "ORBIT", "SUBROUTINE"))
    debuff = any(k in u for k in ("BASH", "UPPERCUT", "SHOCKWAVE", "CLOTHESLINE", "NEUTRALIZE", "SUCKER", "LEG_SWEEP", "MALAISE", "TERROR", "POISON", "NOXIOUS", "CATALYST", "DOOM", "BEAM_CELL", "GO_FOR_THE_EYES", "TRIP", "BLIND", "BLIGHT"))
    scaling = is_power or any(k in u for k in ("STRENGTH", "FLEX", "SPOT_WEAKNESS", "LIMIT_BREAK", "ORB", "FROST", "LIGHTNING", "DARK", "FOCUS", "DUALCAST", "ZAP", "STAR", "FORGE", "SOVEREIGN", "OSTY", "SHIV", "BLADE_DANCE", "DISCARD", "EXHAUST", "CATALYST", "DOOM", "SOUL", "AIM", "_SHOT", "WAH_", "KI_", "CHO_", "RHYTHM_STRIKE", "BOW_SMACK", "ARROW_STAB"))
    exhaust = any(k in u for k in ("OFFERING", "EXHUME", "FIEND_FIRE", "TRUE_GRIT", "BURNING_PACT", "SECOND_WIND", "IMPERVIOUS", "ADRENALINE", "CALCULATED", "MALAISE", "BACKSTAB", "SHIV", "SEEK", "BOOT_SEQUENCE", "CHILL", "VOID", "APPARITION", "MASTER_OF_STRATEGY"))

    ema = float((card_ema.get(u) or {}).get("bonus_score", 0.0)) if isinstance(card_ema, dict) else 0.0

    dst[0] = clamp01(cost / 5.0)
    dst[1] = 1.0 if is_attack else 0.0
    dst[2] = 1.0 if is_skill else 0.0
    dst[3] = 1.0 if is_power else 0.0
    dst[4] = 1.0 if is_status_curse else 0.0
    dst[5] = 1.0 if upg else 0.0
    dst[6] = 1.0 if is_strike else 0.0
    dst[7] = 1.0 if is_defend else 0.0
    dst[8] = clamp01(dmg / 40.0)
    dst[9] = clamp01(blk / 40.0)
    dst[10] = 1.0 if is_multi else 0.0
    dst[11] = 1.0 if is_aoe else 0.0
    dst[12] = clamp01(draw / 5.0)
    dst[13] = 1.0 if energy_gain else 0.0
    dst[14] = 1.0 if debuff else 0.0
    dst[15] = 1.0 if scaling else 0.0
    dst[16] = 1.0 if exhaust else 0.0
    dst[17] = clamp(ema / 10.0, -1.0, 1.0)
    return dst


def extract_relic_features(relic_id: str) -> list:
    dst = [0.0] * RELIC_DIM
    u = norm_token(relic_id)
    if not u:
        return dst
    h = stable_hash(u)
    b0 = h % 4
    b1 = (h >> 2) % 4
    dst[b0] = 1.0
    if b1 != b0:
        dst[b1] = 0.5

    if any(k in u for k in ("LANTERN", "FLOWER", "SUNDIAL", "NUNCHAKU", "TEA_SET", "ENERGY", "SOZU", "ECTOPLASM", "CURSED_KEY", "COFFEE", "FUSION", "VELVET", "SLAVERS", "RUNIC_DOME", "PHILOSOPHER", "MUMMIFIED", "ART_OF_WAR", "ICE_CREAM")):
        dst[4] = 1.0
    if any(k in u for k in ("BAG_OF_PREP", "CENTENNIAL", "GAMBLING", "INK_BOTTLE", "RING_OF", "SNECKO", "UNCEASING", "POCKETWATCH", "PYRAMID", "SCROLL", "DRAW")):
        dst[5] = 1.0
    if any(k in u for k in ("SHURIKEN", "KUNAI", "GIRYA", "VAJRA", "SMOOTH_STONE", "SLING", "DU_VU", "MUTAGENIC", "RED_SKULL", "CLOCKWORK", "STRENGTH", "DEXTERITY")):
        dst[6] = 1.0
    if any(k in u for k in ("ANCHOR", "HORN_CLEAT", "CAPTAINS_WHEEL", "FAN", "CALIPERS", "THREAD", "ORICHALCUM", "TORII", "TUNGSTEN", "BANDAGES", "ABACUS", "BLOCK")):
        dst[7] = 1.0
    if any(k in u for k in ("BLOOD", "MEAT", "FEATHER", "PILLOW", "STRAWBERRY", "PEAR", "MANGO", "WAFFLE", "MEAL_TICKET", "ORNITHOPTER", "HEAL")):
        dst[8] = 1.0
    if any(k in u for k in ("WHITE_BEAST", "POTION", "SACRED_BARK", "ORNITHOPTER")):
        dst[9] = 1.0
    if any(k in u for k in ("CORE", "DATA_DISK", "CABLES", "EMOTION_CHIP", "INSERTER", "CAPACITOR", "VIRUS", "BATTERY", "ORB", "FOCUS")):
        dst[10] = 1.0
    if any(k in u for k in ("STAR", "SOLAR", "REGENT", "OSTY", "SOUL", "DOOM", "NECRO", "FOOL", "ARROW", "SOVEREIGN", "DIVINE")):
        dst[11] = 1.0
    return dst


def extract_context(act: int, floor: int, self_n: int, ally_n: int, self_hp_r: float, ally_hp_r: float,
                    boss_vantom: bool, map_overgrowth: bool, map_underdocks: bool, char_id: str,
                    party_size: int = 2) -> list:
    return [
        clamp01(act / 3.0),
        clamp01(floor / 50.0),
        clamp01(self_n / 40.0),
        clamp01(ally_n / 40.0),
        clamp01(self_hp_r),
        clamp01(ally_hp_r),
        1.0 if boss_vantom else 0.0,
        1.0 if map_overgrowth else 0.0,
        1.0 if map_underdocks else 0.0,
        (stable_hash(norm_token(char_id)) % 100) / 100.0,
        compute_party_size_norm(party_size),
    ]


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


def load_card_ema() -> dict:
    for p in (
        r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\learned_values.json",
        r"F:\dev\AiTeammate\mod\learned_values.json",
    ):
        if os.path.exists(p):
            try:
                with open(p, "r", encoding="utf-8") as fh:
                    data = json.load(fh)
                if isinstance(data, dict):
                    return data.get("card_ema", {}) or {}
            except Exception:
                pass
    return {}


def load_human_macro_samples(macro_dir: str, card_ema: dict) -> list:
    archive_dir = os.path.join(macro_dir, "HumanMacroArchive")
    if not os.path.isdir(archive_dir):
        return []
    now_ts = time.time()
    out = []
    for path in sorted(glob.glob(os.path.join(archive_dir, "macro-*.jsonl"))):
        recency_w = compute_recency_weight(path, now_ts=now_ts, is_human=True)
        records = []
        try:
            with open(path, "r", encoding="utf-8-sig", errors="ignore") as fh:
                for line in fh:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        records.append(json.loads(line))
                    except Exception:
                        continue
        except OSError:
            continue
        if not records:
            continue
        run_won = any(str(r.get("decision_kind", "")) == "run_end" and str(r.get("chosen", "")).lower() == "win" for r in records)
        max_act = max((int(r.get("act", 0)) for r in records), default=0)
        y_val = 0.85 if run_won else (0.55 if max_act >= 1 else 0.25)
        for r in records:
            if r.get("decision_kind") != "card_reward" or str(r.get("source", "")).lower() != "human_observer":
                continue
            chosen = str(r.get("chosen", ""))
            if not chosen or chosen == "SKIP":
                continue
            self_cards = list(r.get("self_deck", []) or [])
            if not self_cards:
                continue
            self_cards.append(chosen)
            ally_cards = list(r.get("ally_deck", []) or [])
            relics = [extract_relic_features(x) for x in (list(r.get("self_relics", []) or []) + list(r.get("ally_relics", []) or []))]
            self_deck = [extract_card_features(c, card_ema) for c in self_cards]
            ally_deck = [extract_card_features(c, card_ema) for c in ally_cards]
            act_1b = max(1, int(r.get("act", 0)) + 1)
            floor_1b = max(1, int(r.get("floor", 1)))
            p1_hp = float(r.get("p1_hp", 50))
            p1_max = max(1.0, float(r.get("p1_max_hp", 70)))
            p2_hp = float(r.get("p2_hp", 50))
            p2_max = max(1.0, float(r.get("p2_max_hp", 70)))
            party_size = max(2, min(4, int(r.get("party_size") or (len(r.get("players") or []) if isinstance(r.get("players"), list) else 0) or 2)))
            ctx = extract_context(
                act_1b, floor_1b, len(self_deck), len(ally_deck),
                clamp(p1_hp / p1_max, 0.0, 1.0), clamp(p2_hp / p2_max, 0.0, 1.0),
                False, False, False, str(r.get("p1_char", "")), party_size=party_size,
            )
            out.append({
                "self": self_deck,
                "ally": ally_deck,
                "relics": relics,
                "ctx": ctx,
                "party_size": party_size,
                "y": y_val,
                "w": 2.5 * recency_w,
                "human": True,
            })
    return out


def load_samples(trace_dir: str, card_ema: dict, macro_dir: str = None):
    files = collect_dedup_battle_files(trace_dir)
    now_ts = time.time()
    recency_weights = []
    train_battles, val_battles = [], []
    for path in files:
        recency_w = compute_recency_weight(path, now_ts=now_ts, is_human=is_human_archive_path(path))
        recency_weights.append(recency_w)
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
        start_players = [p for p in bs.get("players", []) if isinstance(p, dict)]
        if not start_players:
            continue
        final_map = {p.get("actor"): p for p in be.get("final_players", []) if isinstance(p, dict)}
        start_hp = sum(float(p.get("hp", 0)) for p in start_players)
        start_max = max(1.0, sum(float(p.get("max_hp", 1)) for p in start_players))
        end_hp = sum(float(p.get("hp", 0)) for p in final_map.values())
        loss_ratio = clamp((start_hp - end_hp) / start_max, 0.0, 1.0)
        if result == "abandoned":
            if not final_map:
                continue
            if end_hp <= 0 or (start_hp > 0 and loss_ratio >= 0.55):
                result = "lose"
            else:
                continue
        if result not in ("win", "lose"):
            continue

        enemies = [str(e.get("id", "")).upper() for e in bs.get("enemies", []) if isinstance(e, dict)]
        act = 2 if any(e in ACT2_IDS for e in enemies) else 1
        room_type = str(bs.get("room_type", "")).lower()
        is_boss = "boss" in room_type or any(e in BOSS_IDS for e in enemies)
        boss_vantom = any("VANTOM" in e for e in enemies)
        human = any(str(e.get("actor_control", "")).lower() in ("human_local", "human_remote") for e in events)

        deck_avg = sum(len(p.get("deck", []) or []) for p in start_players) / max(1, len(start_players))
        floor_est = max(1, min(50, int(round((act - 1) * 17 + max(0, deck_avg - 10) * 1.5 + 1))))
        if result == "win":
            y = clamp(max(0.15, 1.0 - 0.75 * loss_ratio) + 0.15 * min(1.0, (act - 1) * 0.5 + floor_est / 34.0), -1.0, 1.0)
        else:
            y = clamp(-1.0 + 0.25 * min(1.0, floor_est / 34.0), -1.0, 1.0)

        team_relics = []
        for p in start_players:
            for r in (p.get("relics", []) or []):
                team_relics.append(extract_relic_features(r))

        b_samples = []
        party_size = max(2, min(4, int(bs.get("party_size") or len(start_players) or 2)))
        for idx, me in enumerate(start_players):
            hp = float(me.get("hp", 0))
            if hp <= 0:
                continue
            max_hp = max(1.0, float(me.get("max_hp", 1)))
            self_deck = [extract_card_features(c, card_ema) for c in (me.get("deck", []) or [])]
            ally = next((p for j, p in enumerate(start_players) if j != idx and float(p.get("hp", 0)) > 0), None)
            ally_deck = [extract_card_features(c, card_ema) for c in (ally.get("deck", []) or [])] if ally else []
            ally_hp_r = (float(ally.get("hp", 0)) / max(1.0, float(ally.get("max_hp", 1)))) if ally else 0.0
            ctx = extract_context(
                act, floor_est, len(self_deck), len(ally_deck), hp / max_hp, ally_hp_r,
                boss_vantom, False, False, str(me.get("character", "")), party_size=party_size,
            )
            w = 2.5 if (human and result == "win") else (1.5 if human else 1.0)
            if act >= 2 or is_boss:
                w *= 1.5
            w *= recency_w
            b_samples.append({
                "self": self_deck,
                "ally": ally_deck,
                "relics": team_relics,
                "ctx": ctx,
                "party_size": party_size,
                "y": y,
                "w": w,
                "human": human,
                "result": result,
            })

        if not b_samples:
            continue
        bid = str(bs.get("battle_id") or os.path.basename(path))
        for bs_item in b_samples:
            bs_item["bid"] = bid
        is_val = (stable_hash(bid) % 5) == 0
        (val_battles if is_val else train_battles).extend(b_samples)
    macro_root = macro_dir or os.environ.get("AITEAMMATE_MACRO_TRACE_DIR", os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\MacroTraces"))
    human_macro_s = load_human_macro_samples(macro_root, card_ema)
    if human_macro_s:
        train_battles.extend(human_macro_s)
    return train_battles, val_battles


def init_net(seed: int):
    rng = random.Random(seed)
    def mat(rows, cols):
        lim = math.sqrt(6.0 / (rows + cols))
        return [[rng.uniform(-lim, lim) for _ in range(cols)] for _ in range(rows)]
    return {
        "w_card": mat(CARD_HIDDEN, CARD_DIM),
        "b_card": [0.0] * CARD_HIDDEN,
        "w_relic": mat(RELIC_HIDDEN, RELIC_DIM),
        "b_relic": [0.0] * RELIC_HIDDEN,
        "w_rho1": mat(RHO_H1, RHO_IN),
        "b_rho1": [0.0] * RHO_H1,
        "w_rho2": mat(RHO_H2, RHO_H1),
        "b_rho2": [0.0] * RHO_H2,
        "w_rho3": [rng.uniform(-0.1, 0.1) for _ in range(RHO_H2)],
        "b_rho3": [0.0],
    }


def pool_set(items, w, b, hidden):
    if not items:
        return [0.0] * hidden, [0.0] * hidden, [], [-1] * hidden
    encoded = []
    sums = [0.0] * hidden
    maxv = [0.0] * hidden
    argmax = [0] * hidden
    for idx, x in enumerate(items):
        row = [0.0] * hidden
        for o in range(hidden):
            acc = b[o]
            wo = w[o]
            for i in range(len(x)):
                acc += wo[i] * x[i]
            v = clamp01(acc)
            row[o] = v
            sums[o] += v
            if idx == 0 or v > maxv[o]:
                maxv[o] = v
                argmax[o] = idx
        encoded.append(row)
    inv = 1.0 / len(items)
    meanv = [s * inv for s in sums]
    return meanv, maxv, encoded, argmax


def forward_sample(net, sample):
    s_mean, s_max, s_enc, s_arg = pool_set(sample["self"], net["w_card"], net["b_card"], CARD_HIDDEN)
    a_mean, a_max, a_enc, a_arg = pool_set(sample["ally"], net["w_card"], net["b_card"], CARD_HIDDEN)
    r_mean, r_max, r_enc, r_arg = pool_set(sample["relics"], net["w_relic"], net["b_relic"], RELIC_HIDDEN)
    rho_in = s_mean + s_max + a_mean + a_max + r_mean + r_max + sample["ctx"]

    h1 = [0.0] * RHO_H1
    for o in range(RHO_H1):
        acc = net["b_rho1"][o]
        wo = net["w_rho1"][o]
        for i in range(RHO_IN):
            acc += wo[i] * rho_in[i]
        h1[o] = clamp01(acc)

    h2 = [0.0] * RHO_H2
    for o in range(RHO_H2):
        acc = net["b_rho2"][o]
        wo = net["w_rho2"][o]
        for i in range(RHO_H1):
            acc += wo[i] * h1[i]
        h2[o] = clamp01(acc)

    out_lin = net["b_rho3"][0]
    w3 = net["w_rho3"]
    for i in range(RHO_H2):
        out_lin += w3[i] * h2[i]
    v = math.tanh(out_lin)
    cache = (s_enc, s_arg, a_enc, a_arg, r_enc, r_arg, rho_in, h1, h2, v)
    return v, cache


def zero_grad():
    return {
        "w_card": [[0.0] * CARD_DIM for _ in range(CARD_HIDDEN)],
        "b_card": [0.0] * CARD_HIDDEN,
        "w_relic": [[0.0] * RELIC_DIM for _ in range(RELIC_HIDDEN)],
        "b_relic": [0.0] * RELIC_HIDDEN,
        "w_rho1": [[0.0] * RHO_IN for _ in range(RHO_H1)],
        "b_rho1": [0.0] * RHO_H1,
        "w_rho2": [[0.0] * RHO_H1 for _ in range(RHO_H2)],
        "b_rho2": [0.0] * RHO_H2,
        "w_rho3": [0.0] * RHO_H2,
        "b_rho3": [0.0],
    }


def backprop_sample(net, sample, grad, cache, weight_scale: float):
    s_enc, s_arg, a_enc, a_arg, r_enc, r_arg, rho_in, h1, h2, v = cache
    err = (v - sample["y"]) * weight_scale
    d_out = 2.0 * err * (1.0 - v * v)

    grad["b_rho3"][0] += d_out
    dh2 = [0.0] * RHO_H2
    w3 = net["w_rho3"]
    gw3 = grad["w_rho3"]
    for i in range(RHO_H2):
        gw3[i] += d_out * h2[i]
        if 0.0 < h2[i] < 1.0:
            dh2[i] = d_out * w3[i]

    dh1 = [0.0] * RHO_H1
    for o in range(RHO_H2):
        g = dh2[o]
        if g == 0.0:
            continue
        grad["b_rho2"][o] += g
        gwo = grad["w_rho2"][o]
        wo = net["w_rho2"][o]
        for i in range(RHO_H1):
            gwo[i] += g * h1[i]
            if 0.0 < h1[i] < 1.0:
                dh1[i] += g * wo[i]

    drho_in = [0.0] * RHO_IN
    for o in range(RHO_H1):
        g = dh1[o]
        if g == 0.0:
            continue
        grad["b_rho1"][o] += g
        gwo = grad["w_rho1"][o]
        wo = net["w_rho1"][o]
        for i in range(RHO_IN):
            gwo[i] += g * rho_in[i]
            drho_in[i] += g * wo[i]

    def accum_set(items, enc, argm, off_mean, off_max, hidden, gw, gb):
        n = len(items)
        if n == 0:
            return
        inv = 1.0 / n
        for idx, x in enumerate(items):
            ev = enc[idx]
            for o in range(hidden):
                if not (0.0 < ev[o] < 1.0):
                    continue
                go = drho_in[off_mean + o] * inv
                if argm[o] == idx:
                    go += drho_in[off_max + o]
                if go == 0.0:
                    continue
                gb[o] += go
                gwo = gw[o]
                for i in range(len(x)):
                    gwo[i] += go * x[i]

    accum_set(sample["self"], s_enc, s_arg, 0, CARD_HIDDEN, CARD_HIDDEN, grad["w_card"], grad["b_card"])
    accum_set(sample["ally"], a_enc, a_arg, CARD_HIDDEN * 2, CARD_HIDDEN * 3, CARD_HIDDEN, grad["w_card"], grad["b_card"])
    accum_set(sample["relics"], r_enc, r_arg, CARD_HIDDEN * 4, CARD_HIDDEN * 4 + RELIC_HIDDEN, RELIC_HIDDEN, grad["w_relic"], grad["b_relic"])


def adam_step(net, grad, st, lr: float, l2: float, t: int):
    b1, b2, eps = 0.9, 0.999, 1e-8
    b1c = 1.0 - b1 ** t
    b2c = 1.0 - b2 ** t
    for key in net:
        p = net[key]
        g = grad[key]
        m, v = st[key]
        if isinstance(p[0], list):
            for r in range(len(p)):
                pr, gr, mr, vr = p[r], g[r], m[r], v[r]
                for c in range(len(pr)):
                    gc = gr[c] + l2 * pr[c]
                    mr[c] = b1 * mr[c] + (1.0 - b1) * gc
                    vr[c] = b2 * vr[c] + (1.0 - b2) * gc * gc
                    pr[c] -= lr * (mr[c] / b1c) / (math.sqrt(vr[c] / b2c) + eps)
        else:
            decay = l2 if key.startswith("w_") else 0.0
            for c in range(len(p)):
                gc = g[c] + decay * p[c]
                m[c] = b1 * m[c] + (1.0 - b1) * gc
                v[c] = b2 * v[c] + (1.0 - b2) * gc * gc
                p[c] -= lr * (m[c] / b1c) / (math.sqrt(v[c] / b2c) + eps)


def eval_mse(net, samples):
    wsum = 0.0
    loss = 0.0
    pairs = []
    for s in samples:
        p, _ = forward_sample(net, s)
        d = p - s["y"]
        loss += s["w"] * d * d
        wsum += s["w"]
        pairs.append((p, s["y"]))
    return (loss / max(1e-9, wsum)), pairs


def pearson(pairs):
    n = len(pairs)
    if n < 2:
        return 0.0
    mx = sum(p for p, _ in pairs) / n
    my = sum(y for _, y in pairs) / n
    num = sum((p - mx) * (y - my) for p, y in pairs)
    dx = math.sqrt(sum((p - mx) ** 2 for p, _ in pairs))
    dy = math.sqrt(sum((y - my) ** 2 for _, y in pairs))
    return num / (dx * dy) if dx > 1e-9 and dy > 1e-9 else 0.0


def clone_net(net):
    out = {}
    for k, v in net.items():
        out[k] = [row[:] for row in v] if isinstance(v[0], list) else v[:]
    return out


def flatten_net(net):
    flat = {}
    for k, v in net.items():
        if isinstance(v[0], list):
            flat[k] = [f32(x) for row in v for x in row]
        else:
            flat[k] = [f32(x) for x in v]
    return flat


# ---------------------------------------------------------------------------
# Directive #5.231 Task 2.1: Optional NumPy vectorized forward / backward / Adam
# ---------------------------------------------------------------------------

def net_to_np(net):
    return {k: np.array(v, dtype=np.float64) for k, v in net.items()}


def np_to_net(net_np):
    out = {}
    for k, arr in net_np.items():
        out[k] = arr.tolist()
    return out


def clone_net_np(net_np):
    return {k: v.copy() for k, v in net_np.items()}


def zero_grad_np(net_np):
    return {k: np.zeros_like(v) for k, v in net_np.items()}


def _pack_set_field(samples, key, dim):
    bsz = len(samples)
    lens = np.array([len(s[key]) for s in samples], dtype=np.int64)
    max_len = int(lens.max()) if bsz > 0 else 0
    if max_len == 0:
        return np.zeros((bsz, 0, dim), dtype=np.float64), lens
    buf = np.zeros((bsz, max_len, dim), dtype=np.float64)
    for b, s in enumerate(samples):
        items = s[key]
        if items:
            buf[b, :len(items), :] = items
    return buf, lens


def pack_deepsets_batch(samples):
    x_self, l_self = _pack_set_field(samples, "self", CARD_DIM)
    x_ally, l_ally = _pack_set_field(samples, "ally", CARD_DIM)
    x_relic, l_relic = _pack_set_field(samples, "relics", RELIC_DIM)
    ctx = np.array([s["ctx"] for s in samples], dtype=np.float64) if samples else np.zeros((0, CTX_DIM), dtype=np.float64)
    y = np.array([s["y"] for s in samples], dtype=np.float64)
    w = np.array([s["w"] for s in samples], dtype=np.float64)
    return {
        "x_self": x_self, "l_self": l_self,
        "x_ally": x_ally, "l_ally": l_ally,
        "x_relic": x_relic, "l_relic": l_relic,
        "ctx": ctx, "y": y, "w": w,
    }


def _pool_set_np(X, lens, W, b, hidden):
    bsz = X.shape[0]
    M = X.shape[1]
    if M == 0 or bsz == 0:
        return (
            np.zeros((bsz, hidden), dtype=np.float64),
            np.zeros((bsz, hidden), dtype=np.float64),
            np.zeros((bsz, M, hidden), dtype=np.float64),
            np.full((bsz, hidden), -1, dtype=np.int64),
        )
    idx = np.arange(M)[None, :]
    mask = idx < lens[:, None]  # (B, M)
    pre = X @ W.T + b  # (B, M, H)
    enc = np.clip(pre, 0.0, 1.0)
    enc_masked = np.where(mask[:, :, None], enc, 0.0)
    inv_lens = np.where(lens > 0, 1.0 / np.maximum(lens, 1), 0.0)[:, None]
    meanv = enc_masked.sum(axis=1) * inv_lens

    enc_for_max = np.where(mask[:, :, None], enc, -np.inf)
    argmax = np.argmax(enc_for_max, axis=1)
    maxv = np.take_along_axis(enc_for_max, argmax[:, None, :], axis=1)[:, 0, :]
    empty_rows = lens <= 0
    if np.any(empty_rows):
        maxv[empty_rows, :] = 0.0
        argmax[empty_rows, :] = -1
    return meanv, maxv, enc_masked, argmax


def forward_batch_np(net_np, packed):
    s_mean, s_max, s_enc, s_arg = _pool_set_np(packed["x_self"], packed["l_self"], net_np["w_card"], net_np["b_card"], CARD_HIDDEN)
    a_mean, a_max, a_enc, a_arg = _pool_set_np(packed["x_ally"], packed["l_ally"], net_np["w_card"], net_np["b_card"], CARD_HIDDEN)
    r_mean, r_max, r_enc, r_arg = _pool_set_np(packed["x_relic"], packed["l_relic"], net_np["w_relic"], net_np["b_relic"], RELIC_HIDDEN)
    rho_in = np.concatenate([s_mean, s_max, a_mean, a_max, r_mean, r_max, packed["ctx"]], axis=1)
    h1 = np.clip(rho_in @ net_np["w_rho1"].T + net_np["b_rho1"], 0.0, 1.0)
    h2 = np.clip(h1 @ net_np["w_rho2"].T + net_np["b_rho2"], 0.0, 1.0)
    out_lin = h2 @ net_np["w_rho3"] + net_np["b_rho3"][0]
    v = np.tanh(out_lin)
    cache = (s_enc, s_arg, a_enc, a_arg, r_enc, r_arg, rho_in, h1, h2, v)
    return v, cache


def _accum_set_np(X, lens, enc, argm, drho_mean, drho_max, hidden, gw, gb):
    bsz, M, dim = X.shape
    if M == 0 or bsz == 0:
        return
    inv_lens = np.where(lens > 0, 1.0 / np.maximum(lens, 1), 0.0)[:, None, None]
    g_enc = np.broadcast_to(drho_mean[:, None, :] * inv_lens, (bsz, M, hidden)).copy()
    non_empty = np.flatnonzero(lens > 0)
    if non_empty.size > 0:
        b_ne = non_empty[:, None]
        h_idx = np.arange(hidden)[None, :]
        g_enc[b_ne, argm[b_ne, h_idx], h_idx] += drho_max[b_ne, h_idx]
    mask = (np.arange(M)[None, :] < lens[:, None])[:, :, None]
    active = (enc > 0.0) & (enc < 1.0) & mask
    d_enc = g_enc * active
    d_enc_2d = d_enc.reshape(bsz * M, hidden)
    X_2d = X.reshape(bsz * M, dim)
    gb += d_enc_2d.sum(axis=0)
    gw += d_enc_2d.T @ X_2d


def backprop_batch_np(net_np, packed, cache, grad_np, weight_scale):
    s_enc, s_arg, a_enc, a_arg, r_enc, r_arg, rho_in, h1, h2, v = cache
    err = (v - packed["y"]) * weight_scale
    d_out = 2.0 * err * (1.0 - v * v)

    grad_np["b_rho3"][0] += d_out.sum()
    grad_np["w_rho3"] += d_out @ h2
    dh2 = np.outer(d_out, net_np["w_rho3"]) * ((h2 > 0.0) & (h2 < 1.0))

    grad_np["b_rho2"] += dh2.sum(axis=0)
    grad_np["w_rho2"] += dh2.T @ h1
    dh1 = (dh2 @ net_np["w_rho2"]) * ((h1 > 0.0) & (h1 < 1.0))

    grad_np["b_rho1"] += dh1.sum(axis=0)
    grad_np["w_rho1"] += dh1.T @ rho_in
    drho_in = dh1 @ net_np["w_rho1"]

    _accum_set_np(
        packed["x_self"], packed["l_self"], s_enc, s_arg,
        drho_in[:, 0:CARD_HIDDEN], drho_in[:, CARD_HIDDEN:CARD_HIDDEN * 2],
        CARD_HIDDEN, grad_np["w_card"], grad_np["b_card"],
    )
    _accum_set_np(
        packed["x_ally"], packed["l_ally"], a_enc, a_arg,
        drho_in[:, CARD_HIDDEN * 2:CARD_HIDDEN * 3], drho_in[:, CARD_HIDDEN * 3:CARD_HIDDEN * 4],
        CARD_HIDDEN, grad_np["w_card"], grad_np["b_card"],
    )
    _accum_set_np(
        packed["x_relic"], packed["l_relic"], r_enc, r_arg,
        drho_in[:, CARD_HIDDEN * 4:CARD_HIDDEN * 4 + RELIC_HIDDEN],
        drho_in[:, CARD_HIDDEN * 4 + RELIC_HIDDEN:CARD_HIDDEN * 4 + RELIC_HIDDEN * 2],
        RELIC_HIDDEN, grad_np["w_relic"], grad_np["b_relic"],
    )


def adam_step_np(net_np, grad_np, st_np, lr: float, l2: float, t: int):
    b1, b2, eps = 0.9, 0.999, 1e-8
    b1c = 1.0 - b1 ** t
    b2c = 1.0 - b2 ** t
    for key in net_np:
        p = net_np[key]
        g = grad_np[key]
        m, v = st_np[key]
        decay = l2 if key.startswith("w_") else 0.0
        gc = g + decay * p if decay != 0.0 else g
        m *= b1
        m += (1.0 - b1) * gc
        v *= b2
        v += (1.0 - b2) * (gc * gc)
        p -= lr * (m / b1c) / (np.sqrt(v / b2c) + eps)


def eval_mse_np(net_np, samples, batch_size: int = 512):
    wsum = 0.0
    loss = 0.0
    pairs = []
    for start in range(0, len(samples), batch_size):
        chunk = samples[start:start + batch_size]
        packed = pack_deepsets_batch(chunk)
        pred, _ = forward_batch_np(net_np, packed)
        diff = pred - packed["y"]
        loss += float(np.sum(packed["w"] * diff * diff))
        wsum += float(np.sum(packed["w"]))
        for p_val, y_val in zip(pred.tolist(), packed["y"].tolist()):
            pairs.append((p_val, y_val))
    return (loss / max(1e-9, wsum)), pairs


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--trace-dir", default=os.environ.get("AITEAMMATE_BATTLE_TRACE_DIR", os.path.expandvars(r"%APPDATA%\SlayTheSpire2\logs\BattleTraces")))
    ap.add_argument("--out", default=r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\deepsets_draft_weights.json")
    ap.add_argument("--mirror", default=r"F:\dev\AiTeammate\mod\deepsets_draft_weights.json")
    ap.add_argument("--epochs", type=int, default=18)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--lr", type=float, default=0.0015)
    ap.add_argument("--l2", type=float, default=1e-4)
    ap.add_argument("--seed", type=int, default=5195)
    args = ap.parse_args(argv)

    card_ema = load_card_ema()
    train_s, val_s = load_samples(args.trace_dir, card_ema)
    recency_ws = [s["w"] for s in train_s + val_s]
    if recency_ws:
        print(f"[deepsets] weighted_samples n={len(recency_ws)} min_w={min(recency_ws):.3f} mean_w={sum(recency_ws)/len(recency_ws):.3f} max_w={max(recency_ws):.3f}")
    print(f"[deepsets] samples train={len(train_s)} val={len(val_s)}")
    if len(train_s) < 20 or len(val_s) < 5:
        print("[deepsets] insufficient samples")
        return 1
    apply_party_balance_to_samples(train_s, "deepsets")

    net = init_net(args.seed)
    rng = random.Random(args.seed)
    best_net = clone_net(net)
    best_mse = float("inf")
    patience = 0
    step = 0

    if _HAS_NUMPY:
        print(f"[deepsets][numpy] vectorized backend enabled (numpy={np.__version__})")
        net_np = net_to_np(net)
        st_np = {k: (np.zeros_like(v), np.zeros_like(v)) for k, v in net_np.items()}
        best_np = clone_net_np(net_np)
        val_batches = [pack_deepsets_batch(val_s[s:s + 512]) for s in range(0, len(val_s), 512)]
        for ep in range(1, args.epochs + 1):
            idx = list(range(len(train_s)))
            rng.shuffle(idx)
            for start in range(0, len(idx), args.batch):
                batch_samples = [train_s[i] for i in idx[start:start + args.batch]]
                packed = pack_deepsets_batch(batch_samples)
                grad_np = zero_grad_np(net_np)
                wsum = float(packed["w"].sum()) or 1.0
                _, cache = forward_batch_np(net_np, packed)
                backprop_batch_np(net_np, packed, cache, grad_np, packed["w"] / wsum)
                step += 1
                adam_step_np(net_np, grad_np, st_np, args.lr, args.l2, step)
            vloss = 0.0
            vwsum = 0.0
            for vp in val_batches:
                pred, _ = forward_batch_np(net_np, vp)
                d = pred - vp["y"]
                vloss += float(np.sum(vp["w"] * d * d))
                vwsum += float(np.sum(vp["w"]))
            vmse = vloss / max(1e-9, vwsum)
            print(f"[deepsets] epoch={ep} val_mse={vmse:.6f} best={min(best_mse, vmse):.6f}")
            if vmse < best_mse - 1e-5:
                best_mse = vmse
                best_np = clone_net_np(net_np)
                patience = 0
            else:
                patience += 1
                if patience >= 4:
                    break
        best_net = np_to_net(best_np)
        val_mse, pairs = eval_mse_np(best_np, val_s)
    else:
        st = {k: (zero_grad()[k], zero_grad()[k]) for k in net}
        for ep in range(1, args.epochs + 1):
            idx = list(range(len(train_s)))
            rng.shuffle(idx)
            for start in range(0, len(idx), args.batch):
                batch_ids = idx[start:start + args.batch]
                grad = zero_grad()
                wsum = sum(train_s[i]["w"] for i in batch_ids) or 1.0
                for i in batch_ids:
                    s = train_s[i]
                    _, cache = forward_sample(net, s)
                    backprop_sample(net, s, grad, cache, s["w"] / wsum)
                step += 1
                adam_step(net, grad, st, args.lr, args.l2, step)
            vmse, _ = eval_mse(net, val_s)
            print(f"[deepsets] epoch={ep} val_mse={vmse:.6f} best={min(best_mse, vmse):.6f}")
            if vmse < best_mse - 1e-5:
                best_mse = vmse
                best_net = clone_net(net)
                patience = 0
            else:
                patience += 1
                if patience >= 4:
                    break
        val_mse, pairs = eval_mse(best_net, val_s)

    corr = pearson(pairs)
    wsum_v = sum(s["w"] for s in val_s) or 1.0
    mean_y = sum(s["w"] * s["y"] for s in val_s) / wsum_v
    baseline = sum(s["w"] * (s["y"] - mean_y) ** 2 for s in val_s) / wsum_v
    flat = flatten_net(best_net)
    finite = all(math.isfinite(x) for arr in flat.values() for x in arr)
    battles_with_relics = len({s.get("bid") for s in (train_s + val_s) if s.get("relics")})
    w_relic_l2_norm = math.sqrt(sum(x * x for x in flat["w_relic"]))
    print(f"[deepsets] val_mse={val_mse:.6f} baseline={baseline:.6f} pearson_r={corr:.4f} finite={finite} battles_with_relics={battles_with_relics} w_relic_l2_norm={w_relic_l2_norm:.4f}")
    if not finite or val_mse >= baseline or corr <= 0.0:
        raise SystemExit("[deepsets] quality gate failed")

    # 5 golden samples (with marginal candidate delta_v)
    golden = []
    cand_demo = extract_card_features("CARD.INFLAME+0", card_ema)
    for s in val_s[:5]:
        vb, _ = forward_sample(best_net, s)
        s_plus = dict(s)
        s_plus["self"] = s["self"] + [cand_demo]
        vn, _ = forward_sample(best_net, s_plus)
        golden.append({
            "self": s["self"],
            "ally": s["ally"],
            "relics": s["relics"],
            "ctx": s["ctx"],
            "cand": cand_demo,
            "v_base": f32(vb),
            "v_new": f32(vn),
            "delta_v": f32(vn - vb),
        })

    payload = {
        "deepsets_version": VERSION,
        "schema": "aiteammate_deepsets_draft",
        "alpha": ALPHA,
        "scale": SCALE,
        "w_card": flat["w_card"],
        "b_card": flat["b_card"],
        "w_relic": flat["w_relic"],
        "b_relic": flat["b_relic"],
        "w_rho1": flat["w_rho1"],
        "b_rho1": flat["b_rho1"],
        "w_rho2": flat["w_rho2"],
        "b_rho2": flat["b_rho2"],
        "w_rho3": flat["w_rho3"],
        "b_rho3": flat["b_rho3"],
        "golden_samples": golden,
        "metrics": {
            "val_mse": round(val_mse, 8),
            "baseline_mse": round(baseline, 8),
            "pearson_r": round(corr, 6),
            "train_samples": len(train_s),
            "val_samples": len(val_s),
            "battles_with_relics": battles_with_relics,
            "w_relic_l2_norm": round(w_relic_l2_norm, 6),
        },
    }
    for path in (args.out, args.mirror):
        d = os.path.dirname(path)
        if d:
            os.makedirs(d, exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(payload, fh, separators=(",", ":"), allow_nan=False)
        print(f"[deepsets] exported {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
