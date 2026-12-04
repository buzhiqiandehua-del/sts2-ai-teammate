#!/usr/bin/env python3
"""#5.136 regression tests for the offline route/card RL trainer.

Run:  python scripts/rl_worker/test_rl_5_136.py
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


def test_route_attribution():
    # Low HP -> RestSite heals immediately, death happens two floors later in an unrelated elite.
    reward_rest, hp_loss_rest = T.compute_route_reward(
        "RestSite", 0.30, team_hp_now=60, next1_hp=130, died_next=False,
        cur_floor=5, max_floor=8, gold=100)
    check(reward_rest > 0.3 and hp_loss_rest == 0,
          "#5.136 RestSite judged on immediate heal (reward=%.3f hp_loss=%d)" % (reward_rest, hp_loss_rest))

    # Old 3-step attribution would have folded the later death into this node.
    old_hp_delta = 130
    old_r_macro = T.clamp(0.6 - (old_hp_delta / 35.0), -0.9, 0.9)
    old_bonus = T.clamp(8.0 * old_r_macro, -15.0, 15.0)
    check(old_bonus < -5.0 and reward_rest * 18.0 > 0,
          "#5.136 old 3-step rule would score %.2f while the new rule scores +%.2f" % (old_bonus, reward_rest * 18.0))

    # Elite that kills the team on the very next step must stay heavily negative.
    reward_elite_dead, _ = T.compute_route_reward(
        "Elite", 0.70, team_hp_now=130, next1_hp=0, died_next=True,
        cur_floor=7, max_floor=7, gold=100)
    check(reward_elite_dead <= -0.5,
          "#5.136 Elite death on next step stays heavily negative (%.3f)" % reward_elite_dead)

    # Poor shop: no gold-blind detour bonus.
    reward_shop_poor, _ = T.compute_route_reward(
        "Shop", 0.70, team_hp_now=100, next1_hp=100, died_next=False,
        cur_floor=5, max_floor=10, gold=40)
    reward_shop_rich, _ = T.compute_route_reward(
        "Shop", 0.70, team_hp_now=100, next1_hp=100, died_next=False,
        cur_floor=5, max_floor=10, gold=300)
    check(reward_shop_rich > reward_shop_poor,
          "#5.136 rich shop > poor shop (%.3f > %.3f)" % (reward_shop_rich, reward_shop_poor))


def test_key_tags():
    check(T.act_phase(3) == "EARLY" and T.act_phase(8) == "MID" and T.act_phase(14) == "LATE",
          "#5.136 act_phase EARLY/MID/LATE buckets")
    check(T.record_ready_tag({"ready": True}, 0.3) == "READY"
          and T.record_ready_tag({"ready": False}, 0.9) == "RAW"
          and T.record_ready_tag({"floor": 5, "gold": 200}, 0.7) == "READY"
          and T.record_ready_tag({"floor": 3, "gold": 40}, 0.7) == "RAW",
          "#5.136 record_ready_tag honours route_ctx then falls back to floor/gold/HP")
    recs = [
        {"act": 0, "decision_kind": "map_route"},
        {"act": 0, "decision_kind": "card_reward"},
        {"act": 0, "decision_kind": "map_route"},
    ]
    check(T.record_act_floor({"act_floor": 4}, recs, 2, 0) == 4
          and T.record_act_floor({}, recs, 2, 0) == 2,
          "#5.136 record_act_floor prefers act_floor and infers for legacy traces")


def test_end_to_end():
    tmp = tempfile.mkdtemp(prefix="rl5136_")
    macro_dir = os.path.join(tmp, "SlayTheSpire2", "logs", "MacroTraces")
    os.makedirs(macro_dir, exist_ok=True)
    records = [
        {"ts": "2026-11-15T00:00:00Z", "floor": 5, "act": 0, "player": "P1", "decision_kind": "map_route",
         "p1_hp": 30, "p1_max_hp": 80, "p2_hp": 30, "p2_max_hp": 70, "gold": 100,
         "candidates": ["RestSite", "Monster"], "chosen": "RestSite", "source": "macro_rl",
         "ready": False, "act_floor": 5},
        {"ts": "2026-11-15T00:00:01Z", "floor": 6, "act": 0, "player": "P1", "decision_kind": "rest_site",
         "p1_hp": 70, "p1_max_hp": 80, "p2_hp": 60, "p2_max_hp": 70, "gold": 100,
         "candidates": ["Heal", "Smith"], "chosen": "Heal", "source": "macro_rl",
         "ready": False, "act_floor": 6},
        {"ts": "2026-11-15T00:00:02Z", "floor": 6, "act": 0, "player": "P2", "decision_kind": "card_reward",
         "p1_hp": 70, "p1_max_hp": 80, "p2_hp": 60, "p2_max_hp": 70, "gold": 100,
         "candidates": ["CARD.CLUMSY", "CARD.DOUBT", "CARD.REGRET"], "chosen": "SKIP", "source": "skip"},
        {"ts": "2026-11-15T00:00:03Z", "floor": 7, "act": 0, "player": "P1", "decision_kind": "map_route",
         "p1_hp": 70, "p1_max_hp": 80, "p2_hp": 60, "p2_max_hp": 70, "gold": 100,
         "candidates": ["Elite", "Monster"], "chosen": "Elite", "source": "macro_rl",
         "ready": True, "act_floor": 7},
        {"ts": "2026-11-15T00:00:04Z", "floor": 8, "act": 0, "player": "P1", "decision_kind": "run_end",
         "p1_hp": 0, "p1_max_hp": 80, "p2_hp": 0, "p2_max_hp": 70, "gold": 100,
         "candidates": [], "chosen": "lose", "source": "run"},
    ]
    with open(os.path.join(macro_dir, "macro-test5136.jsonl"), "w", encoding="utf-8") as f:
        for r in records:
            f.write(json.dumps(r) + "\n")

    learned_path = os.path.join(tmp, "learned_values.json")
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
        check(False, "#5.136 retrain wrote valid learned_values.json", str(ex))
    check(ok_json, "#5.136 retrain wrote valid learned_values.json")

    route = data.get("route_ema", {})
    fine = route.get("ACT0:LOW:RAW:EARLY:RestSite", {})
    mid = route.get("ACT0:LOW:RestSite", {})
    legacy = route.get("LOW:RestSite", {})
    check(bool(fine) and bool(mid) and bool(legacy),
          "#5.136 multi-granularity route keys written (fine/mid/legacy)",
          "fine=%s mid=%s legacy=%s" % (bool(fine), bool(mid), bool(legacy)))
    check(float(fine.get("bonus_score", 0.0)) > 0 and float(mid.get("bonus_score", 0.0)) > 0,
          "#5.136 ACT0:LOW:RestSite no longer traps at a large negative value (fine=%.2f mid=%.2f)"
          % (float(fine.get("bonus_score", 0.0)), float(mid.get("bonus_score", 0.0))))
    check(abs(float(fine.get("bonus_score", 0.0)) - float(mid.get("bonus_score", 0.0))) < 1e-6,
          "#5.136 fine/mid/legacy keys share the same attribution")

    elite = route.get("ACT0:HIGH:READY:MID:Elite", {})
    check(bool(elite) and float(elite.get("bonus_score", 0.0)) <= -2.0,
          "#5.136 elite that wiped the team is learned as negative (%.2f)" % float(elite.get("bonus_score", 0.0)))

    skip = data.get("card_ema", {}).get("CARD:SKIP", {})
    check(bool(skip) and float(skip.get("bonus_score", 0.0)) > 0.0,
          "#5.136 CARD:SKIP receives a positive signal when skipping junk (%.3f)" % float(skip.get("bonus_score", 0.0)))

    shutil.rmtree(tmp, ignore_errors=True)


def main():
    test_route_attribution()
    test_key_tags()
    test_end_to_end()
    print("SUMMARY: passed=%d failed=%d" % (_passed, _failed))
    return 0 if _failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
