#!/usr/bin/env python3
"""Offline Trace-to-RL Trainer for AiTeammate (Directive #5.114).

Stdlib-only script that scans BattleTraces and MacroTraces, updates the 16-dim
combat RL policy weights via Advantage-Weighted Regression, computes empirical EMAs
for card_ema, event_ema, route_ema, and rest_ema, and persists checkpoints to
dual_policy_latest.json and learned_values.json.
"""

import concurrent.futures
import gc
import glob
import json
import math
import os
import re
import subprocess
import sys
import time
from datetime import datetime


RL_CHECKPOINT_PATH = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\rl_worker\checkpoints\dual_policy_latest.json"
LEARNED_VALUES_PATH = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\learned_values.json"

EXCLUDED_BASIC_PREFIXES = ("STRIKE_", "DEFEND_", "ASCENDERS_BANE")


def clamp(v, lo, hi):
    return max(lo, min(hi, v))


_TRACE_TS_RE = re.compile(r"(?:battle|macro)-(\d{8})-(\d{6})")


def is_human_archive_path(file_path):
    """Return True when file_path lives inside HumanArchive or HumanMacroArchive."""
    if not file_path:
        return False
    parts = [p.lower() for p in os.path.normpath(str(file_path)).split(os.sep)]
    return ("humanarchive" in parts) or ("humanmacroarchive" in parts)


def compute_recency_weight(file_path, now_ts=None, is_human=False):
    """Unified recency decay weight (#5.225).

    - Human archive samples (is_human=True) keep 1.0 (no time decay).
    - AI samples:
        * age <= 3 days: 1.30
        * 3 < age <= 14 days: smooth linear decay 1.30 -> 0.80
        * age > 14 days: smooth exponential decay from 0.80 clamped at 0.50 floor
    """
    if is_human:
        return 1.0
    if now_ts is None:
        now_ts = time.time()
    file_ts = None
    base = os.path.basename(str(file_path or ""))
    m = _TRACE_TS_RE.search(base)
    if m:
        try:
            dt = datetime.strptime(m.group(1) + m.group(2), "%Y%m%d%H%M%S")
            file_ts = dt.timestamp()
        except Exception:
            file_ts = None
    if file_ts is None:
        try:
            file_ts = os.path.getmtime(file_path)
        except Exception:
            file_ts = now_ts
    age_days = max(0.0, (float(now_ts) - float(file_ts)) / 86400.0)
    if age_days <= 3.0:
        return 1.30
    if age_days <= 14.0:
        t = (age_days - 3.0) / 11.0
        return 1.30 - 0.50 * t
    w = 0.80 * (0.5 ** ((age_days - 14.0) / 14.0))
    return max(0.50, w)


def format_recency_stats(weights):
    if not weights:
        return "recency_w n=0"
    return (
        f"recency_w n={len(weights)} "
        f"min={min(weights):.3f} mean={sum(weights) / len(weights):.3f} max={max(weights):.3f}"
    )


def compute_party_size_norm(party_size) -> float:
    """Bit-identical to C# ComputePartySizeNorm: clamp((party_size - 2.0) / 2.0, 0.0, 1.0)."""
    try:
        ps = float(party_size)
    except Exception:
        ps = 2.0
    if ps <= 2.0:
        return 0.0
    if ps >= 4.0:
        return 1.0
    return (ps - 2.0) / 2.0


def _bucket_party_size(party_size) -> int:
    try:
        p = int(party_size)
    except Exception:
        return 2
    if p <= 2:
        return 2
    if p >= 4:
        return 4
    return 3


def compute_party_size_balance_weights(party_sizes, min_w: float = 0.5, max_w: float = 2.0) -> list:
    """Inverse-frequency party-size balance weights (#5.235):
    w_raw(p) = clamp(N_total / (K * N_p), min_w, max_w), then normalize to sample mean == 1.0.
    """
    buckets = [_bucket_party_size(p) for p in (party_sizes or ())]
    n_total = len(buckets)
    if n_total == 0:
        return []
    counts = {2: 0, 3: 0, 4: 0}
    for b in buckets:
        counts[b] += 1
    k = sum(1 for c in counts.values() if c > 0)
    if k == 0:
        return [1.0] * n_total
    raw_by_bucket = {}
    for p, c in counts.items():
        if c > 0:
            raw_by_bucket[p] = clamp(float(n_total) / (float(k) * float(c)), float(min_w), float(max_w))
    raw_ws = [raw_by_bucket[b] for b in buckets]
    mean_w = sum(raw_ws) / float(n_total)
    if mean_w <= 1e-12:
        return [1.0] * n_total
    return [w / mean_w for w in raw_ws]


def apply_party_balance_to_samples(samples, tag: str, weight_key: str = "w",
                                   min_w: float = 0.5, max_w: float = 2.0) -> dict:
    """Multiply sample weights by normalized party-size balance factors and print diagnostic line."""
    if not samples:
        print(f"[{tag}][party_balance] counts={{}} weights={{}}")
        return {}
    buckets = [_bucket_party_size(s.get("party_size", 2)) for s in samples]
    bal_ws = compute_party_size_balance_weights(buckets, min_w=min_w, max_w=max_w)
    counts = {}
    bucket_ws = {}
    for s, b, bw in zip(samples, buckets, bal_ws):
        s[weight_key] = float(s.get(weight_key, 1.0)) * bw
        counts[f"{b}P"] = counts.get(f"{b}P", 0) + 1
        bucket_ws[f"{b}P"] = round(bw, 4)
    print(f"[{tag}][party_balance] counts={counts} weights={bucket_ws}")
    return bucket_ws


# #5.185 ------------------------------------------------------------------
# Trace-health helpers. Kept pure (no file I/O) so the acceptance suite can
# exercise the exact code paths used by main().
LEGACY_POTION_REPAIR_RE = re.compile(r'("tgt":-?\d+)("party_size":)')


def repair_legacy_json_line(ln):
    """Parse one JSONL line; repair the legacy missing-comma use_potion form.

    Returns (obj_or_None, was_repaired). The repair is deliberately narrow so a
    genuinely corrupt line is still dropped rather than silently reinterpreted.
    """
    try:
        return json.loads(ln), False
    except Exception:
        fixed = LEGACY_POTION_REPAIR_RE.sub(r'\1,\2', ln)
        if fixed != ln:
            try:
                return json.loads(fixed), True
            except Exception:
                pass
    return None, False


def compute_incoming(enemies, ev_blk_needed, max_hp, block):
    """Read numeric intent fields when present; reconstruct for legacy traces."""
    incoming = 0.0
    has_numeric = False
    for e in (enemies or []):
        if not isinstance(e, dict):
            continue
        if "intent_total_dmg" in e:
            try:
                incoming += float(e.get("intent_total_dmg", 0) or 0)
                has_numeric = True
                continue
            except Exception:
                pass
        if "intent_dmg" in e:
            try:
                per_hit = float(e.get("intent_dmg", 0) or 0)
                hits = max(1.0, float(e.get("intent_hits", 1) or 1))
                incoming += per_hit * hits
                has_numeric = True
            except Exception:
                pass
    if not has_numeric and ev_blk_needed is not None:
        # Legacy traces predate numeric intents: ev_blk_needed was computed as
        # clamp((incoming - block) / (max_hp * 0.4), 0, 1) by the C# recorder.
        try:
            incoming = float(ev_blk_needed) * max(1.0, float(max_hp)) * 0.4 + max(0.0, float(block))
        except Exception:
            pass
    return max(0.0, incoming)


def symmetric_step_delta(centered_adv, feat, lr=0.010):
    """Zero-centred, symmetric AWR delta: negative advantages push weights down."""
    a = clamp(float(centered_adv), -1.5, 1.5)
    awr = clamp(math.exp(clamp(abs(a), 0.0, 1.2)), 0.5, 2.5)
    return [lr * awr * a * float(f) for f in feat]


def apply_battle_decay(weights, decay=0.985):
    """Gentle per-battle L2 decay toward zero (prevents monotonic +2.0 drift)."""
    return [w * decay for w in weights]


def action_entropy(counts):
    """Shannon entropy (bits) over the 3 action kinds; 0 when no actions."""
    vals = [float(counts.get(k, 0)) for k in ("play_card", "use_potion", "end_turn")]
    total = sum(vals)
    if total <= 0:
        return 0.0
    h = 0.0
    for v in vals:
        if v > 0:
            p = v / total
            h -= p * math.log2(p)
    return h


def normalize_card_key(raw):
    if not raw:
        return ""
    s = raw.strip()
    if s.startswith("CARD."):
        s = s[5:]
    plus = s.find("+")
    if plus >= 0:
        s = s[:plus]
    return s.upper()


def is_excluded_card(key):
    if not key:
        return True
    for p in EXCLUDED_BASIC_PREFIXES:
        if key.startswith(p):
            return True
    return False


# #5.182 ------------------------------------------------------------------
# Dynamic 1-4 player slot support + human-demonstration weighting.
MAX_PLAYER_SLOTS = 4
HUMAN_TRACE_WEIGHT = 2.0
AI_TRACE_WEIGHT = 1.0


def _is_slot_like(value):
    """True when a value looks like an explicit slot token (even if out of range)."""
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        return True
    if isinstance(value, str):
        s = value.strip().upper()
        return s.isdigit() or (s.startswith("P") and s[1:].isdigit()) or (s.endswith("P") and s[:-1].isdigit())
    return False


def _slot_from_token(value):
    """Strictly parse an explicit slot token; return None when it is not 1..MAX_PLAYER_SLOTS."""
    if value is None or isinstance(value, (bool, dict, list, tuple)):
        return None
    if isinstance(value, int):
        return value if 1 <= value <= MAX_PLAYER_SLOTS else None
    if isinstance(value, float):
        iv = int(value)
        return iv if float(iv) == value and 1 <= iv <= MAX_PLAYER_SLOTS else None
    s = str(value).strip().upper()
    if not s:
        return None
    if s.startswith("P") and s[1:].isdigit():       # P1..P4
        iv = int(s[1:])
    elif s.endswith("P") and s[:-1].isdigit():      # 1P..4P
        iv = int(s[:-1])
    elif s.isdigit():                               # bare 1..4
        iv = int(s)
    else:
        return None
    return iv if 1 <= iv <= MAX_PLAYER_SLOTS else None


def player_slot(actor):
    """Map 'P1'/'p2'/'P3'/'P4', a numeric token, or a player dict to 1..4.

    Unknown/None defaults to slot 1. P3 and P4 are never folded into slot 2.
    """
    if isinstance(actor, dict):
        for key in ("slot", "id", "actor", "player"):
            s = _slot_from_token(actor.get(key))
            if s is not None:
                return s
        return 1
    s = _slot_from_token(actor)
    return s if s is not None else 1


def _normalize_control(value):
    """Return 'human_local' / 'human_remote' / 'ai', or None when not recognised."""
    if value is None or isinstance(value, (bool, dict, list, tuple)):
        return None
    s = str(value).strip().lower().replace("-", "_").replace(" ", "_")
    if not s:
        return None
    if "remote" in s:
        return "human_remote"
    if "human" in s or s in ("local", "local_player", "player"):
        return "human_local"
    if s in ("ai", "bot", "cpu", "computer", "agent", "auto"):
        return "ai"
    return None


def actor_control(record):
    """Normalized control ('human_local'/'human_remote'/'ai') for a trace/action record.

    Reads `actor_control` on the record (or a nested `action`/`act` dict) first; when absent,
    resolves the record's `actor` against `players[]` in the same record and uses that player's
    control. Unknown defaults to 'ai'.
    """
    if not isinstance(record, dict):
        return "ai"
    for src in (record, record.get("action"), record.get("act")):
        if isinstance(src, dict):
            c = _normalize_control(src.get("actor_control"))
            if c is not None:
                return c
    actor = record.get("actor", record.get("player"))
    if actor is not None:
        info = parse_player_slots(record).get(player_slot(actor))
        if isinstance(info, dict):
            c = _normalize_control(info.get("control"))
            if c is not None:
                return c
    return "ai"


def human_demo_weight(record, victory=True):
    """2.5x for human_observer, 2.0x for winning human_local/human_remote, 1.0x for AI."""
    if victory and str(record.get("source", "")).lower() == "human_observer":
        return 2.5
    if victory and actor_control(record) in ("human_local", "human_remote"):
        return HUMAN_TRACE_WEIGHT
    return AI_TRACE_WEIGHT


def parse_player_slots(obj):
    """Return {slot: {'character', 'deck', 'hp', 'control'}} for slots 1..MAX_PLAYER_SLOTS.

    Entries without an explicit slot token are assigned in list order (1,2,3,4); explicit
    'slot'/'id'/'actor' tokens such as 'P3' take precedence. Entries outside 1..4 are ignored.
    """
    result = {}
    players = obj.get("players", []) if isinstance(obj, dict) else []
    if not isinstance(players, list):
        return result
    next_auto = 1
    for pl in players:
        if not isinstance(pl, dict):
            continue
        slot = None
        explicit_out_of_range = False
        for key in ("slot", "id", "actor", "player"):
            value = pl.get(key)
            if value is None or not _is_slot_like(value):
                continue
            slot = _slot_from_token(value)
            if slot is not None:
                break
            explicit_out_of_range = True
        if slot is None:
            if explicit_out_of_range:
                continue  # an explicit slot outside 1..4 is ignored, never auto-assigned
            while next_auto <= MAX_PLAYER_SLOTS and next_auto in result:
                next_auto += 1
            slot = next_auto
            next_auto += 1
        if slot < 1 or slot > MAX_PLAYER_SLOTS:
            continue
        ch = pl.get("character", pl.get("char", "UNKNOWN"))
        ch = str(ch or "UNKNOWN").replace("CHARACTER.", "").upper() or "UNKNOWN"
        deck = pl.get("deck", pl.get("deck_cards", []))
        if not isinstance(deck, list):
            deck = []
        try:
            hp = int(pl.get("hp", 0) or 0)
        except (TypeError, ValueError):
            hp = 0
        control = _normalize_control(pl.get("actor_control")) or "ai"
        result[slot] = {"character": ch, "deck": deck, "hp": hp, "control": control}
    return result


def hp_bucket(hp_ratio):
    if hp_ratio < 0.45:
        return "LOW"
    if hp_ratio <= 0.75:
        return "MID"
    return "HIGH"


# #5.139: event keys must identify the event. Before this directive P2 wrote the bare option
# index ("0"/"1"/"2") whenever the option had no resolvable title, so every event in the game
# collapsed into EVENT:0 / EVENT:1 / EVENT:2. Those buckets carry no meaning and are dropped.
def is_dirty_event_key(key):
    """True when the key carries no event identity (mirrors LearnedValueStore.IsDirtyEventKey)."""
    if not key:
        return True
    k = str(key).strip()
    if not k:
        return True
    ku = k.upper()
    if ku == "EVENT" or ku.startswith("EVENT:"):
        return True
    parts = [p.strip() for p in k.split(":")]
    if ku.startswith("EVTAG:"):
        # semantic key EVTAG:{TAG}[:{HP_BUCKET}]
        return len(parts) < 2 or any(not p for p in parts[1:])
    if ku.startswith("EV:"):
        # canonical EV:{EVENT_ID}:{OPT_IDX}[:{HP_BUCKET}]
        if len(parts) < 3:
            return True
        if any(not p for p in parts[1:]):
            return True
        return not parts[2].isdigit()
    # legacy "NAME:IDX"
    if len(parts) != 2:
        return True
    name, idx = parts[0], parts[1]
    if not name or name.isdigit() or not idx.isdigit():
        return True
    return False


_EV_SEM_TOKENS = [
    ("CURSE", ("CURSE", "CURSED", "诅咒")),
    ("FIGHT", ("FIGHT", "BATTLE", "COMBAT", "ATTACK", "战斗", "作战")),
    ("REMOVE", ("REMOVE", "PURGE", "DELETE", "移除", "删除")),
    ("UPGRADE", ("UPGRADE", "SMITH", "REFINE", "升级", "锻造")),
    ("TRANSFORM", ("TRANSFORM", "CONVERT", "转化", "变换")),
    ("RELIC", ("RELIC", "ARTIFACT", "遗物")),
    ("HEAL", ("HEAL", "REST", "RECOVER", "MEND", "CURE", "治疗", "恢复", "痊愈")),
    ("GOLD", ("GOLD", "COIN", "TREASURE", "金币", "钱")),
    ("MAXHP", ("MAX_HP", "MAXHP", "MAX HEALTH", "最大生命")),
    ("LEAVE", ("EXIT", "LEAVE", "ABSTAIN", "DEPART", "WALK_AWAY", "RETREAT", "FLEE", "REFUSE", "DECLINE", "离开", "退出", "离去")),
]


def classify_event_semantic(text):
    """Token fallback so legacy traces (no ev_sem field) still feed EVTAG:{TAG}:{BUCKET}."""
    up = str(text or "").upper()
    if not up:
        return ""
    for tag, toks in _EV_SEM_TOKENS:
        for t in toks:
            if t in up:
                return tag
    return ""


def parse_event_choice(chosen, rec):
    """Returns (event_id, option_idx, semantic_tag) for a #5.139 "EV:ID:IDX" key, else None."""
    if not chosen:
        return None
    c = str(chosen).strip()
    if is_dirty_event_key(c):
        return None
    sem = str(rec.get("ev_sem", "")).strip().upper() if rec else ""
    if c.upper().startswith("EV:"):
        parts = c.split(":")
        if len(parts) >= 3:
            eid = parts[1].strip()
            oidx = parts[2].strip()
            if eid and oidx:
                return eid, oidx, sem
        return None
    if ":" in c:
        a, b = c.split(":", 1)
        a = a.strip()
        b = b.strip()
        if a and b and not a.isdigit():
            return a, b, sem
    return None


# #5.136: nodes whose value is "recover / convert resources", not "fight something".
UTILITY_NODE_TYPES = ("RestSite", "Shop", "Treasure", "Ancient")


def act_phase(act_floor):
    """EARLY = first 5 floors of an act, MID = 6..11, LATE = 12+."""
    if act_floor is None or act_floor <= 0:
        return "MID"
    if act_floor <= 5:
        return "EARLY"
    if act_floor <= 11:
        return "MID"
    return "LATE"


def record_act_floor(rec, records, idx, cur_act):
    """Prefer the act_floor the C# side writes into route_ctx; fall back to counting the
    map_route decisions already taken in this act (works for legacy trace files)."""
    raw = rec.get("act_floor")
    try:
        if raw is not None:
            v = int(raw)
            if v > 0:
                return v
    except (TypeError, ValueError):
        pass
    count = 0
    act_i = int(cur_act or 0)
    for j in range(idx, -1, -1):
        try:
            if int(records[j].get("act", 0) or 0) != act_i:
                break
        except (TypeError, ValueError):
            break
        if str(records[j].get("decision_kind", "")) == "map_route":
            count += 1
    return max(1, count)


def record_ready_tag(rec, ratio):
    """READY/RAW readiness tag; prefers rec['ready'] written by MacroTraceRecorder."""
    raw = rec.get("ready")
    if raw is not None:
        if isinstance(raw, bool):
            return "READY" if raw else "RAW"
        s = str(raw).strip().lower()
        if s in ("true", "1", "yes"):
            return "READY"
        if s in ("false", "0", "no"):
            return "RAW"
    try:
        gold = float(rec.get("gold", 0) or 0)
    except (TypeError, ValueError):
        gold = 0.0
    try:
        floor = int(rec.get("floor", 0) or 0)
    except (TypeError, ValueError):
        floor = 0
    return "READY" if (ratio >= 0.55 and floor >= 5 and gold >= 120) else "RAW"


def record_team_hp(records, idx, p2_max, fallback):
    if idx < 0 or idx >= len(records):
        return fallback
    rec = records[idx]
    try:
        p1 = float(rec.get("p1_hp", 0) or 0)
        p2 = float(rec.get("p2_hp", 0) or 0)
    except (TypeError, ValueError):
        return fallback
    team = p1 + (p2 if p2_max > 0 else 0.0)
    return team if (p1 > 0 or p2 > 0) else fallback


def record_is_death(records, idx):
    if idx < 0 or idx >= len(records):
        return False
    rec = records[idx]
    return (str(rec.get("decision_kind", "")) == "run_end"
            and str(rec.get("chosen", "")).strip().lower() == "lose")


def record_gold(rec):
    try:
        return float(rec.get("gold", 0) or 0)
    except (TypeError, ValueError):
        return 0.0


def compute_route_reward(chosen, ratio, team_hp_now, next1_hp, died_next, cur_floor, max_floor, gold):
    """#5.136 node-type aware attribution.

    - Recovery / utility nodes (RestSite / Shop / Treasure / Ancient) are judged on the IMMEDIATE
      next step only: a RestSite must never absorb HP lost two or three rooms later.
    - Combat nodes (Monster / Elite) are judged on the immediate fight loss, death and floor gain.
    Returns (reward, hp_delta_for_ema).
    """
    heal_gain = max(0.0, next1_hp - team_hp_now)
    immediate_loss = max(0.0, team_hp_now - next1_hp)

    if chosen in UTILITY_NODE_TYPES:
        if died_next:
            reward = -0.85
        else:
            reward = 0.24 + min(0.45, heal_gain / 40.0) - min(0.50, immediate_loss / 45.0)
            if chosen == "Shop":
                reward += 0.06 if gold >= 160 else -0.04
            reward = clamp(reward, -0.9, 0.9)
        if ratio < 0.45 and chosen == "RestSite" and not died_next:
            # Low-HP RestSite is correct play: never turn it into a large negative prior.
            reward = max(reward, 0.20 if heal_gain > 0 else -0.05)
        return reward, int(immediate_loss)

    progress = max(0, max_floor - cur_floor)
    reward = 0.30 + min(0.35, progress / 20.0) - min(0.55, immediate_loss / 32.0)
    if died_next:
        # #5.136: walking into an elite and losing the run is the worst macro decision available;
        # keep it clearly negative even after the progress bonus.
        reward -= 1.00 if chosen == "Elite" else 0.55
    if chosen == "Elite" and ratio < 0.45:
        reward -= 0.15
    return clamp(reward, -0.9, 0.9), int(immediate_loss)


def classify_fool_sub_archetype(card_key, fool_tags=None):
    u = str(card_key or "").upper()
    tags_set = set(str(t) for t in (fool_tags or []))
    destroys_arrow = ("DestroysArrow" in tags_set) or any(k in u for k in ("ANNIHILAT", "DESTROY_ARROW", "OBLIVION", "NIRVANA"))
    if not destroys_arrow and (
        bool(tags_set & {"ArcheryShot", "ImpalePayoff", "LoosenArrow", "ExtraArrow", "GrantsAim"})
        or any(k in u for k in ("SHOT", "ARROW", "IMPALE", "AIM", "BOW_SMACK", "UNLEASH", "QUIVER", "LOOSEN", "SNIPE", "VOLLEY"))
    ):
        return "ARCHERY_IMPALE"
    if (
        bool(tags_set & {"Note:Wah", "Note:Chirp", "Note:Squeak", "ConsumesNotes"})
        or any(k in u for k in ("WAH", "CHIRP", "SQUEAK", "RESONANCE", "MELODY", "CHORD", "RHYTHM"))
    ):
        return "NOTE_MUSIC"
    if (
        bool(tags_set & {"CreatesSorrow", "ConvertsSorrowToJoy", "IsSorrow", "IsJoy", "PayoffSorrowJoy"})
        or any(k in u for k in ("SORROW", "JOY", "MOURNING", "GRIEF", "WREST", "CHO_BARBS"))
    ):
        return "SORROW_JOY"
    if (
        bool(tags_set & {"GrantsStretch", "RestoresStretch"})
        or any(k in u for k in ("STRETCH", "BRACE", "KI_REST", "BODYGUARD"))
    ):
        return "STRETCH_BLOCK"
    return None


def silent_sub_archetypes(card_key):
    """#5.147 Silent bucket MEMBERSHIP (a card may bridge buckets).

    Mirrors the C# `DeckSynergyEvaluator.MatchSilentSubBuckets`, which sets one flag per bucket so
    bridging cards such as HIDDEN_DAGGERS (discard + Shivs), STORM_OF_STEEL (discard + Shivs) and
    ENVENOM (poison engine + Shiv payoff) count towards BOTH buckets.
    """
    u = str(card_key or "").strip().upper()
    if not u:
        return set()
    # Mirror the C# `SilentCardClassifier.NormalizeCardIdToken`: drop a `CARD.`/`POWER.` category
    # prefix and any `+` upgrade suffix so `card.REFLEX+` and `REFLEX` classify identically.
    if "." in u:
        u = u.rsplit(".", 1)[-1]
    if "+" in u:
        u = u.split("+", 1)[0]
    if not u:
        return set()

    sly_cards = {
        "ABRASIVE", "FLICK_FLACK", "MEMENTO_MORI", "REFLEX",
        "RICOCHET", "SNEAKY", "TACTICIAN", "UNTOUCHABLE",
    }
    discard_engines = {
        "PREPARED", "ACROBATICS", "DAGGER_THROW", "SURVIVOR", "CALCULATED_GAMBLE",
        "STORM_OF_STEEL", "TOOLS_OF_THE_TRADE", "WELL_LAID_PLANS", "HIDDEN_DAGGERS",
        "CONCENTRATE",
    }
    poison_apply = {
        "DEADLY_POISON", "POISONED_STAB", "BOUNCING_FLASK", "BUBBLE_BUBBLE",
        "OUTBREAK", "HAZE", "SNAKEBITE",
    }
    poison_engine = {
        "NOXIOUS_FUMES", "ENVENOM", "ACCELERANT", "CORROSIVE_WAVE", "CONCOCT",
    }
    shiv_gen = {
        "BLADE_DANCE", "CLOAK_AND_DAGGER", "HIDDEN_DAGGERS", "LEADING_STRIKE",
        "INFINITE_BLADES", "STORM_OF_STEEL", "UP_MY_SLEEVE", "BLADE_OF_INK",
        "BLADE_SYMPHONY", "FAN_OF_KNIVES",
    }
    shiv_payoff = {
        "ACCURACY", "AFTERIMAGE", "PHANTOM_BLADES", "FINISHER", "KNIFE_TRAP",
        "FLECHETTES", "ENVENOM", "SHIV", "DAGGER_SPRAY", "ECHOING_SLASH",
        "RICOCHET", "FLICK_FLACK",
    }

    buckets = set()
    if u in sly_cards or u in discard_engines:
        buckets.add("SLY_DISCARD")
    if u in poison_apply or u in poison_engine:
        buckets.add("POISON")
    if u in shiv_gen or u in shiv_payoff:
        buckets.add("SHIV")
    if buckets:
        return buckets

    # Tolerant fallbacks for ids we have not catalogued (future cards / renamed pools).
    if "DISCARD" in u or "SLY" in u:
        return {"SLY_DISCARD"}
    if "POISON" in u or "NOXIOUS" in u or "VENOM" in u or "TOXIN" in u:
        return {"POISON"}
    if "SHIV" in u or "BLADE" in u or "KNIFE" in u:
        return {"SHIV"}
    return set()


def classify_silent_sub_archetype(card_key):
    """Primary Silence sub-archetype for one card, or None.

    The eight Sly cards in this build are verified from sts2.dll (`CardKeyword.Sly = 6`):
    ABRASIVE, FLICK_FLACK, MEMENTO_MORI, REFLEX, RICOCHET, SNEAKY, TACTICIAN, UNTOUCHABLE.
    Note this is StS **2**: there is no Catalyst and no CorpseExplosion.

    Precedence when a card bridges buckets is SLY_DISCARD > POISON > SHIV; use
    `silent_sub_archetypes()` when full membership is needed (that is what deck counting uses, and it
    matches the C# classifier).
    """
    buckets = silent_sub_archetypes(card_key)
    for name in ("SLY_DISCARD", "POISON", "SHIV"):
        if name in buckets:
            return name
    return None


def classify_ironclad_sub_archetype(card_key):
    u = str(card_key or "").upper()
    if any(k in u for k in (
        "CORRUPTION", "FEEL_NO_PAIN", "DARK_EMBRACE", "DRUM_OF_BATTLE",
        "BURNING_PACT", "SECOND_WIND", "TRUE_GRIT", "FIEND_FIRE",
        "FORGOTTEN_RITUAL", "ASHEN_STRIKE", "EVIL_EYE", "PACTS_END",
        "STOKE", "HAVOC", "EXHUME", "SENTINEL", "SEVER_SOUL",
    )):
        return "EXHAUST"
    if any(k in u for k in (
        "INFLAME", "DEMON_FORM", "SPOT_WEAKNESS", "FLEX", "LIMIT_BREAK",
        "FIGHT_ME", "CONFLAGRATION", "SWORD_BOOMERANG", "TWIN_STRIKE",
        "WHIRLWIND", "HEAVY_BLADE", "PUMMEL", "SPITE", "THRASH",
    )):
        return "STRENGTH"
    if any(k in u for k in (
        "BODY_SLAM", "BARRICADE", "JUGGERNAUT", "ENTRENCH", "IMPERVIOUS",
        "FLAME_BARRIER", "SHRUG_IT_OFF", "STONE_ARMOR", "UNMOVABLE",
        "COLOSSUS", "TANK", "ARMAMENTS",
    )):
        return "BLOCK_BODYSLAM"
    if any(k in u for k in (
        "RUPTURE", "INFERNO", "CRIMSON_MANTLE", "BLOODLETTING", "OFFERING",
        "HEMOKINESIS", "BREAKTHROUGH", "CINDER", "BLOOD_WALL", "BRAND",
        "TEAR_ASUNDER", "BASH", "UPPERCUT", "THUNDERCLAP", "BREAK",
        "MOLTEN_FIST", "TREMBLE", "CRUELTY", "DOMINATE", "VICIOUS",
        "DISMANTLE", "BULLY", "TAUNT", "SHOCKWAVE",
    )):
        return "SELF_DMG_VULN"
    return None


def dominant_tag_from_deck(deck_cards, char_id=None, fool_tags_list=None):
    ch = str(char_id or "").upper()
    if ch == "FOOL":
        f_counts = {
            "ARCHERY_IMPALE": 0,
            "NOTE_MUSIC": 0,
            "SORROW_JOY": 0,
            "STRETCH_BLOCK": 0,
        }
        for u in deck_cards:
            sub = classify_fool_sub_archetype(u)
            if sub in f_counts:
                f_counts[sub] += 1
        for ft in (fool_tags_list or []):
            sub = classify_fool_sub_archetype("", [ft])
            if sub in f_counts:
                f_counts[sub] += 1
        best_tag, best_cnt, tied = "BALANCED", 1, False
        for tag, cnt in f_counts.items():
            if cnt > best_cnt:
                best_tag, best_cnt, tied = tag, cnt, False
            elif cnt == best_cnt and best_tag != "BALANCED":
                tied = True
        return "BALANCED" if tied else best_tag

    if "IRONCLAD" in ch:
        ic_counts = {
            "EXHAUST": 0,
            "STRENGTH": 0,
            "BLOCK_BODYSLAM": 0,
            "SELF_DMG_VULN": 0,
        }
        for u in deck_cards:
            sub = classify_ironclad_sub_archetype(u)
            if sub in ic_counts:
                ic_counts[sub] += 1
        best_tag, best_cnt, tied = "BALANCED", 1, False
        for tag, cnt in ic_counts.items():
            if cnt > best_cnt:
                best_tag, best_cnt, tied = tag, cnt, False
            elif cnt == best_cnt and best_tag != "BALANCED":
                tied = True
        return "BALANCED" if tied else best_tag

    # #5.147 Silent: SLY_DISCARD / POISON / SHIV with the same >=2-and-strictly-leading lock.
    if "SILENT" in ch:
        si_counts = {
            "SLY_DISCARD": 0,
            "POISON": 0,
            "SHIV": 0,
        }
        for u in deck_cards:
            for sub in silent_sub_archetypes(u):
                if sub in si_counts:
                    si_counts[sub] += 1
        best_tag, best_cnt, tied = "BALANCED", 1, False
        for tag, cnt in si_counts.items():
            if cnt > best_cnt:
                best_tag, best_cnt, tied = tag, cnt, False
            elif cnt == best_cnt and best_tag != "BALANCED":
                tied = True
        if best_cnt < 2:
            return "BALANCED"
        return "BALANCED" if tied else best_tag

    counts = {
        "POISON": 0,
        "SHIV": 0,
        "DISCARD": 0,
        "ORB": 0,
        "STRENGTH": 0,
        "OSTY": 0,
        "STAR": 0,
    }
    for u in deck_cards:
        if "POISON" in u or "NOXIOUS" in u or "CATALYST" in u:
            counts["POISON"] += 1
        if "SHIV" in u or "BLADE_DANCE" in u or "ACCURACY" in u:
            counts["SHIV"] += 1
        if "DISCARD" in u or "ACROBATICS" in u or "TACTICIAN" in u:
            counts["DISCARD"] += 1
        if "ORB" in u or "FROST" in u or "LIGHTNING" in u or "FOCUS" in u or "DUALCAST" in u or "ZAP" in u:
            counts["ORB"] += 1
        if "STRENGTH" in u or "INFLAME" in u or "HEAVY_BLADE" in u:
            counts["STRENGTH"] += 1
        if "OSTY" in u or "DOOM" in u or "SOUL" in u:
            counts["OSTY"] += 1
        if "STAR" in u or "FORGE" in u or "SOLAR" in u:
            counts["STAR"] += 1
    best_tag, best_cnt = "BALANCED", 1
    for tag, cnt in counts.items():
        if cnt > best_cnt:
            best_tag, best_cnt = tag, cnt
    return best_tag


def update_archetype_ema(table, key, reward, victory, hp_loss, alpha=0.15):
    if not key:
        return
    entry = table.get(key)
    if entry is None:
        entry = {"count": 0, "wins": 0, "win_rate": 0.0, "win_ema": 0.0, "hp_delta_ema": 0.0, "bonus_score": 0.0}
        table[key] = entry
    new_count = int(entry.get("count", 0)) + 1
    new_wins = int(entry.get("wins", 0)) + (1 if victory else 0)
    entry["count"] = new_count
    entry["wins"] = new_wins
    entry["win_rate"] = round(new_wins / max(1, new_count), 4)
    entry["win_ema"] = (1.0 - alpha) * float(entry.get("win_ema", 0.0)) + alpha * reward
    entry["hp_delta_ema"] = (1.0 - alpha) * float(entry.get("hp_delta_ema", 0.0)) + alpha * hp_loss
    entry["bonus_score"] = clamp(8.0 * entry["win_ema"], -12.0, 12.0)


def extract_fool_features_12(card_str, fool_ctx, turn_state):
    cu = str(card_str or "").upper()
    if isinstance(fool_ctx, dict):
        arrows_ready = float(fool_ctx.get("arrows_ready", 1))
        aim = float(fool_ctx.get("aim", 0))
        stretch = float(fool_ctx.get("stretch", 0))
        tgt_impaled = 1.0 if fool_ctx.get("tgt_impaled", False) else 0.0
        notes_total = float(fool_ctx.get("notes_total", int(fool_ctx.get("wah", 0)) + int(fool_ctx.get("chirp", 0)) + int(fool_ctx.get("squeak", 0))))
        sorrow_hand = float(fool_ctx.get("sorrow_hand", 0))
        joy_hand = float(fool_ctx.get("joy_hand", 0))
        tags = set(str(t) for t in (fool_ctx.get("tags", []) or []))
    else:
        fs = turn_state.get("fool_state", {}) if isinstance(turn_state, dict) else {}
        if not isinstance(fs, dict):
            fs = {}
        arrows_ready = float(fs.get("arrows_ready", 1))
        aim = float(fs.get("aim", 0))
        stretch = float(fs.get("stretch", 0))
        tgt_impaled = 1.0 if int(fs.get("impaled_enemies", 0)) > 0 else 0.0
        notes_list = fs.get("notes", [])
        notes_total = float(len(notes_list) if isinstance(notes_list, list) else 0)
        sorrow_hand = float(fs.get("sorrow_hand", 0))
        joy_hand = float(fs.get("joy_hand", 0))
        tags = set()

    is_archery_loosen = 1.0 if (
        bool(tags & {"ArcheryShot", "LoosenArrow", "ExtraArrow", "GrantsAim"})
        or any(k in cu for k in ("SHOT", "LOOSEN", "QUIVER", "EXTRA_ARROW", "AIM", "SNIPE", "VOLLEY"))
    ) else 0.0
    is_impale_payoff = 1.0 if (
        "ImpalePayoff" in tags or any(k in cu for k in ("BOW_SMACK", "SMACK", "UNLEASH"))
    ) else 0.0
    is_note_card = 1.0 if (
        bool(tags & {"Note:Wah", "Note:Chirp", "Note:Squeak", "ConsumesNotes"})
        or any(k in cu for k in ("WAH", "CHIRP", "SQUEAK", "RESONANCE", "MELODY", "CHORD"))
    ) else 0.0
    is_sorrow_joy = 1.0 if (
        bool(tags & {"CreatesSorrow", "ConvertsSorrowToJoy", "IsSorrow", "IsJoy", "PayoffSorrowJoy"})
        or any(k in cu for k in ("SORROW", "JOY", "MOURNING", "GRIEF", "WREST", "CHO_BARBS"))
    ) else 0.0

    return [
        1.0,
        clamp(arrows_ready / 3.0, 0.0, 1.0),
        clamp(aim / 10.0, 0.0, 1.0),
        clamp(stretch / 10.0, 0.0, 1.0),
        tgt_impaled,
        clamp(notes_total / 6.0, 0.0, 1.0),
        clamp(sorrow_hand / 4.0, 0.0, 1.0),
        clamp(joy_hand / 4.0, 0.0, 1.0),
        is_archery_loosen,
        is_impale_payoff,
        is_note_card,
        is_sorrow_joy,
    ]


def update_ema(table, key, reward, hp_loss, alpha, bonus_scale, max_abs_bonus, min_bonus=None):
    if not key:
        return
    entry = table.get(key)
    if entry is None:
        entry = {"count": 0, "win_ema": 0.0, "hp_delta_ema": 0.0, "bonus_score": 0.0}
        table[key] = entry
    entry["count"] = int(entry.get("count", 0)) + 1
    entry["win_ema"] = (1.0 - alpha) * float(entry.get("win_ema", 0.0)) + alpha * reward
    entry["hp_delta_ema"] = (1.0 - alpha) * float(entry.get("hp_delta_ema", 0.0)) + alpha * hp_loss
    low_b = min_bonus if min_bonus is not None else -max_abs_bonus
    entry["bonus_score"] = clamp(bonus_scale * entry["win_ema"], low_b, max_abs_bonus)


def load_existing_weights():
    default_w = [
        0.05, 0.35, 0.0, 0.0, 0.10, 0.10, -0.15, 0.10,
        0.05, -0.10, 0.15, 0.10, 0.25, 0.05, 0.0, 0.20,
        0.05, 0.0, 0.25, 0.20, 0.15, 0.15,
    ]
    if os.path.exists(RL_CHECKPOINT_PATH):
        try:
            with open(RL_CHECKPOINT_PATH, "r", encoding="utf-8-sig") as f:
                data = json.load(f)
            w = data.get("weights")
            if isinstance(w, list) and len(w) >= 16:
                parsed = [float(x) for x in w[:22]]
                while len(parsed) < 22:
                    parsed.append(0.0)
                return parsed
        except Exception:
            pass
    # Sensible default prior matching 22-dim coop feature vector
    return default_w


def load_existing_fool_weights():
    if os.path.exists(RL_CHECKPOINT_PATH):
        try:
            with open(RL_CHECKPOINT_PATH, "r", encoding="utf-8-sig") as f:
                data = json.load(f)
            fw = data.get("fool_weights")
            if isinstance(fw, list) and len(fw) >= 12:
                return [float(x) for x in fw[:12]]
        except Exception:
            pass
    return [0.0] * 12


def load_existing_learned_values():
    if os.path.exists(LEARNED_VALUES_PATH):
        try:
            with open(LEARNED_VALUES_PATH, "r", encoding="utf-8-sig") as f:
                data = json.load(f)
            if isinstance(data, dict):
                return data
        except Exception:
            pass
    return {}


def normalize_potion_key(pid: str) -> str:
    if not pid:
        return ""
    s = pid.strip()
    if s.upper().startswith("POTION."):
        s = s[7:]
    return s.upper()


def normalize_power_key(pid: str) -> str:
    if not pid:
        return ""
    s = pid.strip()
    if s.upper().startswith("POWER."):
        s = s[6:]
    return s.upper()


def _extract_battle_dedup_key(path):
    try:
        with open(path, "r", encoding="utf-8-sig", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    obj = json.loads(line)
                    if isinstance(obj, dict) and obj.get("ev") == "battle_start" and obj.get("battle_id"):
                        return "id:" + str(obj.get("battle_id"))
                except Exception:
                    pass
                break
    except Exception:
        pass
    return "file:" + os.path.basename(path)


def collect_dedup_battle_files(battle_dir):
    archive_dir = os.path.join(battle_dir, "HumanArchive")
    seen = {}
    ordered = []
    # Scan HumanArchive first so human-archived copies always take precedence on duplicate battle_id
    for p in sorted(glob.glob(os.path.join(archive_dir, "battle-*.jsonl"))) + sorted(glob.glob(os.path.join(battle_dir, "battle-*.jsonl"))):
        key = _extract_battle_dedup_key(p)
        if key in seen:
            continue
        seen[key] = p
        ordered.append(p)
    return ordered


def collect_dedup_macro_files(macro_dir):
    archive_dir = os.path.join(macro_dir, "HumanMacroArchive")
    seen = set()
    ordered = []
    # Scan HumanMacroArchive first so archived human sessions always take precedence
    for p in sorted(glob.glob(os.path.join(archive_dir, "macro-*.jsonl"))) + sorted(glob.glob(os.path.join(macro_dir, "macro-*.jsonl"))):
        base = os.path.basename(p)
        if base in seen:
            continue
        seen.add(base)
        ordered.append(p)
    return ordered


def main():
    appdata = os.environ.get("APPDATA", "")
    battle_dir = os.path.join(appdata, "SlayTheSpire2", "logs", "BattleTraces")
    macro_dir = os.path.join(appdata, "SlayTheSpire2", "logs", "MacroTraces")

    battle_files = collect_dedup_battle_files(battle_dir)
    macro_files = collect_dedup_macro_files(macro_dir)

    weights = load_existing_weights()
    fool_weights = load_existing_fool_weights()
    existing = load_existing_learned_values()

    card_ema = dict(existing.get("card_ema", {}))
    event_ema = dict(existing.get("event_ema", {}))
    # #5.139: drop legacy pollution (EVENT:0/1/2, bare numeric keys) before re-training.
    _dirty_event_keys = [k for k in event_ema.keys() if is_dirty_event_key(k)]
    for _k in _dirty_event_keys:
        event_ema.pop(_k, None)
    route_ema = dict(existing.get("route_ema", {}))
    rest_ema = dict(existing.get("rest_ema", {}))
    synergy_ema = dict(existing.get("synergy_ema", {}))
    potion_ema = dict(existing.get("potion_ema", {}))
    relic_ema = dict(existing.get("relic_ema", {}))
    upgrade_ema = dict(existing.get("upgrade_ema", {}))
    remove_ema = dict(existing.get("remove_ema", {}))
    card_target_power_ema = dict(existing.get("card_target_power_ema", {}))
    combat_pick_ema = dict(existing.get("combat_pick_ema", {}))
    archetype_ema = dict(existing.get("archetype_ema", {}))

    battles_parsed = 0
    wins = 0
    total_card_plays = 0
    total_potion_uses = 0
    total_end_turns = 0
    total_macro_records = 0
    malformed_lines_repaired = 0
    feature_nonzero_counts = [0] * 22
    action_counts = {"play_card": 0, "use_potion": 0, "end_turn": 0}

    lr = 0.02
    baseline = 0.25
    now_ts = time.time()
    recency_weights = []

    for bf in battle_files:
        recency_w = compute_recency_weight(bf, now_ts=now_ts, is_human=is_human_archive_path(bf))
        recency_weights.append(recency_w)
        try:
            with open(bf, "r", encoding="utf-8-sig", errors="replace") as f:
                lines = f.read().splitlines()
        except Exception:
            continue

        start_hp = 0
        end_hp = 0
        result = None
        # #5.182: per-slot state for all 1..4 players. Slots 1/2 are aliased below so every
        # legacy P1/P2 consumer keeps working; P3/P4 never leak into the P2 buckets.
        deck_cards_by_slot = {s: set() for s in range(1, MAX_PLAYER_SLOTS + 1)}
        deck_counts_by_slot = {s: {} for s in range(1, MAX_PLAYER_SLOTS + 1)}
        char_by_slot = {s: "UNKNOWN" for s in range(1, MAX_PLAYER_SLOTS + 1)}
        control_by_slot = {s: "ai" for s in range(1, MAX_PLAYER_SLOTS + 1)}
        fool_tags_by_slot = {s: [] for s in range(1, MAX_PLAYER_SLOTS + 1)}
        turn_states = {}  # turn -> dict
        play_events = []
        potion_events = []
        card_power_plays = []
        combat_select_events = []
        battle_players_ctx = []
        event_human_control = False

        p1_deck_cards = deck_cards_by_slot[1]
        p2_deck_cards = deck_cards_by_slot[2]
        p1_deck_counts = deck_counts_by_slot[1]
        p2_deck_counts = deck_counts_by_slot[2]
        p1_char = char_by_slot[1]
        p2_char = char_by_slot[2]
        p1_fool_tags = fool_tags_by_slot[1]
        p2_fool_tags = fool_tags_by_slot[2]

        for ln in lines:
            ln = ln.strip()
            if not ln:
                continue
            obj, repaired = repair_legacy_json_line(ln)
            if obj is None:
                continue
            if repaired:
                malformed_lines_repaired += 1

            ev = obj.get("ev")
            if ev == "battle_start":
                battle_players_ctx = obj.get("players", [])
                if not isinstance(battle_players_ctx, list):
                    battle_players_ctx = []
                slots = parse_player_slots(obj)
                for slot, info in slots.items():
                    char_by_slot[slot] = info["character"]
                    control_by_slot[slot] = info["control"]
                    start_hp += info["hp"]
                    target_deck = deck_cards_by_slot[slot]
                    target_counts = deck_counts_by_slot[slot]
                    for cid in info["deck"]:
                        nk = normalize_card_key(cid)
                        if not is_excluded_card(nk):
                            target_deck.add(nk)
                            target_counts[nk] = target_counts.get(nk, 0) + 1
                # A battle-level actor_control applies to every slot without its own control.
                rec_ctrl = actor_control(obj)
                if rec_ctrl != "ai":
                    for slot in slots:
                        if control_by_slot[slot] == "ai":
                            control_by_slot[slot] = rec_ctrl
                # Refresh the legacy P1/P2 scalar aliases after parse_player_slots populated
                # the per-slot dictionaries (strings are immutable copies, unlike the sets).
                p1_char = char_by_slot[1]
                p2_char = char_by_slot[2]
            elif ev == "turn_start":
                t = int(obj.get("turn", 0))
                turn_states[t] = obj
            elif ev == "decision":
                t = int(obj.get("turn", 0))
                for act in obj.get("actions", []):
                    act_actor = "P%d" % player_slot(act.get("actor", "P2"))
                    if act.get("kind") == "play_card":
                        play_events.append((t, act_actor, act.get("card", ""), int(act.get("tgt", -1)), 1, 0, False, 0, 0.0, 0.0, "", False, False, None, 0, None))
                    elif act.get("kind") == "use_potion":
                        potion_events.append((t, act_actor, act.get("potion", act.get("card", "")), int(act.get("tgt", -1))))
                    if actor_control(act) in ("human_local", "human_remote"):
                        event_human_control = True
            elif ev == "use_potion":
                t = int(obj.get("turn", 0))
                actor = "P%d" % player_slot(obj.get("actor", "P1"))
                potion_events.append((t, actor, obj.get("potion", ""), int(obj.get("tgt", -1))))
                if actor_control(obj) in ("human_local", "human_remote"):
                    event_human_control = True
            elif ev == "in_combat_card_select":
                t = int(obj.get("turn", 0))
                purpose = str(obj.get("purpose", "add_to_hand")).strip().lower() or "add_to_hand"
                rem_en = int(obj.get("rem_energy", 0))
                chosen_card = str(obj.get("chosen", ""))
                cands = obj.get("candidates", [])
                if chosen_card:
                    combat_select_events.append((t, purpose, rem_en, chosen_card, cands if isinstance(cands, list) else []))
            elif ev == "play_card":
                t = int(obj.get("turn", 0))
                actor = "P%d" % player_slot(obj.get("actor", "P1"))
                card_str = obj.get("card", "")
                tgt_i = int(obj.get("tgt", obj.get("target", -1)))
                c_cost = int(obj.get("cost", 1))
                c_dmg = int(obj.get("total_dmg", obj.get("tgt_dmg", 0)))
                c_kill = bool(obj.get("tgt_killed", False))
                c_en_delta = int(obj.get("en_delta", 0))
                post_src_blk = int(obj.get("post", {}).get("src", {}).get("blk", 0)) if isinstance(obj.get("post"), dict) else 0
                c_eff_dmg = float(obj.get("eff_dmg", c_dmg))
                c_eff_blk = float(obj.get("eff_blk", 0.0))
                c_type = str(obj.get("card_type", ""))
                c_is_debuff = bool(obj.get("is_debuff", False))
                c_threat_scaling = bool(obj.get("enemy_threat_scaling", False))
                c_blk_needed = obj.get("blocked_needed_ratio", None)
                c_fool_ctx = obj.get("fool_ctx", None)
                if isinstance(c_fool_ctx, dict):
                    fc_tags = c_fool_ctx.get("tags", [])
                    if isinstance(fc_tags, list) and fc_tags:
                        fool_tags_by_slot[player_slot(actor)].extend(str(ft) for ft in fc_tags)
                if actor_control(obj) in ("human_local", "human_remote"):
                    event_human_control = True
                play_events.append((
                    t, actor, card_str, tgt_i, c_cost, c_dmg, c_kill, c_en_delta,
                    c_eff_dmg, c_eff_blk, c_type, c_is_debuff, c_threat_scaling, c_blk_needed, post_src_blk, c_fool_ctx
                ))
                pre_powers = obj.get("pre_tgt_powers", [])
                if isinstance(pre_powers, list) and pre_powers:
                    card_power_plays.append((
                        card_str,
                        pre_powers,
                        c_en_delta,
                        c_dmg,
                        c_kill,
                    ))
            elif ev == "end_turn":
                total_end_turns += 1
            elif ev == "battle_end":
                result = obj.get("result")
                for pl in obj.get("final_players", []):
                    end_hp += int(pl.get("hp", 0))

        # Recover defeat traces mistakenly flushed as abandoned when team died or suffered catastrophic HP loss
        if result == "abandoned" and (end_hp <= 0 or (start_hp > 0 and (start_hp - end_hp) >= start_hp * 0.55)):
            result = "lose"
        if result not in ("win", "lose"):
            continue

        battles_parsed += 1
        victory = result == "win"
        if victory:
            wins += 1
        hp_loss = max(0, start_hp - end_hp)
        hp_loss_ratio = hp_loss / max(1.0, float(start_hp))
        # High-HP-loss wins (e.g. losing 61 HP to regular mobs) are strongly downgraded/negative
        reward = clamp(1.0 - (hp_loss / 25.0) - 1.2 * hp_loss_ratio, -1.0, 1.0) if victory else -1.0

        # #5.182: winning human demonstrations count double; AI / losing traces stay at 1.0.
        # Clamp the amplified reward back into [-1, 1] before any update_ema call: the fixed
        # alphas here are calibrated for that range, so an unclamped 2.0 would destabilise them.
        demo_ctx = {"players": battle_players_ctx}
        if any(c in ("human_local", "human_remote") for c in control_by_slot.values()) or event_human_control:
            demo_ctx["actor_control"] = "human_local"
        reward = clamp(reward * human_demo_weight(demo_ctx, victory) * recency_w, -1.0, 1.0)

        # Per-slot card sets: P3/P4 contributions must never be folded into P2's buckets.
        all_cards_by_slot = {s: set(deck_cards_by_slot[s]) for s in range(1, MAX_PLAYER_SLOTS + 1)}
        played_cards_by_slot = {s: set() for s in range(1, MAX_PLAYER_SLOTS + 1)}
        for item in play_events:
            _, actor, card_str = item[0], item[1], item[2]
            nk = normalize_card_key(card_str)
            if not is_excluded_card(nk):
                s = player_slot(actor)
                all_cards_by_slot[s].add(nk)
                played_cards_by_slot[s].add(nk)

        # Legacy aliases keep the existing P1/P2 blocks below intact.
        p1_all_cards = all_cards_by_slot[1]
        p2_all_cards = all_cards_by_slot[2]
        p1_played_cards = played_cards_by_slot[1]
        p2_played_cards = played_cards_by_slot[2]

        is_2p_battle = bool(p1_all_cards or p1_played_cards) and (p2_char != "UNKNOWN" or bool(p2_all_cards or p2_played_cards))
        p1_dom_tag = dominant_tag_from_deck(p1_all_cards, p1_char, p1_fool_tags)
        if p1_char == "FOOL":
            update_archetype_ema(archetype_ema, f"FOOL:{p1_dom_tag}", reward, victory, hp_loss)
        elif "IRONCLAD" in p1_char:
            update_archetype_ema(archetype_ema, f"IRONCLAD:{p1_dom_tag}", reward, victory, hp_loss)
        elif "SILENT" in p1_char:
            update_archetype_ema(archetype_ema, f"SILENT:{p1_dom_tag}", reward, victory, hp_loss)
        for ck in p1_all_cards:
            card_reward = reward
            if (not victory or hp_loss >= 15) and (ck in p1_deck_cards) and (ck not in p1_played_cards):
                card_reward = min(reward, -0.25)
            update_ema(card_ema, ck, card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
            if p1_deck_counts.get(ck, 0) >= 2:
                update_ema(card_ema, f"DUP2+:{ck}", card_reward, hp_loss, 0.20, 4.5, 4.0, -6.0)
            if is_2p_battle:
                update_ema(card_ema, f"2P:{ck}", card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
            syn_key = f"{p1_char}:{p1_dom_tag}:{ck}"
            update_ema(synergy_ema, syn_key, card_reward, hp_loss, 0.15, 6.0, 12.0)

        p2_dom_tag = dominant_tag_from_deck(p2_all_cards, p2_char, p2_fool_tags)
        if p2_char == "FOOL":
            update_archetype_ema(archetype_ema, f"FOOL:{p2_dom_tag}", reward, victory, hp_loss)
        elif "IRONCLAD" in p2_char:
            update_archetype_ema(archetype_ema, f"IRONCLAD:{p2_dom_tag}", reward, victory, hp_loss)
        elif "SILENT" in p2_char:
            update_archetype_ema(archetype_ema, f"SILENT:{p2_dom_tag}", reward, victory, hp_loss)
        for ck in p2_all_cards:
            card_reward = reward
            if (not victory or hp_loss >= 15) and (ck in p2_deck_cards) and (ck not in p2_played_cards):
                card_reward = min(reward, -0.25)
            update_ema(card_ema, ck, card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
            if p2_deck_counts.get(ck, 0) >= 2:
                update_ema(card_ema, f"DUP2+:{ck}", card_reward, hp_loss, 0.20, 4.5, 4.0, -6.0)
            if is_2p_battle:
                update_ema(card_ema, f"2P:{ck}", card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
            if p2_char != "UNKNOWN":
                syn_key = f"{p2_char}:{p2_dom_tag}:{ck}"
                update_ema(synergy_ema, syn_key, card_reward, hp_loss, 0.15, 6.0, 12.0)

        # #5.182: slots 3 and 4 get their own archetype/card/synergy keys. They are tagged
        # (3P:/4P:) so their values stay distinguishable and never pollute the P2 buckets.
        for slot in range(3, MAX_PLAYER_SLOTS + 1):
            slot_cards = all_cards_by_slot[slot]
            slot_played = played_cards_by_slot[slot]
            slot_char = char_by_slot[slot]
            slot_counts = deck_counts_by_slot[slot]
            slot_fool_tags = fool_tags_by_slot[slot]
            if not slot_cards and not slot_played and slot_char == "UNKNOWN":
                continue
            slot_dom_tag = dominant_tag_from_deck(slot_cards, slot_char, slot_fool_tags)
            if slot_char == "FOOL":
                update_archetype_ema(archetype_ema, f"FOOL:{slot_dom_tag}", reward, victory, hp_loss)
            elif "IRONCLAD" in slot_char:
                update_archetype_ema(archetype_ema, f"IRONCLAD:{slot_dom_tag}", reward, victory, hp_loss)
            elif "SILENT" in slot_char:
                update_archetype_ema(archetype_ema, f"SILENT:{slot_dom_tag}", reward, victory, hp_loss)
            slot_prefix = f"{slot}P:"
            for ck in slot_cards:
                card_reward = reward
                if (not victory or hp_loss >= 15) and (ck in deck_cards_by_slot[slot]) and (ck not in slot_played):
                    card_reward = min(reward, -0.25)
                update_ema(card_ema, ck, card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
                if slot_counts.get(ck, 0) >= 2:
                    update_ema(card_ema, f"DUP2+:{ck}", card_reward, hp_loss, 0.20, 4.5, 4.0, -6.0)
                update_ema(card_ema, f"{slot_prefix}{ck}", card_reward, hp_loss, 0.15, 4.5, 4.0, -6.0)
                if slot_char != "UNKNOWN":
                    syn_key = f"{slot_char}:{slot_dom_tag}:{ck}"
                    update_ema(synergy_ema, syn_key, card_reward, hp_loss, 0.15, 6.0, 12.0)
                    update_ema(synergy_ema, f"{slot_prefix}{syn_key}", card_reward, hp_loss, 0.15, 6.0, 12.0)

        for (_, pot_actor, pot_str, _) in potion_events:
            pk = normalize_potion_key(pot_str)
            if pk:
                pot_slot = player_slot(pot_actor)
                # Legacy P1/P2 potions stayed on p1_char; P3/P4 use their own slot context.
                pot_char = p1_char if pot_slot <= 2 else char_by_slot[pot_slot]
                update_ema(potion_ema, f"{pot_char}:{pk}", reward, hp_loss, 0.20, 5.0, 10.0)

        for (c_str, pre_powers, en_delta, tgt_dmg, tgt_killed) in card_power_plays:
            ck = normalize_card_key(c_str)
            if not ck:
                continue
            r_tp = clamp(
                0.4 * reward
                + (0.6 if en_delta > 0 else 0.0)
                + (0.3 if tgt_killed else 0.0)
                + (0.15 if tgt_dmg >= 15 else 0.0),
                -1.0,
                1.5,
            )
            for pw in pre_powers:
                pk = normalize_power_key(str(pw))
                if pk:
                    update_ema(card_target_power_ema, f"{ck}@{pk}", r_tp, hp_loss, 0.25, 8.0, 15.0)

        for (_, sel_purpose, sel_rem_en, sel_chosen, sel_cands) in combat_select_events:
            ck = normalize_card_key(sel_chosen)
            if not ck:
                continue
            en_bucket = "E0" if sel_rem_en <= 0 else ("E1" if sel_rem_en == 1 else "E2P")
            update_ema(combat_pick_ema, f"{sel_purpose}:{en_bucket}:{ck}", reward, hp_loss, 0.22, 8.0, 15.0)
            update_ema(combat_pick_ema, f"{sel_purpose}:ALL:{ck}", reward, hp_loss, 0.15, 6.0, 12.0)
            if reward > 0.15:
                for cand in sel_cands:
                    cand_k = normalize_card_key(str(cand))
                    if cand_k and cand_k != ck:
                        update_ema(combat_pick_ema, f"{sel_purpose}:{en_bucket}:{cand_k}", -0.20 * reward, hp_loss, 0.06, 4.0, 8.0)

        # #5.185 Task 4: symmetric AWR + gentle per-battle L2 decay. The old
        # `sign = 1.0 if adv >= 0 else -0.6` asymmetry monotonically pushed weights
        # toward the +2.0 clamp (15/22 positive, 4 saturated in production).
        weights = apply_battle_decay(weights)

        has_fool_battle = any(
            char_by_slot[s] == "FOOL" or bool(fool_tags_by_slot[s])
            for s in range(1, MAX_PLAYER_SLOTS + 1)
        )
        if has_fool_battle:
            for fi in range(12):
                fool_weights[fi] *= 0.985

        adv = reward - baseline
        baseline = 0.95 * baseline + 0.05 * reward

        combined_events = [
            (item[0], item[1], item[2], item[3], False, item[4], item[5], item[6], item[7], item[8], item[9], item[10], item[11], item[12], item[13], item[14], item[15])
            for item in play_events
        ] + [
            (t, actor, s, tgt, True, 0, 0, False, 0, 0.0, 0.0, "Potion", False, False, None, 0, None)
            for (t, actor, s, tgt) in potion_events
        ]
        # #5.185: zero-centre advantages *within each battle*. Without this, a
        # win-heavy corpus with HP-loss penalties drifts monotonically negative
        # (just as the old asymmetric sign drifted monotonically positive).
        adv_sum = 0.0
        adv_seen = 0

        for (t, actor, card_str, tgt, is_potion, ev_cost, ev_dmg, ev_kill, ev_en_delta, ev_eff_dmg, ev_eff_blk, ev_card_type, ev_is_debuff, ev_threat_scaling, ev_blk_needed, post_src_blk, ev_fool_ctx) in combined_events:
            if is_potion:
                total_potion_uses += 1
            else:
                total_card_plays += 1
            st = turn_states.get(t, {})
            players = st.get("players", [])
            enemies = st.get("enemies", [])
            # #5.182: per-slot player state. Fall back to the legacy P1/P2 indexing when the
            # turn state only carries 1-2 entries so existing traces behave identically.
            actor_slot = player_slot(actor)
            is_p1 = 1.0 if actor_slot == 1 else 0.0
            if actor_slot <= len(players):
                pl = players[actor_slot - 1]
            elif players:
                pl = players[0] if actor_slot == 1 else players[-1]
            else:
                pl = {}
            if len(players) >= 2:
                mate = players[0] if actor_slot > 1 else players[1]
            else:
                mate = {}
            hp = float(pl.get("hp", 50))
            max_hp = max(1.0, float(pl.get("max_hp", 70)))
            energy = float(pl.get("energy", 3))
            block = float(pl.get("block", 0))
            mate_hp = float(mate.get("hp", hp)) if mate else hp
            mate_max_hp = max(1.0, float(mate.get("max_hp", max_hp))) if mate else max_hp
            incoming = compute_incoming(enemies, ev_blk_needed, max_hp, block)
            any_scaling_enemy = False
            for e in enemies:
                for pw in e.get("powers", []):
                    ps = str(pw).upper()
                    if any(k in ps for k in ("RITUAL", "SUCK", "STRENGTH", "CURIOSITY", "DEMON_FORM", "ANGER", "GROWTH", "THIEVERY")):
                        any_scaling_enemy = True
            tgt_hp_ratio = 1.0
            team_lethal = 0.0
            team_est_dmg = max(6, int(energy) * 6 + int(mate.get("energy", 0) if mate else 0) * 6)
            if 0 <= tgt < len(enemies):
                t_en = enemies[tgt]
                ehp = float(t_en.get("hp", 10))
                eblk = float(t_en.get("block", 0))
                emax = max(1.0, float(t_en.get("max_hp", 10)))
                tgt_hp_ratio = clamp(ehp / emax, 0.0, 1.0)
                if (ehp + eblk) <= team_est_dmg:
                    team_lethal = 1.0

            cu = str(card_str or "").upper()
            is_coop_support = 1.0 if (not is_potion and any(k in cu for k in ("BELIEVE", "COORDINATE", "RALLY", "HUDDLE", "ALLY", "ANY_PLAYER"))) else 0.0
            is_attack = 1.0 if (not is_potion and (ev_card_type == "Attack" or (not ev_card_type and (ev_dmg > 0 or tgt >= 0)))) else 0.0
            inferred_blk_gain = max(0.0, float(post_src_blk) - block) if ev_eff_blk <= 0.0 else ev_eff_blk
            is_power = 1.0 if (not is_potion and ev_card_type == "Power") else 0.0
            is_block_skill = 1.0 if (not is_potion and is_attack < 0.5 and (inferred_blk_gain > 0 or any(k in cu for k in ("DEFEND", "SURVIVOR", "PROTECT", "LEAP", "SHRUG", "IMPERVIOUS", "LEG_SWEEP", "DODGE", "HUDDLE", "GUARD")))) else 0.0
            is_debuff = 1.0 if (ev_is_debuff or any(k in cu for k in ("BASH", "NEUTRALIZE", "UPPERCUT", "TERROR", "SHOCKWAVE", "TRIP", "BLIND", "VULNERABLE", "WEAK", "POISON", "IMPALE", "BRACE", "TAG_TEAM", "CRUSH_UNDER"))) else 0.0
            eff_dmg_val = ev_eff_dmg if ev_eff_dmg > 0 else float(ev_dmg)
            eff_blk_val = inferred_blk_gain
            blk_needed_ratio = float(ev_blk_needed) if ev_blk_needed is not None else clamp(max(0.0, incoming - block) / max(1.0, max_hp * 0.4), 0.0, 1.0)
            enemy_threat_scaling = 1.0 if (ev_threat_scaling or any_scaling_enemy) else 0.0

            feat = [
                1.0,
                0.0 if is_potion else 1.0,
                1.0 if is_potion else 0.0,
                is_attack,
                is_p1,
                1.0 - is_p1,
                clamp(eff_dmg_val / 30.0, 0.0, 1.0),
                min(max(energy, 0.0), 6.0) / 6.0,
                clamp(hp / max_hp, 0.0, 1.0),
                min(max(block, 0.0), 30.0) / 30.0,
                min(max(incoming, 0.0), 60.0) / 60.0,
                tgt_hp_ratio,
                is_block_skill,
                clamp(eff_blk_val / 25.0, 0.0, 1.0),
                is_power,
                is_debuff,
                clamp(mate_hp / mate_max_hp, 0.0, 1.0),
                blk_needed_ratio,
                team_lethal,
                1.0 if ev_kill else 0.0,
                enemy_threat_scaling,
                is_coop_support,
            ]
            dmg_eff = (ev_dmg / max(1, ev_cost)) / 10.0 if (not is_potion and ev_dmg > 0) else 0.0
            zero_val_pen = -0.35 if (not is_potion and ev_cost > 0 and ev_dmg == 0 and tgt >= 0 and ev_en_delta <= 0 and not ev_is_debuff) else 0.0
            kill_hp_bonus = (0.35 if ev_kill else 0.0) + (0.15 if (block >= incoming and incoming > 0) else (-0.25 if (hp_loss >= 30 and incoming > block) else 0.0))
            raw_step_adv = adv + 0.35 * clamp(dmg_eff + zero_val_pen + kill_hp_bonus, -0.8, 0.8)
            running_mean = (adv_sum / adv_seen) if adv_seen > 0 else 0.0
            step_adv = clamp(raw_step_adv - running_mean, -1.5, 1.5)
            adv_sum += raw_step_adv
            adv_seen += 1
            eff_adv = step_adv * recency_w
            deltas = symmetric_step_delta(eff_adv, feat)
            for i in range(22):
                if feat[i] != 0.0:
                    feature_nonzero_counts[i] += 1
                weights[i] = clamp(weights[i] + deltas[i], -2.0, 2.0)
            action_counts["use_potion" if is_potion else "play_card"] += 1

            actor_char = char_by_slot[player_slot(actor)]
            if not is_potion and (actor_char == "FOOL" or isinstance(ev_fool_ctx, dict)):
                f_feat = extract_fool_features_12(card_str, ev_fool_ctx, st)
                f_deltas = symmetric_step_delta(eff_adv, f_feat)
                for fi in range(12):
                    fool_weights[fi] = clamp(fool_weights[fi] + f_deltas[fi], -2.0, 2.0)

    # Parse MacroTraces for empirical route / event / rest preferences
    for mf in macro_files:
        macro_recency_w = compute_recency_weight(mf, now_ts=now_ts, is_human=is_human_archive_path(mf))
        recency_weights.append(macro_recency_w)
        try:
            with open(mf, "r", encoding="utf-8-sig", errors="replace") as f:
                mlines = f.read().splitlines()
        except Exception:
            continue

        records = []
        for ln in mlines:
            ln = ln.strip()
            if not ln:
                continue
            try:
                records.append(json.loads(ln))
            except Exception:
                continue

        total_macro_records += len(records)
        max_floor = max((int(r.get("floor", 0)) for r in records), default=0)
        run_won = any(str(r.get("decision_kind", "")) == "run_end" and str(r.get("chosen", "")).lower() == "win" for r in records)
        # Estimate macro outcome from dual-player HP progression + development + floor progression / run win
        for idx, rec in enumerate(records):
            kind = rec.get("decision_kind", "")
            chosen = str(rec.get("chosen", ""))
            cur_floor = int(rec.get("floor", 0))
            cur_act = int(rec.get("act", 0))
            p1_hp = float(rec.get("p1_hp", 0))
            p1_max = max(1.0, float(rec.get("p1_max_hp", 70)))
            p2_hp = float(rec.get("p2_hp", 0))
            p2_max = float(rec.get("p2_max_hp", 0))
            p1_r = clamp(p1_hp / p1_max, 0.0, 1.0) if p1_hp > 0 else 0.75
            p2_r = clamp(p2_hp / max(1.0, p2_max), 0.0, 1.0) if p2_max > 0 else p1_r
            ratio = min(p1_r, p2_r) if p2_max > 0 else p1_r
            team_hp_now = p1_hp + (p2_hp if p2_max > 0 else 0.0)
            # Look ahead up to 3 steps to see dual-player HP change and relic/shop gains
            next_team_hp = team_hp_now
            dev_bonus = 0.0
            for k in range(idx + 1, min(len(records), idx + 4)):
                nh1 = float(records[k].get("p1_hp", 0))
                nh2 = float(records[k].get("p2_hp", 0))
                if nh1 > 0 or nh2 > 0:
                    next_team_hp = nh1 + (nh2 if p2_max > 0 else 0.0)
                k_kind = records[k].get("decision_kind", "")
                if k_kind in ("relic_choice", "shop_purchase", "rest_upgrade"):
                    dev_bonus += 0.10
            hp_delta = max(0, int(team_hp_now - next_team_hp))
            r_macro = clamp(0.6 - (hp_delta / 35.0) + min(0.25, dev_bonus), -0.9, 0.9)
            r_long_term = 0.8 if run_won else clamp((max_floor - cur_floor) / 20.0 - 0.1, -0.5, 0.8)
            r_macro_long = clamp(0.55 * r_macro + 0.45 * r_long_term, -0.9, 0.9)

            # #5.182: macro records carrying actor_control get the same human-demo boost.
            # A record without an explicit outcome is treated as a demonstration (the same
            # victory=True default as human_demo_weight); explicit victory/won=False opts out.
            # Clamp to [-1, 1] so the doubled value cannot destabilise the fixed-alpha EMAs.
            macro_victory = bool(rec.get("victory", rec.get("won", True)))
            macro_weight = human_demo_weight(rec, macro_victory) * macro_recency_w
            r_macro = clamp(r_macro * macro_weight, -1.0, 1.0)
            r_macro_long = clamp(r_macro_long * macro_weight, -1.0, 1.0)

            if kind == "map_route" and chosen:
                # #5.136: node-type aware attribution + multi-granularity keys.
                act_floor = record_act_floor(rec, records, idx, cur_act)
                phase_tag = act_phase(act_floor)
                ready_tag = record_ready_tag(rec, ratio)
                mid_key = f"ACT{cur_act}:{hp_bucket(ratio)}:{chosen}"
                fine_key = f"ACT{cur_act}:{hp_bucket(ratio)}:{ready_tag}:{phase_tag}:{chosen}"
                legacy_key = hp_bucket(ratio) + ":" + chosen

                next1_hp = record_team_hp(records, idx + 1, p2_max, team_hp_now)
                died_next = record_is_death(records, idx + 1)
                route_reward, hp_delta = compute_route_reward(
                    chosen, ratio, team_hp_now, next1_hp, died_next,
                    cur_floor, max_floor, record_gold(rec))
                route_reward = clamp(route_reward * macro_weight, -1.0, 1.0)

                update_ema(route_ema, fine_key, route_reward, hp_delta, 0.20, 18.0, 30.0)
                update_ema(route_ema, mid_key, route_reward, hp_delta, 0.20, 18.0, 30.0)
                update_ema(route_ema, legacy_key, route_reward, hp_delta, 0.20, 18.0, 30.0)
            elif kind == "event_choice" and chosen:
                # #5.139: fine key (event + option + HP bucket) -> concrete key -> semantic tag.
                parsed = parse_event_choice(chosen, rec)
                if parsed is not None:
                    eid, oidx, sem = parsed
                    if not sem:
                        sem = classify_event_semantic(eid + " " + str(chosen))
                    bucket = str(rec.get("hp_bucket", "")).strip().upper() or hp_bucket(ratio)
                    fine_key = "EV:%s:%s:%s" % (eid, oidx, bucket)
                    mid_key = "EV:%s:%s" % (eid, oidx)
                    update_ema(event_ema, fine_key, r_macro, hp_delta, 0.20, 8.0, 15.0)
                    update_ema(event_ema, mid_key, r_macro, hp_delta, 0.20, 8.0, 15.0)
                    if sem and sem != "UNKNOWN":
                        update_ema(event_ema, "EVTAG:%s:%s" % (sem, bucket), r_macro, hp_delta, 0.15, 6.0, 12.0)
                        update_ema(event_ema, "EVTAG:%s" % sem, r_macro, hp_delta, 0.12, 5.0, 10.0)
                # dirty / unattributable choices are intentionally NOT written
            elif kind == "rest_site" and chosen:
                update_ema(rest_ema, hp_bucket(ratio) + ":" + chosen, r_macro, hp_delta, 0.20, 8.0, 15.0)
            elif kind == "rest_upgrade" and chosen:
                uk = normalize_card_key(chosen)
                if uk:
                    update_ema(upgrade_ema, uk, r_macro, hp_delta, 0.20, 6.0, 12.0)
            elif kind == "card_removal" and chosen:
                rk = normalize_card_key(chosen)
                if rk:
                    update_ema(remove_ema, rk, r_macro, hp_delta, 0.20, 6.0, 12.0)
            elif kind == "relic_choice" and chosen:
                rk = chosen.strip()
                if rk.lower().startswith("relic:"):
                    rk = rk.split(":", 1)[1].strip()
                if rk.upper().startswith("RELIC."):
                    rk = rk[6:]
                rk = rk.upper()
                if rk:
                    update_ema(relic_ema, rk, r_macro, hp_delta, 0.20, 6.0, 12.0)
            elif kind in ("shop_purchase", "shop_action") and chosen:
                cl = chosen.lower()
                if cl.startswith("potion:"):
                    pk = normalize_potion_key(chosen.split(":", 1)[1])
                    if pk:
                        update_ema(potion_ema, pk, r_macro, hp_delta, 0.20, 5.0, 10.0)
                elif cl.startswith("relic:"):
                    rk = chosen.split(":", 1)[1].strip()
                    if rk.upper().startswith("RELIC."):
                        rk = rk[6:]
                    rk = rk.upper()
                    if rk:
                        update_ema(relic_ema, rk, r_macro, hp_delta, 0.20, 6.0, 12.0)
                elif cl == "remove_card":
                    update_ema(relic_ema, "SHOP:REMOVE_CARD", r_macro, hp_delta, 0.20, 6.0, 12.0)
                elif cl.startswith("card:"):
                    ck = normalize_card_key(chosen.split(":", 1)[1])
                    if ck and not is_excluded_card(ck):
                        update_ema(card_ema, ck, r_macro, hp_delta, 0.15, 2.5, 3.0)
            elif kind == "card_reward" and chosen:
                if chosen.strip().upper() == "SKIP":
                    # #5.136: skipping filler is correct play - reward it when the team keeps
                    # progressing without taking a big hit, instead of letting CARD:SKIP sit at ~0.
                    skip_progress = max(0, max_floor - cur_floor)
                    skip_reward = r_macro_long + 0.12 + min(0.10, skip_progress / 30.0) - min(0.45, hp_delta / 55.0)
                    update_ema(card_ema, "CARD:SKIP", clamp(skip_reward, -0.9, 0.9), hp_delta, 0.20, 3.0, 3.0)
                else:
                    ck = normalize_card_key(chosen)
                    if ck and not is_excluded_card(ck):
                        update_ema(card_ema, ck, r_macro_long, hp_delta, 0.15, 4.5, 4.0, -6.0)
                        player_role = str(rec.get("player", rec.get("actor", "P1"))).strip().upper()
                        if player_role == "P2":
                            macro_char = str(rec.get("character", rec.get("p2_char", ""))).replace("CHARACTER.", "").strip().upper()
                        else:
                            macro_char = str(rec.get("character", rec.get("p1_char", ""))).replace("CHARACTER.", "").strip().upper()
                        if macro_char == "FOOL":
                            sub_tag = classify_fool_sub_archetype(ck)
                        elif "IRONCLAD" in macro_char:
                            sub_tag = classify_ironclad_sub_archetype(ck)
                        elif "SILENT" in macro_char:
                            sub_tag = classify_silent_sub_archetype(ck)
                        else:
                            sub_tag = None
                        arch_tag = sub_tag if sub_tag else "BALANCED"
                        syn_key = f"{macro_char}:{arch_tag}:{ck}" if macro_char else f"{arch_tag}:{ck}"
                        update_ema(synergy_ema, syn_key, r_macro_long, hp_delta, 0.12, 5.0, 10.0)
                        for cand in rec.get("candidates", []):
                            cand_k = normalize_card_key(cand)
                            if cand_k and cand_k != ck and not is_excluded_card(cand_k) and r_macro_long > 0:
                                update_ema(card_ema, cand_k, -0.25 * r_macro_long, hp_delta, 0.06, 1.5, 2.0)

    os.makedirs(os.path.dirname(RL_CHECKPOINT_PATH), exist_ok=True)
    with open(RL_CHECKPOINT_PATH, "w", encoding="utf-8") as f:
        json.dump(
            {
                "schema_version": 1,
                "battles_parsed": battles_parsed,
                "total_card_plays": total_card_plays,
                "weights": [round(x, 6) for x in weights],
                "fool_weights": [round(x, 6) for x in fool_weights],
            },
            f,
            indent=2,
        )

    os.makedirs(os.path.dirname(LEARNED_VALUES_PATH), exist_ok=True)
    with open(LEARNED_VALUES_PATH, "w", encoding="utf-8") as f:
        json.dump(
            {
                "schema_version": 1,
                "rl_weights_loaded": True,
                "rl_combat_weights": [round(x, 6) for x in weights],
                "fool_combat_weights": [round(x, 6) for x in fool_weights],
                "card_ema": card_ema,
                "event_ema": event_ema,
                "route_ema": route_ema,
                "rest_ema": rest_ema,
                "synergy_ema": synergy_ema,
                "potion_ema": potion_ema,
                "relic_ema": relic_ema,
                "upgrade_ema": upgrade_ema,
                "remove_ema": remove_ema,
                "card_target_power_ema": card_target_power_ema,
                "combat_pick_ema": combat_pick_ema,
                "archetype_ema": archetype_ema,
            },
            f,
            indent=2,
        )

    top_cards = sorted(card_ema.items(), key=lambda kv: kv[1].get("bonus_score", 0.0), reverse=True)[:10]
    fool_arch_summary = {
        k: {
            "count": v.get("count", 0),
            "wins": v.get("wins", 0),
            "win_rate": round(float(v.get("win_rate", 0.0)), 3),
            "bonus": round(float(v.get("bonus_score", 0.0)), 3),
        }
        for k, v in sorted(archetype_ema.items())
        if k.startswith("FOOL:")
    }
    ironclad_arch_summary = {
        k: {
            "count": v.get("count", 0),
            "wins": v.get("wins", 0),
            "win_rate": round(float(v.get("win_rate", 0.0)), 3),
            "bonus": round(float(v.get("bonus_score", 0.0)), 3),
        }
        for k, v in sorted(archetype_ema.items())
        if k.startswith("IRONCLAD:")
    }
    silent_arch_summary = {
        k: {
            "count": v.get("count", 0),
            "wins": v.get("wins", 0),
            "win_rate": round(float(v.get("win_rate", 0.0)), 3),
            "bonus": round(float(v.get("bonus_score", 0.0)), 3),
        }
        for k, v in sorted(archetype_ema.items())
        if k.startswith("SILENT:")
    }
    print(f"[train_from_traces] battles={battles_parsed} wins={wins} card_plays={total_card_plays} potion_uses={total_potion_uses} macro_records={total_macro_records}")
    # #5.185 Task 4: built-in training-health diagnostic summary.
    action_counts["end_turn"] = total_end_turns
    dead_features = [i for i, n in enumerate(feature_nonzero_counts) if n == 0]
    saturated_weights = [i for i, w in enumerate(weights) if abs(w) >= 1.90]
    any_nan = any(isinstance(w, float) and math.isnan(w) for w in weights)
    entropy_h = action_entropy(action_counts)
    print(f"[train_from_traces] {format_recency_stats(recency_weights)}")
    print(f"[train_from_traces][DIAG] battles_parsed={battles_parsed} malformed_lines_repaired={malformed_lines_repaired} "
          f"action_counts={action_counts} H={entropy_h:.4f} dead_features={dead_features} "
          f"saturated_weights={len(saturated_weights)} min_w={min(weights):.4f} max_w={max(weights):.4f} any_nan={any_nan}")
    rates = [round(n / max(1, action_counts["play_card"] + action_counts["use_potion"]), 3) for n in feature_nonzero_counts]
    print(f"[train_from_traces][DIAG] feature_nonzero_rates={rates}")
    print(f"[train_from_traces] weights={[round(x, 4) for x in weights]}")
    print(f"[train_from_traces] fool_weights={[round(x, 4) for x in fool_weights]}")
    print(f"[train_from_traces] fool_archetypes={fool_arch_summary}")
    print(f"[train_from_traces] ironclad_archetypes={ironclad_arch_summary}")
    print(f"[train_from_traces] silent_archetypes={silent_arch_summary}")
    print(f"[train_from_traces] top_10_cards={[(k, round(v.get('bonus_score', 0.0), 3), v.get('count', 0)) for k, v in top_cards]}")
    print(f"[train_from_traces] route_ema_count={len(route_ema)} event_ema_count={len(event_ema)} rest_ema_count={len(rest_ema)} synergy_ema_count={len(synergy_ema)} potion_ema_count={len(potion_ema)} relic_ema_count={len(relic_ema)} upgrade_ema_count={len(upgrade_ema)} remove_ema_count={len(remove_ema)} combat_pick_ema_count={len(combat_pick_ema)} archetype_ema_count={len(archetype_ema)}")

    # #5.234: free parent trace-parsing temporaries before spawning child trainers, and
    # stagger heavy NNUE + CombatCrossAttn into 2x2 waves to stay well below 16 GB RAM.
    gc.collect()

    wave_1_specs = [
        ("NNUE", "AITEAMMATE_SKIP_NNUE_AUTO_TRAIN", "train_nnue_value.py"),
        ("DeepSets", "AITEAMMATE_SKIP_DEEPSETS_AUTO_TRAIN", "train_deepsets_draft.py"),
    ]
    wave_2_specs = [
        ("CombatCrossAttn", "AITEAMMATE_SKIP_COMBAT_CROSS_ATTN_AUTO_TRAIN", "train_combat_cross_attn.py"),
        ("CrossAttn", "AITEAMMATE_SKIP_CROSS_ATTN_AUTO_TRAIN", "train_cross_attn_draft.py"),
    ]
    base_dir = os.path.dirname(os.path.abspath(__file__))

    def _run_sub_trainer(tag, script_name):
        t0 = time.time()
        script_path = os.path.join(base_dir, script_name)
        proc = subprocess.run(
            [sys.executable, script_path],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        return tag, proc.returncode, proc.stdout or "", proc.stderr or "", time.time() - t0

    def _execute_wave(wave_label, tasks, max_workers):
        if not tasks:
            return
        t_w0 = time.time()
        names = ", ".join(tag for tag, _ in tasks)
        print(f"[train_from_traces] {wave_label} launching [{names}] (max_workers={max_workers})...")
        with concurrent.futures.ThreadPoolExecutor(max_workers=max_workers) as pool:
            futures = [pool.submit(_run_sub_trainer, tag, sc) for tag, sc in tasks]
            for fut in concurrent.futures.as_completed(futures):
                try:
                    tag, rc, out, err, elapsed = fut.result()
                    if out:
                        print(out, end="")
                    if rc == 0:
                        print(f"[train_from_traces][{tag}] auto-train ok elapsed={elapsed:.1f}s")
                    else:
                        print(f"[train_from_traces][{tag}] auto-train failed fail-open elapsed={elapsed:.1f}s: {err[-600:]}")
                except Exception as exc:
                    print(f"[train_from_traces][parallel] auto-train fail-open exception: {exc}")
        print(f"[train_from_traces] {wave_label} finished in {time.time() - t_w0:.1f}s")

    concurrency_raw = os.environ.get("AITEAMMATE_TRAIN_CONCURRENCY", "2x2").strip().lower()
    w1_tasks = [(tag, sc) for tag, env_flag, sc in wave_1_specs if os.environ.get(env_flag, "") != "1"]
    w2_tasks = [(tag, sc) for tag, env_flag, sc in wave_2_specs if os.environ.get(env_flag, "") != "1"]

    t_par0 = time.time()
    if concurrency_raw == "4":
        all_tasks = w1_tasks + w2_tasks
        if all_tasks:
            _execute_wave("wave 1/1", all_tasks, 4)
            print(f"[train_from_traces] all parallel sub-trainers finished in {time.time() - t_par0:.1f}s (concurrency=4)")
    else:
        if w1_tasks or w2_tasks:
            _execute_wave("wave 1/2", w1_tasks, 2)
            _execute_wave("wave 2/2", w2_tasks, 2)
            print(f"[train_from_traces] all parallel sub-trainers finished in {time.time() - t_par0:.1f}s (concurrency=2x2)")


if __name__ == "__main__":
    main()
