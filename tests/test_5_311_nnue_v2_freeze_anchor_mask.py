#!/usr/bin/env python3
"""Unit tests for NNUE v2 legacy backbone protection, L2 anchor, and feature masking."""

from __future__ import annotations

import hashlib
import json
import math
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
RL_DIR = REPO / "scripts" / "rl_worker"
if str(RL_DIR) not in sys.path:
    sys.path.insert(0, str(RL_DIR))

import train_nnue_value as tnv  # noqa: E402

NNUE_SCRIPT = RL_DIR / "train_nnue_value.py"
FROZEN_NNUE = REPO / "mod" / "nnue_value_weights.json"
FROZEN_CA = REPO / "mod" / "combat_cross_attn_weights.json"
FROZEN_CARDS = REPO / "mod" / "card_scores.json"
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"
PY_EXE = sys.executable

_pass = 0
_fail = 0


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


def run_nnue(args: list[str]) -> subprocess.CompletedProcess:
    env = os.environ.copy()
    env["PYTHONHASHSEED"] = "0"
    return subprocess.run(
        [PY_EXE, str(NNUE_SCRIPT)] + args,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        env=env,
    )


def write_synthetic_battles(primary_dir: Path, extra_dir: Path) -> None:
    """Create deterministic 4P primary battles + 1P/2P extra anchor battles."""
    primary_dir.mkdir(parents=True, exist_ok=True)
    extra_dir.mkdir(parents=True, exist_ok=True)

    # 12 primary 4P battles where f[48], f[49], f[53] correlate with win/lose,
    # and spectator features f[50,51,52,54,55] also vary spuriously.
    for bi in range(12):
        is_win = (bi % 2 == 0)
        bid = f"prim_4p_{bi:02d}"
        players_start = [
            {"actor": f"P{k+1}", "character": c, "hp": 70 if is_win else 50, "max_hp": 80, "deck": ["STRIKE_IRONCLAD", "BASH"]}
            for k, c in enumerate(["CHARACTER.IRONCLAD", "CHARACTER.SILENT", "CHARACTER.DEFECT", "CHARACTER.NECROBINDER"])
        ]
        final_players = [{"actor": f"P{k+1}", "hp": 65 if is_win else 0, "max_hp": 80} for k in range(4)]
        events = [
            {
                "ev": "battle_start",
                "battle_id": bid,
                "room_type": "monster",
                "players": players_start,
                "enemies": [{"id": "MONSTER.BYGONE_EFFIGY", "hp": 90, "max_hp": 90}],
            }
        ]
        for turn in (1, 2):
            p_states = []
            for k in range(4):
                p_states.append({
                    "actor": f"P{k+1}",
                    "hp": (70 - turn * 2) if is_win else (30 - turn * 8),
                    "max_hp": 80,
                    "block": 14 if is_win else 2,
                    "energy": 0,
                    "max_energy": 3,
                    "ended_turn": (k > 1) if is_win else False,
                    "net_incoming_dmg": 0 if is_win else 45,
                    "hand": ["BASH(Attack,Dmg=8)", "STRIKE_IRONCLAD(Attack,Dmg=6)"],
                    "draw_n": 5,
                    "disc_n": 3,
                    "osty_hp": 25 if k == 3 else 0,
                    "powers": [{"id": "STRENGTH_POWER", "amount": 2 if is_win else 0}],
                })
            events.append({
                "ev": "turn_end_state",
                "turn": turn,
                "actor": "P1",
                "actor_control": "human_local" if is_win else "ai_p2",
                "party_size": 4,
                "act": 2,
                "players": p_states,
                "enemies": [{
                    "id": "MONSTER.BYGONE_EFFIGY",
                    "hp": (25 if is_win else 75) - turn * 5,
                    "max_hp": 90,
                    "block": 0,
                    "intent_total_dmg": 6 if is_win else 26,
                    "intent_hits": 1,
                    "powers": [{"id": "VULNERABLE_POWER", "amount": 2}] if is_win else [],
                }],
                "ally_max_net_incoming_dmg": 2 if is_win else 48,
                "ally_lethal_threat_any": 0 if is_win else 1,
                "unended_allies": 1 if is_win else 3,
                "ally_mean_hp_ratio": 0.85 if is_win else 0.30,
                "ally_mean_block": 14.0 if is_win else 2.0,
                "team_block_synergy_active": 1 if is_win else 0,
            })
        events.append({
            "ev": "battle_end",
            "result": "win" if is_win else "lose",
            "turns": 2,
            "final_players": final_players,
        })
        (primary_dir / f"battle-{bid}.jsonl").write_text(
            "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8"
        )

    # 10 extra historical 1P/2P anchor battles
    for bi in range(10):
        is_win = (bi % 2 == 0)
        psize = 1 if bi % 2 == 0 else 2
        bid = f"extra_hist_{bi:02d}"
        chars = ["CHARACTER.IRONCLAD", "CHARACTER.SILENT"][:psize]
        players_start = [
            {"actor": f"P{k+1}", "character": chars[k], "hp": 72 if is_win else 50, "max_hp": 80, "deck": ["STRIKE_IRONCLAD"]}
            for k in range(psize)
        ]
        final_players = [{"actor": f"P{k+1}", "hp": 68 if is_win else 0, "max_hp": 80} for k in range(psize)]
        events = [
            {
                "ev": "battle_start",
                "battle_id": bid,
                "room_type": "monster",
                "players": players_start,
                "enemies": [{"id": "MONSTER.JAW_WORM", "hp": 44, "max_hp": 44}],
            },
            {
                "ev": "turn_end_state",
                "turn": 1,
                "actor": "P1",
                "actor_control": "human_local" if is_win else "ai_p2",
                "party_size": psize,
                "act": 1,
                "players": [
                    {
                        "actor": f"P{k+1}",
                        "hp": 70 if is_win else 20,
                        "max_hp": 80,
                        "block": 12 if is_win else 0,
                        "energy": 0,
                        "max_energy": 3,
                        "hand": ["STRIKE_IRONCLAD"],
                        "draw_n": 5,
                        "disc_n": 3,
                        "powers": [{"id": "STRENGTH_POWER", "amount": 2 if is_win else 0}],
                    }
                    for k in range(psize)
                ],
                "enemies": [{
                    "id": "MONSTER.JAW_WORM",
                    "hp": 14 if is_win else 40,
                    "max_hp": 44,
                    "block": 0,
                    "intent_total_dmg": 6 if is_win else 22,
                    "intent_hits": 1,
                    "powers": [],
                }],
            },
            {
                "ev": "battle_end",
                "result": "win" if is_win else "lose",
                "turns": 1,
                "final_players": final_players,
            },
        ]
        (extra_dir / f"battle-{bid}.jsonl").write_text(
            "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8"
        )


def verify_csharp_contract(v2a_path: Path, v2b_path: Path, tmp_root: Path) -> None:
    """Compile a minimal C# test verifying C# loader accepts v2a/v2b and matches Python bit-for-bit on solo."""
    if not (os.path.isfile(CSC) and os.path.isfile(DOTNET) and STS2_DIR.is_dir()):
        print("[SKIP] C# contract check skipped (CSC/DOTNET/STS2_DIR unavailable)")
        return

    cs_src = tmp_root / "Test5311NnueContract.cs"
    exe_path = tmp_root / "Test5311NnueContract.exe"
    cs_code = r"""
using System;
using System.IO;
using System.Globalization;
using AiTeammate;

public static class Test5311NnueContract
{
    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("FAIL: " + msg);
        Console.WriteLine("[C# PASS] " + msg);
    }

    public static int Main(string[] args)
    {
        string v1Path = args[0];
        string v2aPath = args[1];
        string v2bPath = args[2];

        Check(CombatNnueEvaluator5_193.LoadFromPath(v1Path, true), "Load frozen v1");
        float[] soloRaw = new float[56];
        for (int i = 0; i < 48; i++) soloRaw[i] = 0.25f * ((i % 5) - 1);
        for (int i = 48; i < 56; i++) soloRaw[i] = 0.0f;
        double v1Out;
        Check(CombatNnueEvaluator5_193.ForwardRaw(soloRaw, out v1Out), "ForwardRaw v1");

        Check(CombatNnueEvaluator5_193.LoadFromPath(v2aPath, true), "Load v2a_frozen");
        double v2aSoloOut;
        Check(CombatNnueEvaluator5_193.ForwardRaw(soloRaw, out v2aSoloOut), "ForwardRaw v2a solo");
        double soloDiff = Math.Abs(v1Out - v2aSoloOut);
        Check(soloDiff == 0.0, "v2a_frozen solo output bit-identical to v1 (diff=" + soloDiff.ToString("E3", CultureInfo.InvariantCulture) + ")");

        // Masked features (50,51,52,54,55) injected with extreme noise must have zero effect on v2a
        float[] maskedNoise = (float[])soloRaw.Clone();
        maskedNoise[50] = 1.0f; maskedNoise[51] = 0.99f; maskedNoise[52] = 2.5f;
        maskedNoise[54] = 1.0f; maskedNoise[55] = 1.0f;
        double v2aMaskedNoiseOut;
        Check(CombatNnueEvaluator5_193.ForwardRaw(maskedNoise, out v2aMaskedNoiseOut), "ForwardRaw v2a masked noise");
        Check(Math.Abs(v2aMaskedNoiseOut - v2aSoloOut) == 0.0, "Masked features f[50,51,52,54,55] have 0.0 effect in C#");

        Check(CombatNnueEvaluator5_193.LoadFromPath(v2bPath, true), "Load v2b_anchor");
        double v2bOut;
        Check(CombatNnueEvaluator5_193.ForwardRaw(soloRaw, out v2bOut), "ForwardRaw v2b");
        Check(!double.IsNaN(v2bOut) && !double.IsInfinity(v2bOut), "v2b output finite");
        double v2bNoiseOut;
        Check(CombatNnueEvaluator5_193.ForwardRaw(maskedNoise, out v2bNoiseOut), "ForwardRaw v2b masked noise");
        Check(Math.Abs(v2bNoiseOut - v2bOut) == 0.0, "v2b masked features have 0.0 effect in C#");

        return 0;
    }
}
"""
    cs_src.write_text(cs_code, encoding="utf-8")
    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
        "GodotSharp.dll", "sts2.dll",
    ]
    cmd = [
        CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
        "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
        f"/out:{exe_path}",
        f"/r:{REPO / 'mod' / 'AiTeammate.dll'}",
    ]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            cmd.append(f"/r:{rp}")
    cmd.append(str(cs_src))
    comp = subprocess.run(
        cmd,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    check(comp.returncode == 0, f"C# Test5311NnueContract compiled (rc={comp.returncode})")
    if comp.returncode != 0:
        print(comp.stdout, comp.stderr)
        return

    runtimecfg = tmp_root / "Test5311NnueContract.runtimeconfig.json"
    runtimecfg.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net8.0",
            "rollForward": "LatestMajor",
            "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"},
            "additionalProbingPaths": [str(REPO / "mod"), str(STS2_DIR)],
        }
    }), encoding="utf-8")
    shutil.copy2(REPO / "mod" / "AiTeammate.dll", tmp_root / "AiTeammate.dll")
    proc = subprocess.run(
        [
            DOTNET, "exec",
            "--additionalprobingpath", str(STS2_DIR),
            "--additionalprobingpath", str(REPO / "mod"),
            str(exe_path), str(FROZEN_NNUE), str(v2a_path), str(v2b_path),
        ],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if proc.stdout:
        print(proc.stdout.strip())
    if proc.stderr:
        print(proc.stderr.strip())
    check(proc.returncode == 0, f"C# contract verification passed (rc={proc.returncode})")


def main() -> int:
    init_hashes = {
        "nnue": sha256_file(FROZEN_NNUE),
        "ca": sha256_file(FROZEN_CA),
        "cards": sha256_file(FROZEN_CARDS),
    }
    tmp_root = Path(tempfile.mkdtemp(prefix="test_5_311_"))
    try:
        prim_dir = tmp_root / "primary"
        extra_dir = tmp_root / "extra"
        write_synthetic_battles(prim_dir, extra_dir)

        # 1. Mask parser & mutual exclusion checks
        check(
            tnv.parse_feature_mask_args("", "48,49,53") == [50, 51, 52, 54, 55],
            "--active-new-features 48,49,53 expands to mask [50, 51, 52, 54, 55]",
        )
        check(
            tnv.parse_feature_mask_args("50,51,52,54,55", None) == [50, 51, 52, 54, 55],
            "--mask-features 50,51,52,54,55 parses identically",
        )
        r_mutex = run_nnue([
            "--trace-dir", str(prim_dir),
            "--mask-features", "50,51",
            "--active-new-features", "48,49,53",
            "--out", str(tmp_root / "bad.json"),
        ])
        check(r_mutex.returncode != 0, "--mask-features and --active-new-features are mutually exclusive")

        # 2. Candidate v2a: backbone_except_new_cols + active [48,49,53]
        v2a_out = tmp_root / "v2a_frozen.json"
        r_v2a = run_nnue([
            "--trace-dir", str(prim_dir),
            "--extra-trace-dir", str(extra_dir),
            "--extra-max-files", "5000",
            "--primary-weight-mult", "1.0",
            "--init-from", str(FROZEN_NNUE),
            "--freeze-mode", "backbone_except_new_cols",
            "--active-new-features", "48,49,53",
            "--epochs", "4",
            "--lr", "0.005",
            "--seed", "5193",
            "--out", str(v2a_out),
        ])
        check(r_v2a.returncode == 0, f"v2a_frozen CLI succeeded (rc={r_v2a.returncode})")
        if r_v2a.returncode != 0:
            print(r_v2a.stdout, r_v2a.stderr)
        v2a_j = json.loads(v2a_out.read_text(encoding="utf-8"))
        v1_net, v1_mean, v1_std, _, _, _, _ = tnv.load_init_weights(str(FROZEN_NNUE))
        v2a_net = tnv.net_from_flat(v2a_j)
        drift_2a = tnv.compute_legacy_drift(v2a_net, v1_net)
        check(
            drift_2a["max_abs_diff"] == 0.0 and drift_2a["l2_diff"] == 0.0
            and v2a_j["metrics"]["legacy_max_abs_diff"] == 0.0,
            f"backbone_except_new_cols legacy drift == 0.0 (got max={drift_2a['max_abs_diff']})",
        )
        masked_cols = [50, 51, 52, 54, 55]
        masked_max_w = max(
            abs(v2a_net["w1"][o][c]) for o in range(tnv.HIDDEN1) for c in masked_cols
        )
        check(
            masked_max_w == 0.0
            and all(v2a_j["mean"][c] == 0.0 and v2a_j["std"][c] == 1.0 for c in masked_cols),
            f"v2a masked columns strictly 0.0 (max_w={masked_max_w})",
        )
        active_l2 = sum(
            v2a_net["w1"][o][c] ** 2 for o in range(tnv.HIDDEN1) for c in (48, 49, 53)
        )
        check(active_l2 > 0.0, f"v2a active columns [48,49,53] updated non-zero (sum_sq={active_l2:.6f})")
        check(
            v2a_j["freeze_mode"] == "backbone_except_new_cols"
            and v2a_j["masked_features"] == masked_cols
            and v2a_j["active_new_features"] == [48, 49, 53]
            and v2a_j["metrics"]["primary_val_samples"] > 0
            and v2a_j["metrics"]["extra_val_samples"] > 0
            and len(v2a_j["metrics"]["new_feature_stats"]) == 8,
            "v2a JSON metadata, source-split val metrics, and f[48..55] stats present",
        )
        # Bit-identical solo output in Python
        raw_solo = [0.25 * ((i % 5) - 1) for i in range(48)] + [0.0] * 8
        z_v1 = [tnv.f32(tnv.clamp((raw_solo[i] - v1_mean[i]) / v1_std[i], -5.0, 5.0)) for i in range(48)] + [0.0] * 8
        z_v2a = [
            tnv.f32(tnv.clamp((raw_solo[i] - v2a_j["mean"][i]) / v2a_j["std"][i], -5.0, 5.0))
            for i in range(56)
        ]
        py_v1_out = tnv.forward(v1_net, z_v1)[0]
        py_v2a_out = tnv.forward(v2a_net, z_v2a)[0]
        check(
            abs(py_v1_out - py_v2a_out) == 0.0,
            f"Python solo forward bit-identical to frozen v1 (diff={abs(py_v1_out - py_v2a_out):.2e})",
        )

        # 3. Candidate v2b (--legacy-l2-anchor > 0 vs == 0) + input_legacy_only
        v2b_noanc_out = tmp_root / "v2b_noanc.json"
        v2b_anc_out = tmp_root / "v2b_anchor.json"
        v2b_inonly_out = tmp_root / "v2b_inonly.json"
        common_v2b = [
            "--trace-dir", str(prim_dir),
            "--extra-trace-dir", str(extra_dir),
            "--extra-max-files", "5000",
            "--primary-weight-mult", "1.0",
            "--init-from", str(FROZEN_NNUE),
            "--mask-features", "50,51,52,54,55",
            "--epochs", "4",
            "--lr", "0.002",
            "--seed", "5193",
        ]
        r_noanc = run_nnue(common_v2b + ["--freeze-mode", "none", "--legacy-l2-anchor", "0.0", "--out", str(v2b_noanc_out)])
        r_anc = run_nnue(common_v2b + ["--freeze-mode", "none", "--legacy-l2-anchor", "0.5", "--out", str(v2b_anc_out)])
        r_inonly = run_nnue(common_v2b + ["--freeze-mode", "input_legacy_only", "--legacy-l2-anchor", "0.5", "--out", str(v2b_inonly_out)])
        check(
            r_noanc.returncode == 0 and r_anc.returncode == 0 and r_inonly.returncode == 0,
            "v2b none / anchor / input_legacy_only CLI runs succeeded",
        )
        j_noanc = json.loads(v2b_noanc_out.read_text(encoding="utf-8"))
        j_anc = json.loads(v2b_anc_out.read_text(encoding="utf-8"))
        j_inonly = json.loads(v2b_inonly_out.read_text(encoding="utf-8"))
        d_noanc = j_noanc["metrics"]["legacy_l2_diff"]
        d_anc = j_anc["metrics"]["legacy_l2_diff"]
        check(
            0.0 < d_anc < d_noanc,
            f"--legacy-l2-anchor 0.5 reduces legacy L2 drift ({d_anc:.6f} < {d_noanc:.6f})",
        )
        net_inonly = tnv.net_from_flat(j_inonly)
        w1_legacy_inonly_diff = max(
            abs(net_inonly["w1"][o][i] - v1_net["w1"][o][i])
            for o in range(tnv.HIDDEN1) for i in range(tnv.LEGACY_INPUT_DIM_V1)
        )
        check(
            w1_legacy_inonly_diff == 0.0 and j_inonly["metrics"]["legacy_l2_diff"] > 0.0,
            f"input_legacy_only freezes w1[:,0:48] (diff={w1_legacy_inonly_diff}) while allowing tail adaptation",
        )

        # 4. Backward-compatible CLI without new flags + pure-Python fallback parity check
        compat_out = tmp_root / "compat.json"
        r_compat = run_nnue([
            "--trace-dir", str(prim_dir),
            "--init-from", str(FROZEN_NNUE),
            "--epochs", "2",
            "--out", str(compat_out),
        ])
        check(r_compat.returncode == 0, "Backward-compatible CLI without new flags succeeded")

        # Pure-Python fallback check (HAS_NUMPY=False)
        battles = tnv.load_battles(str(prim_dir))
        samples = tnv.build_samples(battles)
        mean_test = [0.0] * tnv.INPUT_DIM
        std_test = [1.0] * tnv.INPUT_DIM
        tnv.normalize(samples, mean_test, std_test, masked_features=[50, 51, 52, 54, 55])
        check(
            all(s["x"][c] == 0.0 and s["z"][c] == 0.0 for s in samples for c in masked_cols),
            "normalize(..., masked_features=...) forces masked x and z to 0.0",
        )
        old_has_np = tnv.HAS_NUMPY
        try:
            tnv.HAS_NUMPY = False
            py_net, _ = tnv.train(
                samples[:16], samples[16:], seed=5193, epochs=2, batch=8, lr=0.002, l2=1e-4,
                init_weights=v1_net,
                freeze_mode="backbone_except_new_cols",
                masked_features=masked_cols,
                legacy_l2_anchor=0.5,
                anchor_weights=v1_net,
            )
        finally:
            tnv.HAS_NUMPY = old_has_np
        py_drift = tnv.compute_legacy_drift(py_net, v1_net)
        py_masked_w = max(abs(py_net["w1"][o][c]) for o in range(tnv.HIDDEN1) for c in masked_cols)
        check(
            py_drift["max_abs_diff"] == 0.0 and py_masked_w == 0.0,
            f"Pure-Python fallback backbone_except_new_cols drift==0.0 & masked_w==0.0",
        )

        # 5. C# loader & forward contract check
        verify_csharp_contract(v2a_out, v2b_anc_out, tmp_root)

        # 6. Frozen assets integrity check
        check(sha256_file(FROZEN_NNUE) == init_hashes["nnue"], "Frozen nnue_value_weights.json SHA-256 intact")
        check(sha256_file(FROZEN_CA) == init_hashes["ca"], "Frozen combat_cross_attn_weights.json SHA-256 intact")
        check(sha256_file(FROZEN_CARDS) == init_hashes["cards"], "Frozen card_scores.json SHA-256 intact")
    finally:
        shutil.rmtree(tmp_root, ignore_errors=True)

    print(f"\n[test_5_311_nnue_v2_freeze_anchor_mask] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
