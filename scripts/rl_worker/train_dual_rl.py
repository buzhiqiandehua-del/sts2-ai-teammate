#!/usr/bin/env python3
"""
Cooperative Policy Gradient (REINFORCE + EMA Baseline) Trainer for DualCombatEnv.
Directive #5.110: Pure Python stdlib + Sts2EnvClient (no PyTorch/NumPy required).
"""

import argparse
import json
import math
import os
import random
import sys
import time

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)

from sts2_env_client import SimWorkerError, Sts2EnvClient  # noqa: E402

FEATURE_NAMES = [
    "bias",
    "is_play_card",
    "is_use_potion",
    "is_end_turn",
    "is_p1",
    "is_p2",
    "energy_cost_norm",
    "actor_energy_norm",
    "actor_hp_ratio",
    "actor_block_norm",
    "total_incoming_dmg_norm",
    "target_hp_ratio",
    "target_is_lowest_hp",
    "hand_size_norm",
    "end_turn_when_playable",
    "play_attack_hint",
    "teammate_hp_ratio",
    "teammate_block_norm",
    "team_lethal_possible",
    "target_has_vulnerable",
    "enemy_is_weak",
    "is_coop_support_card",
]


def extract_features(obs, action, has_playable_card):
    kind = action.get("kind", "end_turn")
    actor_idx = int(action.get("actor", obs.get("active_actor", 0)))
    target_idx = int(action.get("target_enemy_index", -1))
    energy_cost = float(action.get("energy_cost", 0))

    players = obs.get("players", [])
    actor_p = None
    for p in players:
        if int(p.get("idx", -1)) == actor_idx:
            actor_p = p
            break
    if actor_p is None and players:
        actor_p = players[0]

    mate_p = None
    for p in players:
        if p is not actor_p:
            mate_p = p
            break

    actor_hp = float(actor_p.get("hp", 0)) if actor_p else 0.0
    actor_max_hp = float(max(1, actor_p.get("max_hp", 1))) if actor_p else 1.0
    actor_block = float(actor_p.get("block", 0)) if actor_p else 0.0
    actor_energy = float(actor_p.get("energy", 0)) if actor_p else 0.0
    hand_size = float(len(actor_p.get("hand", []))) if actor_p else 0.0

    mate_hp = float(mate_p.get("hp", actor_hp)) if mate_p else actor_hp
    mate_max_hp = float(max(1, mate_p.get("max_hp", actor_max_hp))) if mate_p else actor_max_hp
    mate_block = float(mate_p.get("block", 0)) if mate_p else 0.0
    mate_energy = float(mate_p.get("energy", 0)) if mate_p else 0.0

    enemies = obs.get("enemies", [])
    alive_enemies = [e for e in enemies if e.get("alive", False) and int(e.get("hp", 0)) > 0]
    total_incoming = 0.0
    min_enemy_hp = None
    min_enemy_idx = -1
    avg_enemy_hp_ratio = 0.0
    for e in alive_enemies:
        ehp = float(e.get("hp", 0))
        emax = float(max(1, e.get("max_hp", 1)))
        avg_enemy_hp_ratio += ehp / emax
        dmg = float(e.get("intent_dmg", 0))
        hits = float(max(1, e.get("intent_hits", 1))) if dmg > 0 else 0.0
        total_incoming += dmg * hits
        eidx = int(e.get("idx", -1))
        if min_enemy_hp is None or ehp < min_enemy_hp:
            min_enemy_hp = ehp
            min_enemy_idx = eidx
    if alive_enemies:
        avg_enemy_hp_ratio /= float(len(alive_enemies))

    target_hp_ratio = avg_enemy_hp_ratio
    target_is_lowest = 0.0
    team_lethal = 0.0
    target_has_vuln = 0.0
    enemy_is_weak = 0.0
    team_est_dmg = max(6.0, (actor_energy + mate_energy) * 6.0)
    if target_idx >= 0:
        for e in alive_enemies:
            if int(e.get("idx", -1)) == target_idx:
                ehp = float(e.get("hp", 0))
                eblk = float(e.get("block", 0))
                target_hp_ratio = ehp / float(max(1, e.get("max_hp", 1)))
                if target_idx == min_enemy_idx:
                    target_is_lowest = 1.0
                if (ehp + eblk) <= team_est_dmg:
                    team_lethal = 1.0
                for pw in e.get("powers", []):
                    ps = str(pw).upper()
                    if "VULNERABLE" in ps:
                        target_has_vuln = 1.0
                    if "WEAK" in ps:
                        enemy_is_weak = 1.0
                break
    else:
        for e in alive_enemies:
            for pw in e.get("powers", []):
                if "WEAK" in str(pw).upper():
                    enemy_is_weak = 1.0

    card_name = str(action.get("card", "")).upper()
    is_coop_support = 1.0 if (kind == "play_card" and any(k in card_name for k in ("BELIEVE", "COORDINATE", "RALLY", "HUDDLE", "ALLY"))) else 0.0

    return [
        1.0,
        1.0 if kind == "play_card" else 0.0,
        1.0 if kind == "use_potion" else 0.0,
        1.0 if kind == "end_turn" else 0.0,
        1.0 if actor_idx == 0 else 0.0,
        1.0 if actor_idx == 1 else 0.0,
        min(max(energy_cost, 0.0), 5.0) / 5.0 if kind == "play_card" else 0.0,
        min(max(actor_energy, 0.0), 6.0) / 6.0,
        min(max(actor_hp / actor_max_hp, 0.0), 1.0),
        min(max(actor_block, 0.0), 30.0) / 30.0,
        min(max(total_incoming, 0.0), 60.0) / 60.0,
        min(max(target_hp_ratio, 0.0), 1.0),
        target_is_lowest,
        min(max(hand_size, 0.0), 10.0) / 10.0,
        1.0 if (kind == "end_turn" and has_playable_card) else 0.0,
        1.0 if (kind == "play_card" and target_idx >= 0) else 0.0,
        min(max(mate_hp / mate_max_hp, 0.0), 1.0),
        min(max(mate_block, 0.0), 30.0) / 30.0,
        team_lethal,
        target_has_vuln,
        enemy_is_weak,
        is_coop_support,
    ]


def dot(w, x):
    return sum(wi * xi for wi, xi in zip(w, x))


def softmax(logits):
    if not logits:
        return []
    m = max(logits)
    exps = [math.exp(max(-30.0, min(30.0, z - m))) for z in logits]
    s = sum(exps)
    if s <= 0.0:
        return [1.0 / len(logits)] * len(logits)
    return [e / s for e in exps]


def sample_categorical(probs, rng):
    r = rng.random()
    acc = 0.0
    for idx, p in enumerate(probs):
        acc += p
        if r <= acc:
            return idx
    return len(probs) - 1


def build_action_features(obs, legal_actions):
    has_playable = any(a.get("kind") == "play_card" for a in legal_actions)
    return [extract_features(obs, a, has_playable) for a in legal_actions]


def _sum_hp(entities):
    return sum(max(0, int(e.get("hp", 0))) for e in entities)


def run_episode(client, root_id, weights, rng, max_steps=120, greedy=False):
    forked = client.fork(root_id)
    env_id = forked["env_id"]
    obs = forked.get("obs") or forked.get("state", {})
    legal = forked.get("legal_actions", [])
    done = bool(forked.get("done", False))
    term_status = obs.get("terminal_status", "Ongoing")
    round_num = int(forked.get("round_number", 1))

    trajectory = []
    steps = 0
    total_reward = 0.0

    try:
        while not done and steps < max_steps:
            if not legal:
                break
            feats_list = build_action_features(obs, legal)
            logits = [dot(weights, f) for f in feats_list]
            probs = softmax(logits)
            if greedy:
                chosen_idx = max(range(len(logits)), key=lambda i: logits[i])
            else:
                chosen_idx = sample_categorical(probs, rng)

            action = legal[chosen_idx]
            prev_enemy_hp = _sum_hp(obs.get("enemies", []))
            prev_player_hp = _sum_hp(obs.get("players", []))
            try:
                step_res = client.step(
                    env_id,
                    actor=int(action.get("actor", obs.get("active_actor", 0))),
                    action_type=action.get("kind", "end_turn"),
                    hand_index=int(action.get("hand_index", -1)),
                    potion_index=int(action.get("potion_slot", -1)),
                    target_index=int(action.get("target_enemy_index", -1)),
                )
            except SimWorkerError as swe:
                print(f"[train_dual_rl] WARN step SimWorkerError: {swe}")
                term_status = "SimError"
                break

            env_r = float(step_res.get("reward", 0.0))
            done = bool(step_res.get("done", False))
            term_status = step_res.get("terminal_status", term_status)
            round_num = int(step_res.get("round_number", round_num))
            obs = step_res.get("obs") or step_res.get("state", obs)
            legal = step_res.get("legal_actions", [])

            cur_enemy_hp = _sum_hp(obs.get("enemies", []))
            cur_player_hp = _sum_hp(obs.get("players", []))
            shaped_r = env_r + (prev_enemy_hp - cur_enemy_hp) * 0.05 + (cur_player_hp - prev_player_hp) * 0.10
            if done:
                if term_status == "Victory":
                    shaped_r += 2.0
                elif term_status == "Defeat":
                    shaped_r -= 2.0

            trajectory.append((feats_list, probs, chosen_idx, shaped_r))
            total_reward += shaped_r
            steps += 1
    finally:
        try:
            client.close(env_id)
        except Exception:
            pass

    players = obs.get("players", [])
    enemies = obs.get("enemies", [])
    p1_hp = int(players[0].get("hp", 0)) if len(players) > 0 else 0
    p2_hp = int(players[1].get("hp", 0)) if len(players) > 1 else 0
    enemies_alive = sum(1 for e in enemies if e.get("alive", False) and int(e.get("hp", 0)) > 0)

    return {
        "trajectory": trajectory,
        "steps": steps,
        "return": total_reward,
        "terminal_status": term_status,
        "rounds": round_num,
        "p1_hp": p1_hp,
        "p2_hp": p2_hp,
        "enemies_alive": enemies_alive,
    }


def reinforce_update(weights, trajectory, lr, gamma, baseline):
    if not trajectory:
        return baseline
    n = len(trajectory)
    returns = [0.0] * n
    g = 0.0
    for t in range(n - 1, -1, -1):
        g = trajectory[t][3] + gamma * g
        returns[t] = g

    dim = len(weights)
    grad = [0.0] * dim
    for t in range(n):
        feats_list, probs, chosen_idx, _ = trajectory[t]
        adv = returns[t] - baseline
        chosen_feat = feats_list[chosen_idx]
        expected_feat = [0.0] * dim
        for a_idx, p in enumerate(probs):
            f = feats_list[a_idx]
            for d in range(dim):
                expected_feat[d] += p * f[d]
        for d in range(dim):
            grad[d] += adv * (chosen_feat[d] - expected_feat[d])

    scale = 1.0 / float(max(1, n))
    for d in range(dim):
        g_clipped = max(-1.0, min(1.0, grad[d] * scale))
        weights[d] += lr * g_clipped

    new_baseline = 0.9 * baseline + 0.1 * returns[0]
    return new_baseline


def main():
    parser = argparse.ArgumentParser(description="Cooperative Policy Gradient RL Trainer for DualCombatEnv")
    parser.add_argument("--url", default="http://127.0.0.1:18765")
    parser.add_argument("--episodes", type=int, default=60)
    parser.add_argument("--lr", type=float, default=0.02)
    parser.add_argument("--gamma", type=float, default=0.98)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--max-steps", type=int, default=120)
    parser.add_argument("--save-model", default="scratch/rl_worker/checkpoints/dual_policy_5_110.json")
    parser.add_argument("--metrics-jsonl", default="scratch/rl_worker/train_metrics_5_110.jsonl")
    parser.add_argument("--eval-episodes", type=int, default=10)
    args = parser.parse_args()

    rng = random.Random(args.seed)
    client = Sts2EnvClient(args.url)
    health = client.health()
    print(f"[train_dual_rl] health={health}")

    attached = client.attach_live(max_rounds=50)
    root_id = attached["env_id"]
    print(f"[train_dual_rl] attached root_id={root_id} round={attached.get('round_number')} actor={attached.get('active_actor')}")

    # Initialize weights with mild sensible priors (avoid pure end-turn collapse at ep 0)
    weights = [0.0] * len(FEATURE_NAMES)
    weights[FEATURE_NAMES.index("is_play_card")] = 0.5
    weights[FEATURE_NAMES.index("end_turn_when_playable")] = -0.5

    baseline = 0.0
    metrics_dir = os.path.dirname(os.path.abspath(args.metrics_jsonl))
    if metrics_dir and not os.path.exists(metrics_dir):
        os.makedirs(metrics_dir, exist_ok=True)
    model_dir = os.path.dirname(os.path.abspath(args.save_model))
    if model_dir and not os.path.exists(model_dir):
        os.makedirs(model_dir, exist_ok=True)

    t0 = time.time()
    wins = 0
    try:
        with open(args.metrics_jsonl, "w", encoding="utf-8") as mf:
            for ep in range(1, args.episodes + 1):
                res = run_episode(client, root_id, weights, rng, max_steps=args.max_steps, greedy=False)
                baseline = reinforce_update(weights, res["trajectory"], args.lr, args.gamma, baseline)
                if res["terminal_status"] == "Victory":
                    wins += 1
                rec = {
                    "episode": ep,
                    "steps": res["steps"],
                    "return": round(res["return"], 4),
                    "terminal_status": res["terminal_status"],
                    "rounds": res["rounds"],
                    "baseline": round(baseline, 4),
                    "p1_hp": res["p1_hp"],
                    "p2_hp": res["p2_hp"],
                    "enemies_alive": res["enemies_alive"],
                }
                mf.write(json.dumps(rec, ensure_ascii=False) + "\n")
                if ep == 1 or ep % 10 == 0 or ep == args.episodes:
                    print(
                        f"[train_dual_rl] ep={ep}/{args.episodes} steps={res['steps']} "
                        f"return={res['return']:.3f} status={res['terminal_status']} "
                        f"baseline={baseline:.3f} win_rate={wins/ep:.2f}"
                    )

        eval_wins = 0
        eval_returns = []
        for _ in range(args.eval_episodes):
            eres = run_episode(client, root_id, weights, rng, max_steps=args.max_steps, greedy=True)
            eval_returns.append(eres["return"])
            if eres["terminal_status"] == "Victory":
                eval_wins += 1

        eval_win_rate = float(eval_wins) / float(max(1, args.eval_episodes))
        eval_avg_return = sum(eval_returns) / float(max(1, len(eval_returns)))
        elapsed = time.time() - t0

        ckpt = {
            "version": "5.119",
            "algorithm": "REINFORCE+EMA",
            "episodes": args.episodes,
            "eval_episodes": args.eval_episodes,
            "lr": args.lr,
            "gamma": args.gamma,
            "seed": args.seed,
            "elapsed_sec": round(elapsed, 2),
            "train_wins": wins,
            "eval_win_rate": round(eval_win_rate, 4),
            "eval_avg_return": round(eval_avg_return, 4),
            "feature_names": FEATURE_NAMES,
            "weights": [round(w, 6) for w in weights],
        }
        with open(args.save_model, "w", encoding="utf-8") as cf:
            json.dump(ckpt, cf, indent=2, ensure_ascii=False)

        print(
            f"[train_dual_rl] DONE elapsed={elapsed:.1f}s eval_win_rate={eval_win_rate:.2f} "
            f"eval_avg_return={eval_avg_return:.3f} saved={args.save_model}"
        )
    finally:
        try:
            client.close(root_id)
        except Exception:
            pass


if __name__ == "__main__":
    main()
