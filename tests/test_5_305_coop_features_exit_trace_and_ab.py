#!/usr/bin/env python3
"""Directive v1.3 (Route A Stage 1) verification suite (#5.305):
1. Case 1: Zero-Init Mathematical Invariance (< 1e-6) + NNUE v1 golden_samples 100% pass
   - Frozen nnue_value_weights.json (v1, 48-dim) forward invariant under extreme [48..55] inputs
   - Frozen combat_cross_attn_weights.json (v4, 9-dim ctx) forward invariant under extreme ctx[9..14] inputs
2. Case 2: v2 NNUE (56-dim) & v5 CrossAttn (15-dim ctx) sensitivity to new coop features
3. Case 3: AITEAMMATE_NNUE_WEIGHTS_PATH & AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH env overrides + missing fallback
4. Case 4: Multiplayer players[] fields, turn_end_state team fields, and beam_candidates JSONL schema
5. Case 5: scripts/run_ab_weights_v13.py --dry-run + C# 5 syntax + frozen assets zero diff + 3-DLL SHA-256 parity
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
MOD_DIR = REPO / "mod"
REPO_DLL = MOD_DIR / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DIR = REPO / "scratch" / "bin"
SCRATCH_DLL = SCRATCH_DIR / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"
PY_EXE = sys.executable

TOUCHED_CS = [
    REPO / "src" / "CombatNnueEvaluator5_193.cs",
    REPO / "src" / "CombatCrossAttnReranker5_226.cs",
    REPO / "src" / "BattleTraceRecorder.cs",
    REPO / "src" / "P2DecisionEngine.cs",
]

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


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


def build_v2_nnue_json(alpha: float = 15.0) -> str:
    mean = [0.0] * 56
    std = [1.0] * 56
    w1 = [0.0] * (64 * 56)
    for o in range(64):
        for c in range(48, 56):
            w1[o * 56 + c] = 0.25
    b1 = [0.0] * 64
    w2 = [1.0 / 64.0] * (32 * 64)
    b2 = [0.0] * 32
    w3 = [1.0 / 32.0] * 32
    b3 = [0.0]
    payload = {
        "nnue_version": 2,
        "alpha": alpha,
        "scale": 1.0,
        "mean": mean,
        "std": std,
        "w1": w1,
        "b1": b1,
        "w2": w2,
        "b2": b2,
        "w3": w3,
        "b3": b3,
    }
    return json.dumps(payload)


def build_v5_ca_json(alpha: float = 45.0) -> str:
    w_rho1 = [0.0] * (32 * 63)
    for r in range(32):
        for c in range(57, 63):
            w_rho1[r * 63 + c] = 0.20
    payload = {
        "combat_cross_attn_version": 5,
        "alpha": alpha,
        "scale": 1.0,
        "monster_vocab": ["<UNK>", "MONSTER.JAW_WORM"],
        "w_q": [0.02] * (24 * 24),
        "b_q": [0.0] * 24,
        "w_k": [0.02] * (24 * 24),
        "b_k": [0.0] * 24,
        "w_v": [0.02] * (24 * 24),
        "b_v": [0.0] * 24,
        "w_rho1": w_rho1,
        "b_rho1": [0.0] * 32,
        "w_rho2": [0.1] * 32,
        "b_rho2": [0.0],
        "w_rho2_cls": [0.0] * (7 * 32),
        "b_rho2_cls": [0.0] * 7,
        "char_emb": [0.1] * (7 * 8),
        "monster_emb": [0.1] * (2 * 8),
    }
    return json.dumps(payload)


CS_BODY_TEMPLATE = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public static class Test5305Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static readonly float[][] GoldenInputs = new float[][]
    {
__GOLDEN_INPUTS__
    };

    static readonly double[] GoldenOutputs = new double[]
    {
        __GOLDEN_OUTPUTS__
    };

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { modDir, scratchBin, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string[] args)
    {
        string nnueV1Path = args[0];
        string caV4Path = args[1];
        string nnueV2Path = args[2];
        string caV5Path = args[3];
        string missingNnue = args[4];
        string missingCa = args[5];
        string traceOutJson = args[6];

        string prevEnvNnueExp = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH");
        string prevEnvNnueLeg = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_PATH");
        string prevEnvCaExp = Environment.GetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH");
        string prevEnvCaLeg = Environment.GetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_WEIGHTS");

        try
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", null);
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", null);

            // ---------------- Case 1: Zero-Init Drift < 1e-6 on frozen v1 NNUE & v4 CrossAttn ----------------
            bool okV1 = CombatNnueEvaluator5_193.LoadFromPath(nnueV1Path, true);
            Check(okV1 && CombatNnueEvaluator5_193.LoadedVersion == 1,
                "Case 1: Loaded frozen v1 NNUE weights cleanly");

            double maxGoldenErr = 0.0;
            double maxDriftV1 = 0.0;
            for (int gi = 0; gi < GoldenInputs.Length; gi++)
            {
                double gOut;
                bool okG = CombatNnueEvaluator5_193.ForwardNormalized(GoldenInputs[gi], out gOut);
                Check(okG, "Case 1: Golden sample #" + gi + " forwarded cleanly (48-dim)");
                maxGoldenErr = Math.Max(maxGoldenErr, Math.Abs(gOut - GoldenOutputs[gi]));

                float[] vecZero = new float[56];
                float[] vecExt = new float[56];
                for (int k = 0; k < 48; k++)
                {
                    vecZero[k] = GoldenInputs[gi][k];
                    vecExt[k] = GoldenInputs[gi][k];
                }
                vecExt[48] = 3.5f; vecExt[49] = 1.0f; vecExt[50] = 1.0f; vecExt[51] = 0.99f;
                vecExt[52] = 2.0f; vecExt[53] = 1.0f; vecExt[54] = 1.0f; vecExt[55] = 1.0f;

                double outZero = 0.0, outExt = 0.0;
                Check(CombatNnueEvaluator5_193.ForwardRaw(vecZero, out outZero) && CombatNnueEvaluator5_193.ForwardRaw(vecExt, out outExt),
                    "Case 1: v1 ForwardRaw zero vs extreme ext[48..55] succeeded for sample #" + gi);
                maxDriftV1 = Math.Max(maxDriftV1, Math.Abs(outZero - outExt));
            }
            Check(maxGoldenErr < 1e-6, "Case 1: Frozen NNUE v1 golden_samples max error < 1e-6 (err=" + maxGoldenErr.ToString("E2") + ")");
            Check(maxDriftV1 < 1e-6, "Case 1: Frozen NNUE v1 zero-init drift under extreme coop features < 1e-6 (drift=" + maxDriftV1.ToString("E2") + ")");

            bool okV4 = CombatCrossAttnReranker5_226.Reload(caV4Path);
            Check(okV4 && CombatCrossAttnReranker5_226.LoadedVersion == 4,
                "Case 1: Loaded frozen v4 CrossAttn weights cleanly");

            float[] q = new float[CombatCrossAttnReranker5_226.QDim * 2];
            float[] kArr = new float[CombatCrossAttnReranker5_226.KDim * 2];
            for (int i = 0; i < q.Length; i++) q[i] = 0.17f * ((i % 5) - 1);
            for (int i = 0; i < kArr.Length; i++) kArr[i] = 0.13f * ((i % 4) - 1);
            float[] ctx9 = new float[] { 0.4f, 0.5f, 0.3f, 0.2f, 0f, 0.1f, 0.33f, 1f, 0f };
            float[] ctx15Ext = new float[] { 0.4f, 0.5f, 0.3f, 0.2f, 0f, 0.1f, 0.33f, 1f, 0f, 1.0f, 2.5f, 1.0f, 1.0f, 1.0f, 1.0f };
            double caZero = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx9, 1);
            double caExt = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx15Ext, 1);
            double caDrift = Math.Abs(caZero - caExt);
            Check(caDrift < 1e-6, "Case 1: Frozen CrossAttn v4 zero-init drift under extreme ctx[9..14] < 1e-6 (drift=" + caDrift.ToString("E2") + ")");

            // ---------------- Case 2 & Case 3: Env override + v2 NNUE & v5 CrossAttn sensitivity + fallback ----------------
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", nnueV2Path);
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", caV5Path);
            bool ovNnueOk = CombatNnueEvaluator5_193.Reload();
            bool ovCaOk = CombatCrossAttnReranker5_226.Reload();
            Check(ovNnueOk && CombatNnueEvaluator5_193.LoadedVersion == 2
                && string.Equals(CombatNnueEvaluator5_193.LoadedPath, nnueV2Path, StringComparison.OrdinalIgnoreCase),
                "Case 3: AITEAMMATE_NNUE_WEIGHTS_PATH overrides default and loads v2 (56-dim)");
            Check(ovCaOk && CombatCrossAttnReranker5_226.LoadedVersion == 5
                && string.Equals(CombatCrossAttnReranker5_226.LoadedPath, caV5Path, StringComparison.OrdinalIgnoreCase),
                "Case 3: AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH overrides default and loads v5 (15-dim ctx)");

            float[] v2Low = new float[56];
            float[] v2High = new float[56];
            v2High[49] = 1.0f; // ally_lethal_threat_any
            v2High[50] = 0.67f; // unended_allies_norm
            v2High[54] = 1.0f; // team_block_synergy_active
            double outV2Low = 0.0, outV2High = 0.0;
            Check(CombatNnueEvaluator5_193.ForwardRaw(v2Low, out outV2Low)
                && CombatNnueEvaluator5_193.ForwardRaw(v2High, out outV2High)
                && (outV2High - outV2Low) > 1e-3,
                "Case 2: v2 NNUE responds to new multiplayer features [49,50,54] (delta=" + (outV2High - outV2Low).ToString("F4") + ")");

            float[] ctx15Low = new float[15];
            float[] ctx15High = new float[15];
            ctx15High[9] = 0.67f;  // unended_allies_norm
            ctx15High[11] = 1.0f;  // ally_lethal_threat_any
            ctx15High[13] = 1.0f;  // team_block_synergy_active
            double v5Low = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx15Low, 1);
            double v5High = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, kArr, 2, ctx15High, 1);
            Check((v5High - v5Low) > 1e-3,
                "Case 2: v5 CrossAttn responds to new multiplayer ctx[9,11,13] (delta=" + (v5High - v5Low).ToString("F4") + ")");

            // Fallback when env var points to missing file
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_PATH", nnueV1Path);
            Environment.SetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_WEIGHTS", caV4Path);
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", missingNnue);
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", missingCa);
            bool fbNnue = CombatNnueEvaluator5_193.Reload();
            bool fbCa = CombatCrossAttnReranker5_226.Reload();
            Check(fbNnue && CombatNnueEvaluator5_193.LoadedVersion == 1,
                "Case 3: Missing AITEAMMATE_NNUE_WEIGHTS_PATH falls back safely to default v1 weights");
            Check(fbCa && CombatCrossAttnReranker5_226.LoadedVersion == 4,
                "Case 3: Missing AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH falls back safely to default v4 weights");

            // ---------------- Case 4: Trace players[] fields & ExIt beam_candidates JSONL format ----------------
            CombatState fakeCs = Uninit<CombatState>();
            List<Creature> allies = new List<Creature>();
            Player p1 = Uninit<Player>();
            SetFieldOrProp(p1, "<NetId>k__BackingField", 1UL);
            Creature c1 = Uninit<Creature>();
            SetFieldOrProp(c1, "_currentHp", 65);
            SetFieldOrProp(c1, "_maxHp", 80);
            SetFieldOrProp(c1, "_block", 8);
            SetFieldOrProp(c1, "_powers", new List<PowerModel>());
            SetFieldOrProp(c1, "<Player>k__BackingField", p1);
            SetFieldOrProp(p1, "<Creature>k__BackingField", c1);

            Player p2 = Uninit<Player>();
            SetFieldOrProp(p2, "<NetId>k__BackingField", 2UL);
            Creature c2 = Uninit<Creature>();
            SetFieldOrProp(c2, "_currentHp", 40);
            SetFieldOrProp(c2, "_maxHp", 66);
            SetFieldOrProp(c2, "_block", 0);
            SetFieldOrProp(c2, "_powers", new List<PowerModel>());
            SetFieldOrProp(c2, "<Player>k__BackingField", p2);
            SetFieldOrProp(p2, "<Creature>k__BackingField", c2);

            allies.Add(c1);
            allies.Add(c2);
            SetFieldOrProp(fakeCs, "_allies", allies);
            SetFieldOrProp(fakeCs, "_enemies", new List<Creature>());

            StringBuilder sbState = new StringBuilder();
            sbState.Append("{");
            BattleTraceRecorder.BuildStateContent(fakeCs, sbState);
            sbState.Append("}");

            var cands = new List<BattleTraceRecorder.BeamCandidateTraceItem>();
            var item0 = new BattleTraceRecorder.BeamCandidateTraceItem
            {
                Rank = 0, BaseScore = 42.5, NnueRes = 3.2, RerankRes = 4.1, FinalScore = 49.8,
                SelfNetLoss = 0.0, AllyMaxNetLoss = 5.0, EnemyDmgTotal = 18.0, Kills = 1
            };
            item0.Steps.Add("BASH");
            item0.Steps.Add("DEFEND_IRONCLAD");
            var item1 = new BattleTraceRecorder.BeamCandidateTraceItem
            {
                Rank = 1, BaseScore = 43.0, NnueRes = 2.0, RerankRes = -1.5, FinalScore = 43.5,
                SelfNetLoss = 4.0, AllyMaxNetLoss = 12.0, EnemyDmgTotal = 12.0, Kills = 0
            };
            item1.Steps.Add("STRIKE_IRONCLAD");
            cands.Add(item0);
            cands.Add(item1);
            string beamJson = BattleTraceRecorder.BuildBeamCandidatesJson(3, 2UL, "IRONCLAD", 0, 6.3, 128, 19, cands);

            File.WriteAllText(traceOutJson, sbState.ToString() + "\n" + beamJson + "\n", Encoding.UTF8);
            Check(sbState.Length > 20 && beamJson.Contains("\"beam_candidates\""),
                "Case 4: Emitted state JSON and beam_candidates JSONL cleanly");
        }
        finally
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH", prevEnvNnueExp);
            Environment.SetEnvironmentVariable("AITEAMMATE_NNUE_PATH", prevEnvNnueLeg);
            Environment.SetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH", prevEnvCaExp);
            Environment.SetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_WEIGHTS", prevEnvCaLeg);
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    sources = {}
    for p in TOUCHED_CS:
        check(p.exists(), f"Source exists: {p.name}")
        sources[p.name] = p.read_text(encoding="utf-8")

    # Static checks for turn_end_state team fields & ExIt trace hook
    trace_src = sources["BattleTraceRecorder.cs"]
    for fld in (
        "unended_allies",
        "ally_max_net_incoming_dmg",
        "ally_lethal_threat_any",
        "team_block_synergy_active",
        "ally_mean_hp_ratio",
        "ally_mean_block",
        "ally_alive",
        "ally_hp",
    ):
        check(f'\\"{fld}\\":' in trace_src, f"Case 4: EmitTurnEndState keeps/adds {fld}")

    p2_src = sources["P2DecisionEngine.cs"]
    check("BattleTraceRecorder.IsRecording" in p2_src and "EmitBeamCandidatesToTrace(" in p2_src,
          "Case 4: P2DecisionEngine gates ExIt beam candidate capture on BattleTraceRecorder.IsRecording")

    # Strict C# 5 syntax check
    for name, raw in sources.items():
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {name}")

    # Frozen assets check in git status
    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in (
        "nnue_value_weights.json",
        "combat_cross_attn_weights.json",
        "card_scores.json",
        "CombatSolver.dll",
        "SpireStrategist.dll",
        "STS2-RitsuLib.dll",
        ".onnx",
    ):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    # 3 DLL SHA-256 parity
    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Red line: all 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Red line: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # Prepare temp weights + golden samples
    SCRATCH_DIR.mkdir(parents=True, exist_ok=True)
    nnue_v1_file = MOD_DIR / "nnue_value_weights.json"
    ca_v4_file = MOD_DIR / "combat_cross_attn_weights.json"
    v1_payload = json.loads(nnue_v1_file.read_text(encoding="utf-8"))
    golden_samples = v1_payload.get("golden_samples", [])
    check(len(golden_samples) >= 5, f"Case 1: Real nnue_value_weights.json contains {len(golden_samples)} golden_samples")

    tmp_nnue_v2 = SCRATCH_DIR / "tmp_nnue_v2_5_305.json"
    tmp_ca_v5 = SCRATCH_DIR / "tmp_ca_v5_5_305.json"
    tmp_trace_out = SCRATCH_DIR / "tmp_trace_5_305.jsonl"
    tmp_nnue_v2.write_text(build_v2_nnue_json(), encoding="utf-8")
    tmp_ca_v5.write_text(build_v5_ca_json(), encoding="utf-8")

    # Compile & run Test5305Runner
    golden_lines = []
    for g in golden_samples:
        vec = ", ".join(repr(float(v)) + "f" for v in g["input"])
        golden_lines.append(f"        new float[] {{ {vec} }}")
    cs_code = (
        CS_BODY_TEMPLATE
        .replace("__GOLDEN_INPUTS__", ",\n".join(golden_lines))
        .replace("__GOLDEN_OUTPUTS__", ", ".join(repr(float(g["output"])) for g in golden_samples))
    )

    cs_path = SCRATCH_DIR / "Test5305Runner.cs"
    exe_path = SCRATCH_DIR / "Test5305Runner.exe"
    rc_path = SCRATCH_DIR / "Test5305Runner.runtimeconfig.json"
    cs_path.write_text(cs_code, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
        "System.IO.dll", "System.IO.FileSystem.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    cmd = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
           "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
           f"/out:{exe_path}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            cmd.append(f"/r:{rp}")
    cmd.append(str(cs_path))

    comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if comp.stdout:
        print(comp.stdout)
    if comp.stderr:
        print(comp.stderr)
    check(comp.returncode == 0, f"C# Test5305Runner compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }
        }), encoding="utf-8")
        run_args = [
            DOTNET, "exec", str(exe_path),
            str(nnue_v1_file), str(ca_v4_file),
            str(tmp_nnue_v2), str(tmp_ca_v5),
            str(SCRATCH_DIR / "nonexistent_nnue_5_305.json"),
            str(SCRATCH_DIR / "nonexistent_ca_5_305.json"),
            str(tmp_trace_out),
        ]
        proc = subprocess.run(run_args, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5305Runner passed all runtime assertions (rc={proc.returncode})")

        if tmp_trace_out.exists():
            lines = [json.loads(ln) for ln in tmp_trace_out.read_text(encoding="utf-8-sig").splitlines() if ln.strip()]
            check(len(lines) == 2, f"Case 4: Parsed 2 JSONL lines from trace output (got {len(lines)})")
            if len(lines) == 2:
                st_obj, bc_obj = lines[0], lines[1]
                players = st_obj.get("players", [])
                check(len(players) == 2, f"Case 4: State JSON contains 2 players (got {len(players)})")
                for idx, pl in enumerate(players):
                    for key in ("actor", "hp", "max_hp", "block", "energy", "max_energy", "hand", "draw_n", "disc_n", "powers",
                                "ended_turn", "incoming_dmg", "net_incoming_dmg", "osty_hp", "osty_max_hp", "orb_count", "stars"):
                        check(key in pl, f"Case 4: players[{idx}] has '{key}'")
                    check(isinstance(pl.get("ended_turn"), bool), f"Case 4: players[{idx}].ended_turn is bool")

                check(bc_obj.get("ev") == "beam_candidates"
                      and bc_obj.get("turn") == 3
                      and bc_obj.get("actor_net_id") == 2
                      and bc_obj.get("actor_char") == "IRONCLAD"
                      and bc_obj.get("chosen_rank") == 0
                      and abs(bc_obj.get("margin_top1_top2", 0.0) - 6.3) < 1e-3
                      and bc_obj.get("beam_nodes") == 128
                      and bc_obj.get("elapsed_ms") == 19,
                      "Case 4: beam_candidates top-level schema & values match spec")
                c_list = bc_obj.get("candidates", [])
                check(len(c_list) == 2 and c_list[0].get("steps") == ["BASH", "DEFEND_IRONCLAD"],
                      "Case 4: beam_candidates candidates[] schema & steps match spec")
                for c_idx, c_it in enumerate(c_list):
                    for ck in ("rank", "steps", "base_score", "nnue_res", "rerank_res", "final_score",
                               "self_net_loss", "ally_max_net_loss", "enemy_dmg_total", "kills"):
                        check(ck in c_it, f"Case 4: candidates[{c_idx}] has '{ck}'")

    # Case 5: scripts/run_ab_weights_v13.py --dry-run
    ab_script = REPO / "scripts" / "run_ab_weights_v13.py"
    check(ab_script.exists(), "Case 5: scripts/run_ab_weights_v13.py exists")
    if ab_script.exists():
        dry = subprocess.run(
            [
                PY_EXE, str(ab_script), "--dry-run",
                "--seeds", "1001,1002", "--party-size", "4",
                "--baseline-ca", str(ca_v4_file), "--cand-ca", str(tmp_ca_v5),
                "--baseline-nnue", str(nnue_v1_file), "--cand-nnue", str(tmp_nnue_v2),
            ],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(dry.stdout)
        if dry.stderr:
            print(dry.stderr)
        check(dry.returncode == 0
              and "AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH" in dry.stdout
              and "AITEAMMATE_NNUE_WEIGHTS_PATH" in dry.stdout
              and "[1001, 1002]" in dry.stdout,
              f"Case 5: run_ab_weights_v13.py --dry-run exits 0 and prints dual-arm env/seeds (rc={dry.returncode})")

    for tmp in (cs_path, exe_path, rc_path, tmp_nnue_v2, tmp_ca_v5, tmp_trace_out):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_305_coop_features_exit_trace_and_ab] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
