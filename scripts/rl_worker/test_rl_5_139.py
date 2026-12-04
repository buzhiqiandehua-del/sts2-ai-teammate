#!/usr/bin/env python3
"""#5.139 regression tests for event-choice RL keys (EV:{ID}:{IDX}[:{BUCKET}] + EVTAG).

Run:  python scripts/rl_worker/test_rl_5_139.py
"""

import json
import os
import shutil
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import train_from_traces as T

_passed = 0
_failed = 0


def check(cond, name, detail=""):
    global _passed, _failed
    if cond:
        _passed += 1
        print("[PASS] " + name)
    else:
        _failed += 1
        print("[FAIL] " + name + (" :: " + detail if detail else ""))


def test_dirty_keys():
    dirty = ["EVENT:0", "EVENT:1", "EVENT:12", "0", "1", "", "2:1", "EVENT", "EV:ONLYID"]
    clean = ["EV:ABYSSAL_BATHS:1", "EV:ABYSSAL_BATHS:1:LOW", "EV:THE_ARCHITECT:0:HIGH", "ABYSSAL_BATHS:2"]
    check(all(T.is_dirty_event_key(k) for k in dirty),
          "#5.139 EVENT:0/1/2 and bare numeric event keys are rejected",
          str([k for k in dirty if not T.is_dirty_event_key(k)]))
    check(all(not T.is_dirty_event_key(k) for k in clean),
          "#5.139 canonical EV:{ID}:{IDX}[:{BUCKET}] keys are accepted",
          str([k for k in clean if T.is_dirty_event_key(k)]))

    parsed = T.parse_event_choice("EV:ABYSSAL_BATHS:1", {"ev_sem": "leave"})
    check(parsed == ("ABYSSAL_BATHS", "1", "LEAVE"),
          "#5.139 parse_event_choice splits EV:{ID}:{IDX} + semantic tag", str(parsed))
    check(T.parse_event_choice("EVENT:0", {}) is None,
          "#5.139 parse_event_choice refuses the polluted EVENT:0 bucket")
    check(T.parse_event_choice("0", {}) is None,
          "#5.139 parse_event_choice refuses a bare option index")


def test_end_to_end():
    tmp = tempfile.mkdtemp(prefix="rl5139_")
    macro_dir = os.path.join(tmp, "SlayTheSpire2", "logs", "MacroTraces")
    os.makedirs(macro_dir, exist_ok=True)

    records = [
        {"ts": "2026-11-16T00:00:00Z", "floor": 4, "act": 0, "player": "P1", "decision_kind": "event_choice",
         "p1_hp": 12, "p1_max_hp": 80, "p2_hp": 14, "p2_max_hp": 70, "gold": 100,
         "candidates": ["EV:ABYSSAL_BATHS:0", "EV:ABYSSAL_BATHS:1"],
         "chosen": "EV:ABYSSAL_BATHS:1", "source": "situational_prior",
         "ev_id": "ABYSSAL_BATHS", "ev_idx": 1, "ev_sem": "LEAVE", "hp_bucket": "LOW"},
        {"ts": "2026-11-16T00:00:01Z", "floor": 5, "act": 0, "player": "P1", "decision_kind": "event_choice",
         "p1_hp": 40, "p1_max_hp": 80, "p2_hp": 38, "p2_max_hp": 70, "gold": 120,
         "candidates": ["EV:MORPHIC_GROVE:0", "EV:MORPHIC_GROVE:1"],
         "chosen": "EV:MORPHIC_GROVE:0", "source": "situational_prior",
         "ev_id": "MORPHIC_GROVE", "ev_idx": 0, "ev_sem": "RELIC", "hp_bucket": "MID"},
        # legacy pollution: must be ignored, never re-written
        {"ts": "2026-11-16T00:00:02Z", "floor": 6, "act": 0, "player": "P2", "decision_kind": "event_choice",
         "p1_hp": 55, "p1_max_hp": 80, "p2_hp": 50, "p2_max_hp": 70, "gold": 130,
         "candidates": ["0", "1"], "chosen": "0", "source": "fallback"},
        {"ts": "2026-11-16T00:00:03Z", "floor": 7, "act": 0, "player": "P1", "decision_kind": "map_route",
         "p1_hp": 55, "p1_max_hp": 80, "p2_hp": 50, "p2_max_hp": 70, "gold": 130,
         "candidates": ["Monster", "Elite"], "chosen": "Monster", "source": "macro_rl",
         "ready": True, "act_floor": 7},
        {"ts": "2026-11-16T00:00:04Z", "floor": 8, "act": 0, "player": "P1", "decision_kind": "run_end",
         "p1_hp": 0, "p1_max_hp": 80, "p2_hp": 0, "p2_max_hp": 70, "gold": 130,
         "candidates": [], "chosen": "win", "source": "run"},
    ]
    with open(os.path.join(macro_dir, "macro-test5139.jsonl"), "w", encoding="utf-8") as f:
        for r in records:
            f.write(json.dumps(r) + "\n")

    learned_path = os.path.join(tmp, "learned_values.json")
    # seed a polluted store from an older session
    with open(learned_path, "w", encoding="utf-8") as f:
        json.dump({
            "event_ema": {
                "EVENT:0": {"count": 900, "win_ema": 0.9, "hp_delta_ema": 0.0, "bonus_score": 14.0},
                "EVENT:2": {"count": 40, "win_ema": -0.9, "hp_delta_ema": 0.0, "bonus_score": -13.0},
            }
        }, f)

    old_appdata = os.environ.get("APPDATA")
    old_learned = T.LEARNED_VALUES_PATH
    old_ckpt = T.RL_CHECKPOINT_PATH
    try:
        os.environ["APPDATA"] = tmp
        T.LEARNED_VALUES_PATH = learned_path
        T.RL_CHECKPOINT_PATH = os.path.join(tmp, "dual_policy_latest.json")
        T.main()
    finally:
        os.environ["APPDATA"] = old_appdata if old_appdata is not None else ""
        T.LEARNED_VALUES_PATH = old_learned
        T.RL_CHECKPOINT_PATH = old_ckpt

    ok_json = False
    data = {}
    try:
        with open(learned_path, "r", encoding="utf-8-sig") as f:
            data = json.load(f)
        ok_json = True
    except Exception as ex:
        check(False, "#5.139 retrain wrote valid learned_values.json", str(ex))
    check(ok_json, "#5.139 retrain wrote valid learned_values.json")

    ev = data.get("event_ema", {})
    check("EVENT:0" not in ev and "EVENT:2" not in ev,
          "#5.139 polluted EVENT:0/EVENT:2 buckets are purged on retrain",
          str([k for k in ev.keys() if T.is_dirty_event_key(k)][:5]))
    check("EV:ABYSSAL_BATHS:1:LOW" in ev and "EV:ABYSSAL_BATHS:1" in ev,
          "#5.139 fine + concrete event keys written (EV:{ID}:{IDX}:{BUCKET} and EV:{ID}:{IDX})",
          str([k for k in ev.keys() if "ABYSSAL" in k]))
    check("EVTAG:LEAVE:LOW" in ev,
          "#5.139 semantic key EVTAG:{TAG}:{BUCKET} written",
          str([k for k in ev.keys() if k.startswith("EVTAG:")]))
    check("EV:MORPHIC_GROVE:0:MID" in ev,
          "#5.139 second event keeps its own identity (no cross-event bucket)",
          str([k for k in ev.keys() if "MORPHIC" in k]))
    bad = [k for k in ev.keys() if T.is_dirty_event_key(k)]
    check(not bad, "#5.139 no dirty event key survives in the trained store", str(bad[:5]))

    shutil.rmtree(tmp, ignore_errors=True)


def main():
    test_dirty_keys()
    test_end_to_end()
    print("SUMMARY: passed=%d failed=%d" % (_passed, _failed))
    return 0 if _failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
