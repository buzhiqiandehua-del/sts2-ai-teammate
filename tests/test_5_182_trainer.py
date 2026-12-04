# Directive #5.182 Task 3 — 1–4P co-op observer trace trainer test.
# Runs the real train_from_traces.main() against a synthetic 4-player trace with
# APPDATA / output paths redirected to a temp directory (never touches real saves).
import importlib.util
import json
import os
import sys
import tempfile

TRAINER = r"F:\dev\AiTeammate\scripts\rl_worker\train_from_traces.py"
spec = importlib.util.spec_from_file_location("train_from_traces_5182", TRAINER)
t = importlib.util.module_from_spec(spec)
spec.loader.exec_module(t)

failures = []


def check(cond, name):
    if cond:
        print("[PASS] " + name)
    else:
        failures.append(name)
        print("[FAIL] " + name)


# --- pure helpers ---
check(t.player_slot("P1") == 1 and t.player_slot("p2") == 2, "player_slot P1/P2")
check(t.player_slot("P3") == 3 and t.player_slot("P4") == 4, "player_slot P3/P4 independent")
check(t.player_slot("P7") == 1 and t.player_slot(None) == 1, "player_slot out-of-range/unknown defaults to P1")
rec4 = {
    "players": [
        {"slot": "P1", "character": "CHARACTER.IRONCLAD", "deck": ["CARD.STRIKE_IRONCLAD"], "hp": 60, "actor_control": "human_local"},
        {"slot": "P2", "character": "CHARACTER.SILENT", "deck": ["CARD.NEUTRALIZE"], "hp": 55},
        {"slot": "P3", "character": "CHARACTER.REGENT", "deck": ["CARD.VENERATE"], "hp": 48, "actor_control": "human_remote"},
        {"slot": "P4", "character": "CHARACTER.FOOL", "deck": ["CARD.NOCK"], "hp": 44},
    ]
}
slots = t.parse_player_slots(rec4)
check(sorted(slots.keys()) == [1, 2, 3, 4], "parse_player_slots returns P1..P4")
check(slots[3]["character"] == "REGENT" and slots[4]["character"] == "FOOL", "P3/P4 characters not folded into P2")
check(t.actor_control({"actor": "P3", "players": rec4["players"]}) == "human_remote", "actor_control resolves P3 remote human")
check(t.human_demo_weight({"actor_control": "human_local"}, True) == 2.0, "winning human trace weight 2.0")
check(t.human_demo_weight({"actor_control": "ai"}, True) == 1.0, "AI trace weight 1.0")
check(t.human_demo_weight({"actor_control": "human_local"}, False) == 1.0, "losing human trace weight 1.0")

# --- synthetic end-to-end run ---
tmp = tempfile.mkdtemp(prefix="sts2_5182_")
os.environ["APPDATA"] = tmp
bdir = os.path.join(tmp, "SlayTheSpire2", "logs", "BattleTraces")
mdir = os.path.join(tmp, "SlayTheSpire2", "logs", "MacroTraces")
os.makedirs(bdir)
os.makedirs(mdir)
out_learned = os.path.join(tmp, "learned_values.json")
out_policy = os.path.join(tmp, "dual_policy_latest.json")
t.LEARNED_VALUES_PATH = out_learned
t.RL_CHECKPOINT_PATH = out_policy

battle = [
    {"ev": "battle_start", "players": rec4["players"]},
    {"ev": "turn_start", "turn": 1},
    {"ev": "play_card", "turn": 1, "actor": "P3", "card": "CARD.VENERATE", "cost": 1, "tgt": -1},
    {"ev": "play_card", "turn": 1, "actor": "P4", "card": "CARD.NOCK", "cost": 1, "tgt": 0},
    {"ev": "use_potion", "turn": 1, "actor": "P1", "potion": "POTION.FRUIT_JUICE"},
    {"ev": "use_potion", "turn": 1, "actor": "P3", "potion": "POTION.STAR_POTION"},
    {"ev": "battle_end", "result": "win", "final_players": [{"hp": 60}, {"hp": 55}, {"hp": 52}, {"hp": 40}]},
]
macro = [
    {"decision_kind": "card_reward", "chosen": "CARD.VENERATE", "candidates": ["CARD.COMET"], "floor": 5, "act": 1,
     "p1_hp": 60, "p1_max_hp": 70, "p2_hp": 55, "p2_max_hp": 60, "actor_control": "human_remote", "actor": "P3", "players": rec4["players"]},
    {"decision_kind": "run_end", "chosen": "win", "floor": 12, "act": 1, "p1_hp": 60, "p1_max_hp": 70,
     "p2_hp": 55, "p2_max_hp": 60, "actor_control": "human_remote", "players": rec4["players"]},
]
with open(os.path.join(bdir, "battle-test5182.jsonl"), "w", encoding="utf-8") as f:
    for r in battle:
        f.write(json.dumps(r) + "\n")
with open(os.path.join(mdir, "macro-test5182.jsonl"), "w", encoding="utf-8") as f:
    for r in macro:
        f.write(json.dumps(r) + "\n")

try:
    t.main()
except Exception as e:
    failures.append("train_from_traces.main raised: %r" % e)
    print("[FAIL] train_from_traces.main raised: %r" % e)

if os.path.exists(out_learned):
    with open(out_learned, "r", encoding="utf-8") as f:
        data = json.load(f)
    cards = data.get("card_ema", {})
    check(any(k.startswith("3P:") for k in cards), "P3 decks get slot-tagged 3P: card keys")
    check(any(k.startswith("4P:") for k in cards), "P4 decks get slot-tagged 4P: card keys")
    check("3P:VENERATE" not in cards or cards.get("2P:VENERATE", {}).get("count", 0) == 0,
          "P3 VENERATE never collides with P2 bucket")
    check(any("REGENT" in k for k in data.get("potion_ema", {})), "P3 human context feeds potion EMA under REGENT")
else:
    check(False, "learned_values.json written to redirected path")

print("=== RESULT: %d failures ===" % len(failures))
sys.exit(1 if failures else 0)
