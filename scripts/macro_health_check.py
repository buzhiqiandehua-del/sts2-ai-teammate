#!/usr/bin/env python3
"""Directive #5.243 / #5.244 — 1-page Macro Health Audit Report + Attribution Diagnostics.

Reads recent MacroTraces/*.jsonl, headless_runs.jsonl, Act2Snapshots /
Act2BossSnapshots, and SlayTheSpire2.pck (ZHS localization) to produce:
  (a) Top 15 Floor-Drag Cards (picks >= min_picks, worst dFloor) + AvgPickFloor, AvgDeckSize, Static/NN
  (a2) Top 15 Floor-Drag Relics (picks >= min_picks, worst dFloor) + AvgPickFloor, AvgDeckSize, Static/NN
  (b) Top 15 Most-Upgraded Cards at Campfire (count, share %, Tier 1/2/3)
  (c) Act 2 Entry Deck Vitals (mean deck size, Strike+Defend, avg cost, non-basic def, shop removals / run)
  Optional --inspect-items ID1,ID2,... detailed per-pick attribution dump.
"""

import argparse
import glob
import json
import os
import struct
import sys
from collections import Counter, defaultdict

DEFAULT_LOGS_DIR = os.path.join(os.environ.get("APPDATA", ""), "SlayTheSpire2", "logs")
DEFAULT_PCK_PATH = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck"

KNOWN_CARD_COSTS = {
    "BATTLE_TRANCE": 0, "OFFERING": 0, "BLOODLETTING": 0, "SEEING_RED": 0,
    "FLEX": 0, "ANGER": 0, "CLASH": 0, "PREPARED": 0, "SLICE": 0, "BACKSTAB": 0,
    "SHIV": 0, "NEUTRALIZE": 0, "CALCULATED_GAMBLE": 0, "DEFLECT": 0, "FINESSE": 0,
    "FLASH_OF_STEEL": 0, "ADRENALINE": 0, "ZAP": 0, "TURBO": 0, "CLAW": 0,
    "GO_FOR_THE_EYES": 0, "BEAM_CELL": 0, "OVERCLOCK": 0, "FALLING_STAR": 0,
    "GLOW": 1, "GUIDING_STAR": 1, "SOLAR_STRIKE": 1, "SHINING_STRIKE": 1,
    "VENERATE": 1, "HIDDEN_CACHE": 1, "CLOAK_OF_STARS": 1, "CRESCENT_SPEAR": 1,
    "BASH": 2, "UPPERCUT": 2, "CLOTHESLINE": 2, "BLUDGEON": 3, "DEMON_FORM": 3,
    "BARRICADE": 3, "CORRUPTION": 3, "WRAITH_FORM": 3, "ECHO_FORM": 3,
    "METEOR_STRIKE": 5, "SUNDER": 3, "LEAP": 1, "GLACIER": 2, "LEG_SWEEP": 2,
    "DASH": 2, "PREDATOR": 2, "BOUNCING_FLASK": 2, "CARNAGE": 2, "FLAME_BARRIER": 2,
    "ORBIT": 2, "COMET": 2, "DYING_STAR": 2, "KINGLY_KICK": 4, "DEVASTATE": 3,
    "THE_SEALED_THRONE": 3, "VOID_FORM": 3, "GENESIS": 2, "BLACK_HOLE": 2,
}

NON_BASIC_DEFENSE_HINTS = {
    "SHRUG_IT_OFF", "FLAME_BARRIER", "IMPERVIOUS", "ENTRENCH", "FEEL_NO_PAIN",
    "POWER_THROUGH", "TRUE_GRIT", "SECOND_WIND", "IRON_WAVE", "ARMAMENTS",
    "GHOSTLY_ARMOR", "DISARM", "INTIMIDATE", "SHOCKWAVE", "UPPERCUT", "CLOTHESLINE",
    "LEG_SWEEP", "BACKFLIP", "BLUR", "DODGE_AND_ROLL", "FOOTWORK", "AFTER_IMAGE",
    "PIERCING_WAIL", "MALAISE", "WRAITH_FORM", "NEUTRALIZE", "DEFLECT", "SURVIVOR",
    "CLOAK_AND_DAGGER", "SUCKER_PUNCH", "GLACIER", "COOLHEADED", "LEAP", "CHARGE_BATTERY",
    "CHILL", "AUTOSHIELDS", "REINFORCED_BODY", "BOOT_SEQUENCE", "BULWARK",
    "CLOAK_OF_STARS", "GLITTERSTREAM", "I_AM_INVINCIBLE", "NEUTRON_AEGIS",
    "PARTICLE_WALL", "PATTER", "REFLECT", "KNOW_THY_PLACE", "CRUSH_UNDER", "PARRY",
}

TIER1_UPGRADE_HINTS = {
    "BATTLE_TRANCE", "OFFERING", "ACROBATICS", "POMMEL_STRIKE", "VENERATE",
    "HIDDEN_CACHE", "GUIDING_STAR", "ORBIT", "DEFRAGMENT", "BIASED_COGNITION",
    "INFLAME", "FOOTWORK", "ACCURACY", "NOXIOUS_FUMES", "CORRUPTION", "DARK_EMBRACE",
    "FEEL_NO_PAIN", "LIMIT_BREAK", "APOTHEOSIS", "ARMAMENTS", "TRUE_GRIT",
    "ENTRENCH", "IMPERVIOUS", "TOOLS_OF_THE_TRADE", "WELL_LAID_PLANS", "GENESIS",
    "PREPARED", "BLADE_DANCE", "SEEK", "SKIM", "COOLHEADED", "GLACIER", "FUSION",
    "HOLOGRAM", "TURBO", "ZAP", "DUALCAST",
}

TIER2_UPGRADE_HINTS = {
    "AFTER_IMAGE", "INFINITE_BLADES", "CALCULATED_GAMBLE", "BASH", "NEUTRALIZE",
    "UPPERCUT", "SHOCKWAVE", "LEG_SWEEP", "CLOTHESLINE", "MALAISE", "THUNDERCLAP",
    "CLEAVE", "WHIRLWIND", "DAGGER_SPRAY", "CONSECRATE", "SWEEPING_BEAM",
}


def norm_token(raw, prefix=""):
    s = str(raw or "").strip()
    if prefix and s.lower().startswith(prefix.lower()):
        s = s[len(prefix):]
    u = s.upper()
    for p in ("CARD.", "RELIC.", "POTION.", "EVENT."):
        if u.startswith(p):
            u = u[len(p):]
    if "+" in u:
        u = u.split("+", 1)[0]
    return u.strip()


def classify_upgrade_tier(tok):
    if tok in TIER1_UPGRADE_HINTS:
        return "Tier 1"
    if tok in TIER2_UPGRADE_HINTS:
        return "Tier 2"
    return "Tier 3 / Other"


def _extract_pck_entries(pck_path, target_paths):
    """Read raw file bytes for target_paths from a Godot 4.x PCK (v2 or v3) archive."""
    out = {}
    if not pck_path or not os.path.isfile(pck_path):
        return out
    wanted = {t.lower().lstrip("res://"): t for t in target_paths}
    try:
        with open(pck_path, "rb") as fh:
            header = fh.read(24)
            if len(header) < 24 or header[:4] != b"GDPC":
                return out
            ver, _maj, _min, _pat, flags = struct.unpack("<IIIII", header[4:24])
            if ver >= 3:
                tail = fh.read(16)
                if len(tail) < 16:
                    return out
                file_base, dir_base = struct.unpack("<QQ", tail)
                fh.seek(dir_base)
            else:
                file_base = 0
                fh.read(16 * 4)
            cnt_raw = fh.read(4)
            if len(cnt_raw) < 4:
                return out
            (file_count,) = struct.unpack("<I", cnt_raw)
            for _ in range(file_count):
                slen_raw = fh.read(4)
                if len(slen_raw) < 4:
                    break
                (slen,) = struct.unpack("<I", slen_raw)
                if slen <= 0 or slen > 4096:
                    break
                raw_path = fh.read(slen).rstrip(b"\x00").decode("utf-8", errors="replace")
                meta = fh.read(36)
                if len(meta) < 36:
                    break
                ofs, sz = struct.unpack("<QQ", meta[:16])
                norm_p = raw_path.replace("\\", "/").lstrip("res://").lower()
                if norm_p in wanted:
                    cur = fh.tell()
                    fh.seek(file_base + ofs)
                    out[wanted[norm_p]] = fh.read(sz)
                    fh.seek(cur)
                    if len(out) >= len(wanted):
                        break
    except Exception:
        return out
    return out


def _parse_title_map(raw_bytes):
    res = {}
    if not raw_bytes:
        return res
    try:
        data = json.loads(raw_bytes.decode("utf-8-sig", errors="replace"))
        if isinstance(data, dict):
            for k, v in data.items():
                ks = str(k)
                if ks.endswith(".title") and v:
                    res[norm_token(ks[:-6])] = str(v).strip()
    except Exception:
        pass
    return res


def load_zhs_localization(pck_path=DEFAULT_PCK_PATH):
    """Return ({CARD_ID: zhs_name}, {RELIC_ID: zhs_name}) from SlayTheSpire2.pck (empty dicts if unavailable)."""
    targets = ["localization/zhs/cards.json", "localization/zhs/relics.json"]
    blobs = _extract_pck_entries(pck_path, targets)
    return _parse_title_map(blobs.get(targets[0])), _parse_title_map(blobs.get(targets[1]))


def format_zhs_label(tok, zh_map):
    u = norm_token(tok)
    if zh_map and u in zh_map:
        return "{0} ({1})".format(zh_map[u], u)
    return u


def read_headless_runs(logs_dir, last_n):
    path = os.path.join(logs_dir, "headless_runs.jsonl")
    if not os.path.isfile(path):
        return []
    rows = []
    try:
        with open(path, "r", encoding="utf-8-sig", errors="replace") as fh:
            for ln in fh:
                ln = ln.strip()
                if not ln:
                    continue
                try:
                    rows.append(json.loads(ln))
                except Exception:
                    pass
    except Exception:
        return []
    return rows[-last_n:] if last_n > 0 else rows


def parse_macro_runs(logs_dir, last_n):
    macro_dir = os.path.join(logs_dir, "MacroTraces")
    if not os.path.isdir(macro_dir):
        return []
    files = glob.glob(os.path.join(macro_dir, "macro-*.jsonl"))
    files.sort(key=lambda p: os.path.getmtime(p), reverse=True)

    runs = []
    for fp in files:
        if last_n > 0 and len(runs) >= last_n * 2:
            break
        try:
            with open(fp, "r", encoding="utf-8-sig", errors="replace") as fh:
                lines = [ln.strip() for ln in fh if ln.strip()]
        except Exception:
            continue
        cur = []
        for ln in lines:
            try:
                rec = json.loads(ln)
            except Exception:
                continue
            cur.append(rec)
            if str(rec.get("decision_kind", "")) == "run_end":
                runs.append(cur)
                cur = []
        if cur:
            runs.append(cur)
    return runs[:last_n] if last_n > 0 else runs


def _num_or_none(v):
    if isinstance(v, (int, float)) and not isinstance(v, bool):
        return float(v)
    return None


def _summarize_pick_stats(entries, batch_avg_floor, n_runs, min_picks):
    rows = []
    for name, items in entries.items():
        if len(items) < min_picks:
            continue
        avg_run_fl = sum(it["run_max_floor"] for it in items) / float(len(items))
        delta = avg_run_fl - batch_avg_floor
        rate = len(items) * 100.0 / float(max(1, n_runs))
        avg_pick_fl = sum(it["pick_floor"] for it in items) / float(len(items))
        dsz_vals = [it["deck_size"] for it in items if it["deck_size"] is not None]
        avg_dsz = (sum(dsz_vals) / float(len(dsz_vals))) if dsz_vals else None
        st_vals = [it["static_score"] for it in items if it["static_score"] is not None]
        nn_vals = [it["nn_score"] for it in items if it["nn_score"] is not None]
        avg_st = (sum(st_vals) / float(len(st_vals))) if st_vals else None
        avg_nn = (sum(nn_vals) / float(len(nn_vals))) if nn_vals else None
        rows.append({
            "delta": delta,
            "name": name,
            "picks": len(items),
            "pick_rate": rate,
            "avg_floor": avg_run_fl,
            "avg_pick_floor": avg_pick_fl,
            "avg_deck_size": avg_dsz,
            "avg_static": avg_st,
            "avg_nn": avg_nn,
        })
    rows.sort(key=lambda r: (r["delta"], -r["picks"], r["name"]))
    return rows[:15]


def _extract_deck_tags(rec):
    deck = rec.get("self_deck")
    if not isinstance(deck, list) or not deck:
        return "—"
    tags = []
    non_basic = []
    for raw in deck:
        cid = norm_token(str(raw).split("+", 1)[0])
        if not cid or cid.startswith("STRIKE") or cid.startswith("DEFEND"):
            continue
        non_basic.append(cid)
    if non_basic:
        counts = Counter(non_basic)
        tags = ["{0}x{1}".format(c, k) if c > 1 else k for k, c in counts.most_common(4)]
    relics = rec.get("self_relics")
    if isinstance(relics, list) and relics:
        tags.append("R:" + ",".join(norm_token(r) for r in relics[:3]))
    return "; ".join(tags) if tags else "deck={0}".format(len(deck))


def compute_macro_sections(macro_runs, headless_runs, min_picks=5, inspect_items=None):
    run_summaries = []
    card_pick_entries = defaultdict(list)
    relic_pick_entries = defaultdict(list)
    upgrade_counts = Counter()
    total_upgrades = 0
    shop_removals = 0
    inspect_set = {norm_token(x) for x in (inspect_items or []) if str(x).strip()}
    inspected_rows = []

    for run_idx, seg in enumerate(macro_runs, 1):
        if not seg:
            continue
        max_fl = max((int(r.get("floor", 0) or 0) for r in seg), default=0)
        seen_shop_removal_events = set()
        for r in seg:
            kind = str(r.get("decision_kind", "")).lower()
            chosen = str(r.get("chosen", ""))
            cu = chosen.upper()
            player = str(r.get("player", "") or "P?")
            p_fl = int(r.get("floor", 0) or 0)
            dsz = _num_or_none(r.get("deck_size"))
            if dsz is None and isinstance(r.get("self_deck"), list):
                dsz = float(len(r.get("self_deck")))
            st_sc = _num_or_none(r.get("static_score"))
            nn_sc = _num_or_none(r.get("nn_score"))
            ds_dl = _num_or_none(r.get("ds_delta"))
            ca_dl = _num_or_none(r.get("ca_delta"))
            if nn_sc is None and (ds_dl is not None or ca_dl is not None):
                nn_sc = (ds_dl or 0.0) + (ca_dl or 0.0)

            picked_card = None
            picked_relic = None
            if kind == "card_reward":
                tok = norm_token(chosen, "card:")
                if tok and tok != "SKIP":
                    picked_card = tok
            elif kind == "shop_purchase":
                if chosen.lower().startswith("card:"):
                    tok = norm_token(chosen, "card:")
                    if tok and tok != "SKIP":
                        picked_card = tok
                elif chosen.lower().startswith("relic:"):
                    tok = norm_token(chosen, "relic:")
                    if tok:
                        picked_relic = tok
                elif "remov" in chosen.lower():
                    key = (player, p_fl)
                    if key not in seen_shop_removal_events:
                        seen_shop_removal_events.add(key)
                        shop_removals += 1
            elif kind == "relic_choice":
                tok = norm_token(chosen, "relic:")
                if tok and tok != "SKIP":
                    picked_relic = tok
            elif kind == "rest_upgrade":
                tok = norm_token(chosen, "card:")
                if tok and tok not in ("SKIP", "SMITH", "HEAL", "REST"):
                    upgrade_counts[tok] += 1
                    total_upgrades += 1
            elif kind == "rest_site":
                upg_field = r.get("upgraded_card")
                if upg_field:
                    tok = norm_token(upg_field, "card:")
                    if tok:
                        upgrade_counts[tok] += 1
                        total_upgrades += 1
                elif cu.startswith("SMITH:"):
                    tok = norm_token(chosen.split(":", 1)[1])
                    if tok:
                        upgrade_counts[tok] += 1
                        total_upgrades += 1
            elif kind == "card_removal":
                key = (player, p_fl)
                if key not in seen_shop_removal_events:
                    seen_shop_removal_events.add(key)
                    shop_removals += 1

            item_meta = {
                "run_max_floor": max_fl,
                "pick_floor": p_fl,
                "deck_size": dsz,
                "static_score": st_sc,
                "nn_score": nn_sc,
            }
            if picked_card:
                card_pick_entries[picked_card].append(item_meta)
            if picked_relic:
                relic_pick_entries[picked_relic].append(item_meta)

            matched_tok = picked_card or picked_relic
            if inspect_set and matched_tok and matched_tok in inspect_set:
                actor_char = str(r.get("p2_char") if player.upper() == "P2" else r.get("p1_char") or "?")
                inspected_rows.append({
                    "run_idx": run_idx,
                    "player": player,
                    "char": actor_char,
                    "floor": p_fl,
                    "run_max_floor": max_fl,
                    "deck_size": dsz,
                    "kind": kind,
                    "item": matched_tok,
                    "static_score": st_sc,
                    "nn_score": nn_sc,
                    "ds_delta": ds_dl,
                    "ca_delta": ca_dl,
                    "tags": _extract_deck_tags(r),
                })

        run_summaries.append(max_fl)

    if run_summaries:
        n_runs = len(run_summaries)
        batch_avg_floor = sum(run_summaries) / float(n_runs)
    elif headless_runs:
        floors = [float(r.get("floor", 0) or 0) for r in headless_runs]
        n_runs = len(floors)
        batch_avg_floor = sum(floors) / float(max(1, n_runs))
    else:
        n_runs = 0
        batch_avg_floor = 0.0

    top_cards = _summarize_pick_stats(card_pick_entries, batch_avg_floor, n_runs, min_picks)
    top_relics = _summarize_pick_stats(relic_pick_entries, batch_avg_floor, n_runs, min_picks)
    top_upgrades = [
        (tok, cnt, (cnt * 100.0 / float(max(1, total_upgrades))), classify_upgrade_tier(tok))
        for tok, cnt in upgrade_counts.most_common(15)
    ]
    avg_removals = (shop_removals / float(n_runs)) if n_runs > 0 else 0.0
    return {
        "n_runs": n_runs,
        "batch_avg_floor": batch_avg_floor,
        "top_cards": top_cards,
        "top_relics": top_relics,
        "top_upgrades": top_upgrades,
        "total_upgrades": total_upgrades,
        "avg_shop_removals": avg_removals,
        "inspected": inspected_rows,
    }


def compute_act2_vitals(logs_dir, snapshot_dir_override=None, last_n=200):
    cand_dirs = []
    if snapshot_dir_override:
        cand_dirs.append(snapshot_dir_override)
    cand_dirs.extend([
        os.path.join(logs_dir, "Act2Snapshots"),
        os.path.join(logs_dir, "Act2BossSnapshots"),
    ])
    save_files = []
    for d in cand_dirs:
        if d and os.path.isdir(d):
            hits = glob.glob(os.path.join(d, "snap-*", "current_run_mp.save"))
            if hits:
                save_files.extend(hits)
                break
    save_files.sort(key=lambda p: os.path.getmtime(p), reverse=True)
    save_files = save_files[:last_n]

    deck_sizes = []
    basic_counts = []
    avg_costs = []
    def_counts = []

    for sf in save_files:
        try:
            with open(sf, "r", encoding="utf-8", errors="replace") as fh:
                data = json.load(fh)
        except Exception:
            continue
        for pl in (data.get("players") or []):
            if not isinstance(pl, dict):
                continue
            cards = pl.get("deck") or pl.get("cards") or []
            if isinstance(cards, dict):
                cards = cards.get("cards") or []
            if not isinstance(cards, list) or not cards:
                continue
            d_sz = len(cards)
            basics = 0
            cost_sum = 0.0
            cost_cnt = 0
            non_basic_def = 0
            for c in cards:
                if not isinstance(c, dict):
                    continue
                cid = norm_token(c.get("id", ""))
                if cid == "STRIKE" or cid.startswith("STRIKE_") or cid == "DEFEND" or cid.startswith("DEFEND_"):
                    basics += 1
                elif cid in NON_BASIC_DEFENSE_HINTS or "BLOCK" in cid or "SHIELD" in cid or "DEFEND" in cid:
                    non_basic_def += 1
                ec = c.get("energy_cost")
                if isinstance(ec, (int, float)) and ec >= 0:
                    cost_sum += float(ec)
                    cost_cnt += 1
                elif cid in KNOWN_CARD_COSTS:
                    cost_sum += float(KNOWN_CARD_COSTS[cid])
                    cost_cnt += 1
                else:
                    cost_sum += 1.0
                    cost_cnt += 1
            deck_sizes.append(d_sz)
            basic_counts.append(basics)
            avg_costs.append(cost_sum / float(max(1, cost_cnt)))
            def_counts.append(non_basic_def)

    n_decks = len(deck_sizes)
    return {
        "snapshots": len(save_files),
        "decks": n_decks,
        "avg_deck_size": (sum(deck_sizes) / float(n_decks)) if n_decks else 0.0,
        "avg_basic_strike_defend": (sum(basic_counts) / float(n_decks)) if n_decks else 0.0,
        "avg_energy_cost": (sum(avg_costs) / float(n_decks)) if n_decks else 0.0,
        "avg_non_basic_defense": (sum(def_counts) / float(n_decks)) if n_decks else 0.0,
    }


def _fmt_static_nn(st, nn):
    if st is None and nn is None:
        return "—"
    s_txt = "{0:.1f}".format(st) if st is not None else "?"
    n_txt = "{0:+.1f}".format(nn) if nn is not None else "?"
    return "{0}/{1}".format(s_txt, n_txt)


def format_report(macro_stats, act2_vitals, last_n, min_picks=5, cards_zh=None, relics_zh=None):
    cards_zh = cards_zh or {}
    relics_zh = relics_zh or {}
    lines = []
    lines.append("# Macro Health Check (last={0}, analyzed_runs={1}, batch_avg_floor={2:.2f})".format(
        last_n, macro_stats["n_runs"], macro_stats["batch_avg_floor"]))
    lines.append("")
    lines.append("## (a) Top 15 Floor-Drag Cards (picks >= {0})".format(min_picks))
    if macro_stats["top_cards"]:
        lines.append("| Card | Picks | Pick Rate | Avg Floor | ΔFloor | AvgPickFloor | AvgDeckSize | Static/NN |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|---:|")
        for r in macro_stats["top_cards"]:
            dsz_str = "{0:.1f}".format(r["avg_deck_size"]) if r["avg_deck_size"] is not None else "—"
            lines.append("| {0} | {1} | {2:.1f}% | {3:.2f} | {4:+.2f} | {5:.2f} | {6} | {7} |".format(
                format_zhs_label(r["name"], cards_zh),
                r["picks"], r["pick_rate"], r["avg_floor"], r["delta"],
                r["avg_pick_floor"], dsz_str, _fmt_static_nn(r["avg_static"], r["avg_nn"]),
            ))
    else:
        lines.append("_No cards reached >= {0} picks in the analyzed window._".format(min_picks))

    lines.append("")
    lines.append("## (a2) Top 15 Floor-Drag Relics (picks >= {0})".format(min_picks))
    if macro_stats["top_relics"]:
        lines.append("| Relic | Picks | Pick Rate | Avg Floor | ΔFloor | AvgPickFloor | AvgDeckSize | Static/NN |")
        lines.append("|---|---:|---:|---:|---:|---:|---:|---:|")
        for r in macro_stats["top_relics"]:
            dsz_str = "{0:.1f}".format(r["avg_deck_size"]) if r["avg_deck_size"] is not None else "—"
            lines.append("| {0} | {1} | {2:.1f}% | {3:.2f} | {4:+.2f} | {5:.2f} | {6} | {7} |".format(
                format_zhs_label(r["name"], relics_zh),
                r["picks"], r["pick_rate"], r["avg_floor"], r["delta"],
                r["avg_pick_floor"], dsz_str, _fmt_static_nn(r["avg_static"], r["avg_nn"]),
            ))
    else:
        lines.append("_No relics reached >= {0} picks in the analyzed window._".format(min_picks))

    lines.append("")
    lines.append("## (b) Top 15 Most-Upgraded Cards at Campfire (total={0})".format(macro_stats["total_upgrades"]))
    if macro_stats["top_upgrades"]:
        lines.append("| Card | Smiths | Share % | Tier |")
        lines.append("|---|---:|---:|---|")
        for tok, cnt, share, tier in macro_stats["top_upgrades"]:
            lines.append("| {0} | {1} | {2:.1f}% | {3} |".format(
                format_zhs_label(tok, cards_zh), cnt, share, tier))
    else:
        lines.append("_No campfire upgrade records found in the analyzed window._")

    lines.append("")
    lines.append("## (c) Act 2 Entry Deck Vitals (snapshots={0}, player_decks={1}, runs={2})".format(
        act2_vitals["snapshots"], act2_vitals["decks"], macro_stats["n_runs"]))
    lines.append("- Mean Deck Size           : {0:.2f}".format(act2_vitals["avg_deck_size"]))
    lines.append("- Mean Basic Strike+Defend : {0:.2f}".format(act2_vitals["avg_basic_strike_defend"]))
    lines.append("- Mean Card Energy Cost    : {0:.2f}".format(act2_vitals["avg_energy_cost"]))
    lines.append("- Mean Non-Basic Defense   : {0:.2f}".format(act2_vitals["avg_non_basic_defense"]))
    lines.append("- Avg Shop Removals / Run  : {0:.2f}".format(macro_stats["avg_shop_removals"]))

    insp = macro_stats.get("inspected") or []
    if insp:
        lines.append("")
        lines.append("## (d) Item Attribution Drilldown (matches={0})".format(len(insp)))
        lines.append("| Run | Char (Slot) | Kind | Item | Floor | RunMaxFl | DeckSz | Static | NN (DS/CA) | Deck Tags / Relics |")
        lines.append("|---:|---|---|---|---:|---:|---:|---:|---:|---|")
        for it in insp:
            lbl = format_zhs_label(it["item"], relics_zh if "relic" in it["kind"] else cards_zh)
            dsz_s = "{0:.0f}".format(it["deck_size"]) if it["deck_size"] is not None else "—"
            st_s = "{0:.1f}".format(it["static_score"]) if it["static_score"] is not None else "—"
            if it["ds_delta"] is not None or it["ca_delta"] is not None:
                nn_s = "{0:+.1f} ({1:+.1f}/{2:+.1f})".format(
                    it["nn_score"] or 0.0, it["ds_delta"] or 0.0, it["ca_delta"] or 0.0)
            elif it["nn_score"] is not None:
                nn_s = "{0:+.1f}".format(it["nn_score"])
            else:
                nn_s = "—"
            lines.append("| #{0} | {1} ({2}) | {3} | {4} | {5} | {6} | {7} | {8} | {9} | {10} |".format(
                it["run_idx"], it["char"], it["player"], it["kind"], lbl,
                it["floor"], it["run_max_floor"], dsz_s, st_s, nn_s, it["tags"],
            ))
    return "\n".join(lines) + "\n"


def parse_args(argv):
    p = argparse.ArgumentParser(description="Generate 1-page Macro Health Check report from recent AI traces.")
    p.add_argument("--last", type=int, default=200, help="number of recent runs/snapshots to inspect (default 200)")
    p.add_argument("--logs-dir", default=DEFAULT_LOGS_DIR, help="SlayTheSpire2 logs directory")
    p.add_argument("--act2-snapshot-dir", default=None, help="optional override for Act2Snapshots dir")
    p.add_argument("--min-picks", type=int, default=5, help="minimum picks to include in floor-drag tables (default 5)")
    p.add_argument("--pck-path", default=DEFAULT_PCK_PATH, help="SlayTheSpire2.pck path for ZHS localization names")
    p.add_argument("--inspect-items", default="", help="comma-separated card/relic IDs for per-pick attribution drilldown")
    p.add_argument("--output", default=None, help="optional file path to save the Markdown report")
    return p.parse_args(argv)


def main(argv=None):
    args = parse_args(argv if argv is not None else sys.argv[1:])
    logs_dir = args.logs_dir or DEFAULT_LOGS_DIR
    inspect_list = [s.strip() for s in str(args.inspect_items or "").split(",") if s.strip()]
    cards_zh, relics_zh = load_zhs_localization(args.pck_path)
    headless_runs = read_headless_runs(logs_dir, args.last)
    macro_runs = parse_macro_runs(logs_dir, args.last)
    macro_stats = compute_macro_sections(
        macro_runs, headless_runs, min_picks=max(1, args.min_picks), inspect_items=inspect_list)
    act2_vitals = compute_act2_vitals(logs_dir, snapshot_dir_override=args.act2_snapshot_dir, last_n=args.last)
    report = format_report(
        macro_stats, act2_vitals, args.last,
        min_picks=max(1, args.min_picks), cards_zh=cards_zh, relics_zh=relics_zh,
    )
    print(report)
    if args.output:
        try:
            out_dir = os.path.dirname(args.output)
            if out_dir:
                os.makedirs(out_dir, exist_ok=True)
            with open(args.output, "w", encoding="utf-8") as fh:
                fh.write(report)
        except Exception as exc:
            print("[macro_health_check] warning: failed to write {0}: {1}".format(args.output, exc), file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
