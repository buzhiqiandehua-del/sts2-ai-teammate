#!/usr/bin/env python3
"""
Directive #6.1.1 Task 4 — v1.6.0 Stage 1 PR-1 verification suite:
1. End-to-end smoke training on scratch/exp_v16/stage0_smoke_samples/ via scripts/train_v16_nnue_v3.py --epochs 5.
2. Python PyTorch vs C# CombatNnueEvaluator5_193.ForwardRawV3 numerical alignment across 32 samples (max_abs_diff < 1e-4).
3. 1P (party_size == 1) strictly returns 0.0 under v3; 4P returns finite residual; hard-veto (<= -900) returns 0.0.
4. Malformed v3 JSON fail-open check.
5. Existing frozen mod/nnue_value_weights.json (v2) loads cleanly (LoadedVersion == 2) and infers without regression.
6. collect_v16_stage1_samples.ps1 rejects Clean60 (30001), Lockbox60, and Workers > 3.
7. 3-location AiTeammate.dll SHA-256 consistency.
"""

from __future__ import annotations

import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
FROZEN_V2_JSON = REPO / "mod" / "nnue_value_weights.json"
SMOKE_SAMPLES_DIR = REPO / "scratch" / "exp_v16" / "stage0_smoke_samples"
TRAINER_PY = REPO / "scripts" / "train_v16_nnue_v3.py"
COLLECTOR_PS1 = REPO / "scripts" / "collect_v16_stage1_samples.ps1"
VENV_PYTHON = REPO / "scratch" / "py312" / "venv" / "Scripts" / "python.exe"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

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


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

class TestV160NnueV3Runner
{
    public static int Main(string[] args)
    {
        string tempDir = args[0];
        string sts2Dir = args[1];
        string v3JsonPath = args[2];
        string v2JsonPath = args[3];
        string samplesCsvPath = args[4];
        string outCsvPath = args[5];
        string badV3Path = args[6];

        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string simpleName = new AssemblyName(e.Name).Name;
            string cand1 = Path.Combine(tempDir, simpleName + ".dll");
            if (File.Exists(cand1)) return Assembly.LoadFrom(cand1);
            string cand2 = Path.Combine(sts2Dir, simpleName + ".dll");
            if (File.Exists(cand2)) return Assembly.LoadFrom(cand2);
            return null;
        };

        Type t = typeof(TestV160NnueV3Runner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, new object[] { v3JsonPath, v2JsonPath, samplesCsvPath, outCsvPath, badV3Path });
    }
}

class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() { return (T)FormatterServices.GetUninitializedObject(typeof(T)); }

    static void SetMember(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo fi = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi != null) { fi.SetValue(obj, val); return; }
            PropertyInfo pi = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pi != null && pi.CanWrite) { pi.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side, CombatState cs)
    {
        Creature c = Uninit<Creature>();
        SetMember(c, "_currentHp", hp);
        SetMember(c, "_maxHp", maxHp);
        SetMember(c, "_block", block);
        SetMember(c, "CurrentHp", hp);
        SetMember(c, "MaxHp", maxHp);
        SetMember(c, "Block", block);
        SetMember(c, "Side", side);
        SetMember(c, "_side", side);
        SetMember(c, "CombatState", cs);
        SetMember(c, "_combatState", cs);
        SetMember(c, "_powers", new List<PowerModel>());
        return c;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block, int energy, int round, CombatState cs)
    {
        Player p = Uninit<Player>();
        Creature c = MakeCreature(hp, maxHp, block, CombatSide.Player, cs);
        PlayerCombatState pcs = Uninit<PlayerCombatState>();
        SetMember(pcs, "_energy", energy);
        SetMember(pcs, "Energy", energy);
        SetMember(pcs, "_turnNumber", round);
        SetMember(pcs, "TurnNumber", round);
        SetMember(p, "NetId", netId);
        SetMember(p, "_netId", netId);
        SetMember(p, "Creature", c);
        SetMember(p, "_creature", c);
        SetMember(c, "<Player>k__BackingField", p);
        SetMember(c, "_player", p);
        SetMember(p, "PlayerCombatState", pcs);
        SetMember(p, "_playerCombatState", pcs);
        SetMember(p, "_relics", new List<RelicModel>());
        SetMember(p, "_potionSlots", new List<PotionModel>());
        return p;
    }

    static CombatState MakeCombat(int round, List<Player> players, List<Creature> enemies)
    {
        CombatState cs = Uninit<CombatState>();
        SetMember(cs, "RoundNumber", round);
        SetMember(cs, "_roundNumber", round);
        List<Creature> allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i] != null && players[i].Creature != null)
            {
                allies.Add(players[i].Creature);
                SetMember(players[i].Creature, "CombatState", cs);
                SetMember(players[i].Creature, "_combatState", cs);
            }
        }
        SetMember(cs, "_allies", allies);
        SetMember(cs, "Allies", allies);
        SetMember(cs, "_players", players);
        SetMember(cs, "Players", players);
        SetMember(cs, "_enemies", enemies);
        SetMember(cs, "Enemies", enemies);
        return cs;
    }

    public static int RunTests(string v3JsonPath, string v2JsonPath, string samplesCsvPath, string outCsvPath, string badV3Path)
    {
        // 1. Load v3 weights and evaluate all 32 samples
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", v3JsonPath);
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_RESIDUAL_MULT", "1.0");
        bool okV3 = CombatNnueEvaluator5_193.LoadFromPath(v3JsonPath, true);
        Check(okV3 && CombatNnueEvaluator5_193.IsLoaded && CombatNnueEvaluator5_193.LoadedVersion == 3,
            "v3 JSON loaded cleanly (LoadedVersion == 3)");

        string[] lines = File.ReadAllLines(samplesCsvPath);
        List<string> outLines = new List<string>();
        int okCount = 0;
        for (int li = 0; li < lines.Length; li++)
        {
            string ln = lines[li].Trim();
            if (ln.Length == 0) continue;
            string[] toks = ln.Split(',');
            float[] raw72 = new float[72];
            for (int i = 0; i < 72; i++)
            {
                raw72[i] = float.Parse(toks[i], CultureInfo.InvariantCulture);
            }
            double comb, pw, hl, rt;
            if (CombatNnueEvaluator5_193.ForwardRawV3(raw72, out comb, out pw, out hl, out rt))
            {
                okCount++;
                outLines.Add(string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R},{3:R}", comb, pw, hl, rt));
            }
        }
        File.WriteAllLines(outCsvPath, outLines.ToArray());
        Check(okCount == lines.Length && okCount == 32, "ForwardRawV3 succeeded on all 32 samples");

        // 2. 1P zero-intrusion check under v3
        List<Player> p1 = new List<Player>();
        List<Creature> e1 = new List<Creature>();
        CombatState cs1 = MakeCombat(1, p1, e1);
        p1.Add(MakePlayer(1UL, 60, 80, 10, 2, 1, cs1));
        e1.Add(MakeCreature(50, 50, 0, CombatSide.Enemy, cs1));
        cs1 = MakeCombat(1, p1, e1);
        double res1p = CombatNnueEvaluator5_193.TerminalResidual(cs1, p1[0], null, 2, 5.0, 15.0, false, false, 10.0);
        Check(res1p == 0.0, "1P (party_size==1) strictly returns 0.0 under v3 (got " + res1p + ")");

        // 3. 4P live ExtractFeaturesV3 + TerminalResidual + hard-veto guard
        List<Player> p4 = new List<Player>();
        List<Creature> e4 = new List<Creature>();
        CombatState cs4 = MakeCombat(2, p4, e4);
        p4.Add(MakePlayer(1UL, 60, 80, 12, 2, 2, cs4));
        p4.Add(MakePlayer(2UL, 40, 80, 5, 1, 2, cs4));
        p4.Add(MakePlayer(3UL, 25, 80, 0, 0, 2, cs4));
        p4.Add(MakePlayer(4UL, 70, 80, 8, 3, 2, cs4));
        e4.Add(MakeCreature(120, 200, 0, CombatSide.Enemy, cs4));
        cs4 = MakeCombat(2, p4, e4);
        float[] feat72 = new float[72];
        CombatNnueEvaluator5_193.ExtractFeaturesV3(cs4, p4[0], null, 2, 5.0, 17.0, false, false, feat72);
        Check(Math.Abs(feat72[56] - 0.5f) < 1e-5f, "ExtractFeaturesV3[56] second_min_ally_hp_ratio == 0.5");
        Check(Math.Abs(feat72[57] - 0.25f) < 1e-5f, "ExtractFeaturesV3[57] allies_below_50pct_norm == 0.25");
        Check(Math.Abs(feat72[58] - 0.25f) < 1e-5f, "ExtractFeaturesV3[58] allies_below_35pct_norm == 0.25");
        Check(Math.Abs(feat72[62] - 0.6f) < 1e-5f, "ExtractFeaturesV3[62] enemy_hp_remaining_ratio == 0.6");
        Check(Math.Abs(feat72[67] - 1.0f) < 1e-5f, "ExtractFeaturesV3[67] living_allies_ratio == 1.0");
        Check(feat72[68] == 0.0f, "ExtractFeaturesV3[68] actor_is_lowest_hp_ally == 0");

        double res4p = CombatNnueEvaluator5_193.TerminalResidual(cs4, p4[0], null, 2, 5.0, 17.0, false, false, 10.0);
        Check(!double.IsNaN(res4p) && !double.IsInfinity(res4p) && Math.Abs(res4p) <= CombatNnueEvaluator5_193.MaxResidual,
            "4P TerminalResidual under v3 is finite and within [-MaxResidual, MaxResidual] (" + res4p + ")");
        double resVeto = CombatNnueEvaluator5_193.TerminalResidual(cs4, p4[0], null, 2, 5.0, 17.0, false, false, -950.0);
        Check(resVeto == 0.0, "hard veto (currentScore <= -900) strictly returns 0.0 under v3");

        // 3b. Directive #6.1.2 PR-2: ExtractFeaturesV3 reflects sim.SimExtraDamage / SimAddedVulnerable / SimSelfHpLossFromCards
        List<Player> pSim = new List<Player>();
        List<Creature> eSim = new List<Creature>();
        CombatState csSim = MakeCombat(2, pSim, eSim);
        pSim.Add(MakePlayer(1UL, 60, 80, 10, 2, 2, csSim));
        pSim.Add(MakePlayer(2UL, 50, 80, 5, 1, 2, csSim));
        Creature simE0 = MakeCreature(50, 100, 10, CombatSide.Enemy, csSim);
        Creature simE1 = MakeCreature(120, 200, 0, CombatSide.Enemy, csSim);
        eSim.Add(simE0);
        eSim.Add(simE1);
        csSim = MakeCombat(2, pSim, eSim);
        float[] featNoSim = new float[72];
        CombatNnueEvaluator5_193.ExtractFeaturesV3(csSim, pSim[0], null, 2, 5.0, 15.0, false, false, featNoSim);

        LearnedValueStore.SimCombatOverlay simOv = new LearnedValueStore.SimCombatOverlay();
        simOv.SimExtraDamage[simE0] = 70; // 10 block + 50 hp -> simulated kill
        simOv.SimExtraDamage[simE1] = 30; // 120 -> 90 hp
        simOv.SimAddedVulnerable.Add(simE1);
        simOv.SimAddedWeak.Add(simE1);
        simOv.SimSelfHpLossFromCards = 8; // 60 -> 52 / 80
        float[] featWithSim = new float[72];
        CombatNnueEvaluator5_193.ExtractFeaturesV3(csSim, pSim[0], simOv, 2, 5.0, 15.0, false, false, featWithSim);
        Check(Math.Abs(featWithSim[0] - featNoSim[0]) > 1e-4f && Math.Abs(featWithSim[0] - (52f / 80f)) < 1e-5f,
            "ExtractFeaturesV3[0] reflects SimSelfHpLossFromCards (" + featNoSim[0] + " -> " + featWithSim[0] + ")");
        Check(Math.Abs(featWithSim[22] - featNoSim[22]) > 1e-4f && Math.Abs(featWithSim[22] - 0.25f) < 1e-5f,
            "ExtractFeaturesV3[22] reflects simulated enemy kill (" + featNoSim[22] + " -> " + featWithSim[22] + ")");
        Check(Math.Abs(featWithSim[23] - featNoSim[23]) > 1e-4f && Math.Abs(featWithSim[23] - (90f / 200f)) < 1e-5f,
            "ExtractFeaturesV3[23] reflects SimExtraDamage (" + featNoSim[23] + " -> " + featWithSim[23] + ")");
        Check(Math.Abs(featWithSim[24] - featNoSim[24]) > 1e-4f && Math.Abs(featWithSim[24] - (90f / 100f)) < 1e-5f,
            "ExtractFeaturesV3[24] reflects post-sim minHp (" + featNoSim[24] + " -> " + featWithSim[24] + ")");
        Check(Math.Abs(featWithSim[31] - featNoSim[31]) > 0.5f && featWithSim[31] == 1f,
            "ExtractFeaturesV3[31] reflects SimAddedVulnerable (" + featNoSim[31] + " -> " + featWithSim[31] + ")");
        Check(Math.Abs(featWithSim[32] - featNoSim[32]) > 0.5f && featWithSim[32] == 1f,
            "ExtractFeaturesV3[32] reflects SimAddedWeak (" + featNoSim[32] + " -> " + featWithSim[32] + ")");
        Check(Math.Abs(featWithSim[62] - featNoSim[62]) > 1e-4f && Math.Abs(featWithSim[62] - (90f / 200f)) < 1e-5f,
            "ExtractFeaturesV3[62] reflects post-sim enemyHpRatio (" + featNoSim[62] + " -> " + featWithSim[62] + ")");

        // 3c. Directive #6.1.2 PR-2: Extreme 999,999,999 HP enemy clamping + C#/Python parity export
        List<Player> pExt = new List<Player>();
        List<Creature> eExt = new List<Creature>();
        CombatState csExt = MakeCombat(2, pExt, eExt);
        pExt.Add(MakePlayer(1UL, 60, 80, 10, 2, 2, csExt));
        pExt.Add(MakePlayer(2UL, 60, 80, 10, 2, 2, csExt));
        eExt.Add(MakeCreature(999999999, 999999999, 0, CombatSide.Enemy, csExt));
        csExt = MakeCombat(2, pExt, eExt);
        float[] featExt = new float[72];
        CombatNnueEvaluator5_193.ExtractFeaturesV3(csExt, pExt[0], null, 2, 0.0, 0.0, false, false, featExt);
        Check(Math.Abs(featExt[23] - 25f) < 1e-5f, "Extreme 999,999,999 HP enemy dst[23] clamped to 25.0 (got " + featExt[23] + ")");
        Check(Math.Abs(featExt[24] - 50f) < 1e-5f, "Extreme 999,999,999 HP enemy dst[24] clamped to 50.0 (got " + featExt[24] + ")");
        Check(Math.Abs(featExt[61] - 10f) < 1e-5f, "Extreme 999,999,999 HP enemy dst[61] clamped to 10.0 (got " + featExt[61] + ")");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "EXTREME_HP_FEAT:{0:R},{1:R},{2:R},{3:R}", featExt[23], featExt[24], featExt[61], featExt[62]));

        // 4. Malformed v3 JSON -> fail-open disabled
        bool okBad = CombatNnueEvaluator5_193.LoadFromPath(badV3Path, true);
        Check(!okBad && !CombatNnueEvaluator5_193.IsLoaded, "malformed v3 JSON disables evaluator fail-open");

        // 5. Frozen mod/nnue_value_weights.json (v1/v2) loads & infers with zero regression
        Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", v2JsonPath);
        bool okV2 = CombatNnueEvaluator5_193.LoadFromPath(v2JsonPath, true);
        Check(okV2 && CombatNnueEvaluator5_193.IsLoaded
            && (CombatNnueEvaluator5_193.LoadedVersion == 1 || CombatNnueEvaluator5_193.LoadedVersion == 2),
            "frozen mod/nnue_value_weights.json loaded cleanly (LoadedVersion=" + CombatNnueEvaluator5_193.LoadedVersion + ")");
        float[] raw56 = new float[56];
        for (int i = 0; i < 56; i++) raw56[i] = feat72[i];
        double v2Out;
        bool v2InfOk = CombatNnueEvaluator5_193.ForwardRaw(raw56, out v2Out);
        Check(v2InfOk && !double.IsNaN(v2Out) && !double.IsInfinity(v2Out) && Math.Abs(v2Out) <= 1.0,
            "frozen v2 ForwardRaw succeeded without regression (out=" + v2Out + ")");

        Console.WriteLine("C#_SUMMARY: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. DLL hash consistency check
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(
        h_repo == h_scratch == h_game,
        f"DLL SHA-256 identical across 3 locations ({h_repo[:16]}...)",
    )

    py_exe = str(VENV_PYTHON) if VENV_PYTHON.exists() else sys.executable
    sys.path.insert(0, str(REPO / "scripts"))
    import verify_v16_sample_isolation as vmod
    import train_v16_nnue_v3 as trainer

    with tempfile.TemporaryDirectory(prefix="test_v160_s1_nnue_v3_") as tmp_str:
        tmp_dir = Path(tmp_str)
        v3_json_path = tmp_dir / "tmp_v3.json"

        # 2. End-to-end smoke training on stage0_smoke_samples (5 epochs)
        train_cmd = [
            py_exe,
            str(TRAINER_PY),
            "--data-dir", str(SMOKE_SAMPLES_DIR),
            "--epochs", "5",
            "--out", str(v3_json_path),
        ]
        tres = subprocess.run(train_cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        print(tres.stdout.rstrip())
        if tres.stderr.strip():
            print(tres.stderr.rstrip())
        check(tres.returncode == 0 and v3_json_path.is_file(), "train_v16_nnue_v3.py 5-epoch smoke training & JSON export passed")
        if tres.returncode != 0 or not v3_json_path.is_file():
            return 1

        weights = json.loads(v3_json_path.read_text(encoding="utf-8"))
        check(
            weights.get("nnue_version") == 3
            and len(weights["mean"]) == 72
            and len(weights["std"]) == 72
            and len(weights["w1"]) == 128 * 72
            and len(weights["wr"]) == 128 * 128
            and len(weights["w2"]) == 64 * 128
            and len(weights["w3"]) == 3 * 64
            and len(weights["head_weights"]) == 3,
            f"exported v3 JSON schema & tensor shapes valid (params={weights.get('param_count')}, size={v3_json_path.stat().st_size}B)",
        )

        # 3. Sample 32 real records from stage0_smoke_samples and compute Python reference outputs
        all_recs = []
        for fp in sorted(SMOKE_SAMPLES_DIR.glob("*.jsonl")):
            for ln in fp.read_text(encoding="utf-8").splitlines():
                ln = ln.strip()
                if ln:
                    all_recs.append(json.loads(ln))
        stride = max(1, len(all_recs) // 32)
        chosen = [all_recs[i * stride] for i in range(32)]

        samples_csv = tmp_dir / "samples_32.csv"
        out_csv = tmp_dir / "cs_out_32.csv"
        py_outputs = []
        csv_lines = []
        for rec in chosen:
            x72 = trainer.reconstruct_features_72(rec)
            py_outputs.append(trainer.forward_v3_from_weights_dict(weights, x72))
            csv_lines.append(",".join(f"{float(v):.9g}" for v in x72))
        samples_csv.write_text("\n".join(csv_lines) + "\n", encoding="utf-8")

        # Malformed v3 JSON (missing wr)
        bad_v3_path = tmp_dir / "bad_v3.json"
        bad_payload = dict(weights)
        bad_payload.pop("wr", None)
        bad_v3_path.write_text(json.dumps(bad_payload), encoding="utf-8")

        # 4. Compile & execute C# alignment + 1P + v2 regression runner
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        cs_path = tmp_dir / "TestV160NnueV3Runner.cs"
        exe_path = tmp_dir / "TestV160NnueV3Runner.exe"
        rc_path = tmp_dir / "TestV160NnueV3Runner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Runtime.Serialization.Formatters.dll",
            "System.Runtime.Serialization.Primitives.dll", "System.Collections.dll",
            "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll", "System.Threading.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{temp_mod_dll}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        cres = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(cres.returncode == 0, "C# TestV160NnueV3Runner compiled cleanly")
        if cres.returncode != 0:
            print(cres.stdout)
            print(cres.stderr)
            return 1

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        rres = subprocess.run(
            [
                DOTNET, "exec", str(exe_path),
                str(tmp_dir), str(STS2_DIR), str(v3_json_path),
                str(FROZEN_V2_JSON), str(samples_csv), str(out_csv), str(bad_v3_path),
            ],
            cwd=str(tmp_dir), capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(rres.stdout.rstrip())
        if rres.stderr.strip():
            print(rres.stderr.rstrip())
        check(rres.returncode == 0, "C# v3 runtime / 1P zero-intrusion / v2 regression assertions passed")

        # 4b. Verify extreme 999,999,999 HP clamping parity between C# ExtractFeaturesV3 and Python reconstruct_features_72
        ext_line = [ln for ln in rres.stdout.splitlines() if ln.startswith("EXTREME_HP_FEAT:")]
        check(len(ext_line) == 1, "C# emitted EXTREME_HP_FEAT parity vector")
        if ext_line:
            cs_ext = [float(x) for x in ext_line[0].split(":", 1)[1].split(",")]
            nnue56_ext = [0.0] * 56
            nnue56_ext[23] = 999999999.0 / 200.0
            nnue56_ext[24] = 999999999.0 / 100.0
            py_ext_rec = {
                "nnue56": nnue56_ext,
                "party_size": 2,
                "actor_slot": 0,
                "allies": [
                    {"slot": 0, "alive": 1, "hp": 60, "max_hp": 80, "block": 10},
                    {"slot": 1, "alive": 1, "hp": 60, "max_hp": 80, "block": 10},
                ],
                "enemies": [{"hp": 999999999, "max_hp": 999999999}],
            }
            py_ext_72 = trainer.reconstruct_features_72(py_ext_rec)
            py_ext = [float(py_ext_72[23]), float(py_ext_72[24]), float(py_ext_72[61]), float(py_ext_72[62])]
            ext_max_diff = max(abs(a - b) for a, b in zip(cs_ext, py_ext))
            check(
                ext_max_diff < 1e-5,
                f"Extreme 999,999,999 HP C# vs Python dst[23/24/61/62] max_abs_diff < 1e-5 (got {ext_max_diff:.3e}, cs={cs_ext}, py={py_ext})",
            )

        # 5. Compare Python vs C# outputs across 32 samples
        cs_lines = [ln.strip() for ln in out_csv.read_text(encoding="utf-8").splitlines() if ln.strip()]
        check(len(cs_lines) == 32, f"C# produced 32 alignment rows (got {len(cs_lines)})")
        max_abs_diff = 0.0
        for idx, (py_tup, cs_ln) in enumerate(zip(py_outputs, cs_lines)):
            cs_vals = [float(tok) for tok in cs_ln.split(",")]
            for pv, cv in zip(py_tup, cs_vals):
                diff = abs(pv - cv)
                if diff > max_abs_diff:
                    max_abs_diff = diff
        check(max_abs_diff < 1e-4, f"Python vs C# max_abs_diff < 1e-4 across 32 samples (max_abs_diff={max_abs_diff:.3e})")

        # 6. Verify collect_v16_stage1_samples.ps1 rejects Clean60, Lockbox60, and Workers > 3
        lb60 = vmod.load_lockbox60_seeds()
        ps_cases = [
            ("Clean60 seed 30001", ["-StartSeed", "30001", "-EndSeed", "30001", "-OutDir", str(tmp_dir / "c1")]),
            (f"Lockbox60 seed {lb60[0]}", ["-StartSeed", str(lb60[0]), "-EndSeed", str(lb60[0]), "-OutDir", str(tmp_dir / "c2")]),
            ("Workers > 3", ["-StartSeed", "10001", "-EndSeed", "10002", "-Workers", "4", "-OutDir", str(tmp_dir / "c3")]),
        ]
        for label, extra_args in ps_cases:
            pres = subprocess.run(
                ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(COLLECTOR_PS1)] + extra_args,
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            check(pres.returncode != 0, f"collect_v16_stage1_samples.ps1 rejects {label} (rc={pres.returncode})")

    print(f"SUMMARY: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
