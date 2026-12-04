#!/usr/bin/env python3
"""Directive #5.185 Python-side acceptance tests for train_from_traces.py."""

import importlib.util
import math
import os
import random
import sys

REPO = r"F:\dev\AiTeammate"
TRAINER = os.path.join(REPO, "scripts", "rl_worker", "train_from_traces.py")

spec = importlib.util.spec_from_file_location("train_from_traces_5185", TRAINER)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

passed = 0
failed = 0


def check(cond, name):
    global passed, failed
    if cond:
        passed += 1
        print("[PASS] " + name)
    else:
        failed += 1
        print("[FAIL] " + name)


print("=== 5.185 legacy JSON repair ===")
legacy = '{"ev":"use_potion","turn":5,"actor":"P1","potion":"POTION.HEART_OF_IRON","slot":0,"tgt":-1"party_size":2}'
obj, repaired = mod.repair_legacy_json_line(legacy)
check(repaired and obj is not None, "legacy use_potion missing-comma line repaired")
check(obj is not None and obj.get("tgt") == -1 and obj.get("party_size") == 2,
      "repaired line parses tgt and party_size as numbers")
clean = '{"ev":"play_card","turn":1,"tgt":0}'
obj2, repaired2 = mod.repair_legacy_json_line(clean)
check(not repaired2 and obj2 is not None and obj2.get("tgt") == 0,
      "already-valid line parses without repair")
garbage, repaired3 = mod.repair_legacy_json_line('{"ev": broken')
check(garbage is None and not repaired3, "unrelated corrupt line is still dropped")

print("=== 5.185 incoming/60 feature liveness ===")
new_trace_enemies = [{"intent_dmg": 7.5, "intent_hits": 2, "intent_total_dmg": 15.0}]
new_incoming = mod.compute_incoming(new_trace_enemies, None, 70, 0)
check(abs(new_incoming - 15.0) < 1e-9, "new trace prefers intent_total_dmg")
check(new_incoming / 60.0 > 0.0, "10:incoming/60 alive on new intent_total_dmg traces")
hits_only = mod.compute_incoming([{"intent_dmg": 6.0, "intent_hits": 3}], None, 70, 0)
check(abs(hits_only - 18.0) < 1e-9, "legacy intent_dmg uses intent_hits multiplier")
legacy_incoming = mod.compute_incoming([{"intent": "Attack:0"}], 0.5, 70, 3)
check(abs(legacy_incoming - 17.0) < 1e-9, "legacy blocked_needed_ratio reconstructs incoming")
check(legacy_incoming / 60.0 > 0.0, "10:incoming/60 alive on legacy traces")

print("=== 5.185 symmetric update + L2 decay ===")
weights = [1.576, 1.576, -0.066, 1.771, 1.879, 1.68, 1.943, 1.78, 1.882, 0.144, 0.0,
           1.664, 1.813, 1.883, 0.227, 1.957, 1.898, 1.819, 1.915, 1.974, 1.663, 0.277]
rng = random.Random(5185)
for battle in range(200):
    weights = mod.apply_battle_decay(weights)
    sign = 1.0 if battle % 2 == 0 else -1.0
    for _ in range(35):
        feat = [1.0] + [float(rng.randint(0, 1)) for _ in range(21)]
        adv = sign * rng.uniform(0.2, 1.0)
        deltas = mod.symmetric_step_delta(adv, feat)
        for i in range(22):
            weights[i] = mod.clamp(weights[i] + deltas[i], -2.0, 2.0)
max_abs = max(abs(w) for w in weights)
check(max_abs < 1.90, "200 mixed battles de-saturate weights (max|w|=%.4f)" % max_abs)
check(not any(isinstance(w, float) and math.isnan(w) for w in weights), "no NaN weights")

print("=== 5.185 action entropy ===")
h = mod.action_entropy({"play_card": 6784, "use_potion": 144, "end_turn": 1809})
check(h > 0.5 and h <= math.log2(3) + 1e-9, "3-action Shannon H in (0.5, log2 3]")
check(mod.action_entropy({}) == 0.0, "zero-action entropy is 0")

print("RESULT pass=%d fail=%d" % (passed, failed))
sys.exit(0 if failed == 0 else 1)
